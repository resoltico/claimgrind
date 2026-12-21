namespace ClaimGrind.Application.Storage

open System
open System.Data
open System.Diagnostics
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Reads
open ClaimGrind.Domain
open ClaimGrind.RecordFormat
open Npgsql

module internal DigestStorage =
    type Authorization =
        {
            AttemptId: Guid
            Actor: ActorId
            Occurrence: DigestOccurrence
            BusinessDate: DateOnly
            RequestedAt: int64
            AuthorizedAt: DateTimeOffset
            Deadline: DateTimeOffset
            Payload: EmailAddress * Map<DigestCountKind, int64>
            Evidence: WitnessPrimary
            /// The digest's disclosure row, which the dispatch acknowledgement anchors.
            Trail: DisclosureStorage.DisclosurePosition
        }

    let remaining authorization =
        // The monotonic measurement starts before the database sample. Subtracting
        // all elapsed time conservatively bounds the time left before the deadline.
        authorization.Deadline
        - authorization.AuthorizedAt
        - Stopwatch.GetElapsedTime authorization.RequestedAt

    let private admitted (installation: Installation) connection token =
        task {
            let! _ = Transactions.configure connection Transactions.timeouts token
            do! Baseline.requireExpected installation connection token
        }

    let private clock connection token =
        task {
            let! rows =
                DatabaseSession.rows connection "SELECT claimgrind.digest_observed_at()" [||] token

            return DatabaseSession.instant 0 (List.exactlyOne rows)
        }

    let private selection =
        $"""FROM unnest($4::text[], $5::text[], $6::text[], $7::text[]) w(category,kind,first_date,last_date)
            JOIN claimgrind.reminders r ON r.kind=w.kind AND r.due BETWEEN w.first_date::date AND w.last_date::date
            JOIN claimgrind.cases c ON c.case_id=r.case_id
            JOIN claimgrind.actors a ON a.actor_id=c.responsible_actor
            CROSS JOIN claimgrind.digest_retention f
            CROSS JOIN (SELECT $8::date AS business_date) observation
            WHERE ({CaseSelectionSql.digestSelection}) AND a.digest_email IS NOT NULL
              AND (f.pruned_through IS NULL OR f.pruned_through<$1::date)
              AND NOT EXISTS(SELECT 1 FROM claimgrind.digest_runs d
                             WHERE d.actor_id=a.actor_id AND d.authorized_date >= $1::date)"""

    let private parameters (occurrence: DigestOccurrence) today =
        let windows = ReminderDigest.windows today

        let date (value: DateOnly) =
            CalendarDate.ofDate value |> CalendarDate.format

        let values select =
            windows |> List.map select |> List.toArray |> box

        Array.append
            (CaseSelectionSql.digestParameters (date occurrence.ScheduledDate))
            [|
                values (fun (kind, _, _, _) -> Vocabulary.token DigestCountKind.vocabulary kind)
                values (fun (_, kind, _, _) -> ReminderKind.token kind)
                values (fun (_, _, first, _) -> date first)
                values (fun (_, _, _, last) -> date last)
                box (date today)
            |]

    let candidates (source: NpgsqlDataSource) installation zone time token =
        DatabaseSession.read source token (fun connection ->
            task {
                do! admitted installation connection token
                let! observed = clock connection token
                let! maintenance = RegisterMaintenanceStore.read connection token

                match BusinessTime.digestOpportunity zone time observed with
                | Some(occurrence, today) when not maintenance.Active ->
                    let! rows =
                        DatabaseSession.rows
                            connection
                            ("SELECT DISTINCT a.actor_id " + selection + " ORDER BY a.actor_id")
                            (parameters occurrence today)
                            token

                    let actors =
                        rows
                        |> List.map (
                            DatabaseSession.value<Guid> 0
                            >> DatabaseSession.admitted ActorId.create
                        )

                    return Some(occurrence, actors)
                | _ -> return None
            })

    let private prepare connection occurrence today actor token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    ("SELECT a.digest_email,w.category,count(*) "
                     + selection
                     + " AND a.actor_id=$9 GROUP BY a.digest_email,w.category")
                    (Array.append (parameters occurrence today) [| box (ActorId.value actor) |])
                    token

            match rows with
            | [] -> return None
            | first :: _ ->
                let recipient =
                    DatabaseSession.value<string> 0 first
                    |> EmailAddress.parse
                    |> Result.defaultWith (fun _ ->
                        raise (RecordCorruptException "Invalid digest recipient."))

                let counts =
                    rows
                    |> List.map (fun row ->
                        let category =
                            DatabaseSession.value<string> 1 row
                            |> Vocabulary.tryParse DigestCountKind.vocabulary
                            |> Option.defaultWith (fun () ->
                                raise (RecordCorruptException "Invalid digest category."))

                        category, DatabaseSession.value<int64> 2 row)
                    |> Map.ofList

                return Some(recipient, counts)
        }

    /// The recipient's projection must equal the person folded from accepted history. It is
    /// checked after the selection query so a tamper that shaped the selection is still present.
    let private verifyRecipient connection installation cipher observed actor token =
        task {
            // A digest run serves no requester.
            let tx = ReadTx(connection, installation, cipher, observed, token, ignore)
            let! person = PersonAcquisition.person tx actor

            if person.IsNone then
                raise (RecordCorruptException "The digest recipient has no person.")
        }

    let authorize
        source
        installation
        cipher
        signer
        zone
        time
        (expected: DigestOccurrence)
        actor
        token
        =
        let requestedAt = Stopwatch.GetTimestamp()

        DatabaseSession.transaction
            source
            IsolationLevel.ReadCommitted
            token
            (fun connection transaction ->
                task {
                    do! admitted installation connection token
                    let! _ = Transactions.head connection token
                    let! observed = clock connection token
                    let! maintenance = RegisterMaintenanceStore.read connection token

                    match BusinessTime.digestOpportunity zone time observed with
                    | Some(occurrence, today) when occurrence = expected && not maintenance.Active ->
                        match! prepare connection occurrence today actor token with
                        | None -> return None
                        | Some payload ->
                            do! verifyRecipient connection installation cipher observed actor token
                            let attemptId = Guid.NewGuid()
                            let deadline = observed + ReminderDigest.attemptDuration
                            let! _ = WitnessPrimary.configureDisclosure connection token

                            let! _ =
                                DatabaseSession.execute
                                    connection
                                    """INSERT INTO claimgrind.digest_runs(actor_id,scheduled_date,authorized_date,attempt_id,authorized_at,deadline)
                                   VALUES($1,$2,$3,$4,$5,$6)"""
                                    [|
                                        box (ActorId.value actor)
                                        box occurrence.ScheduledDate
                                        box today
                                        box attemptId
                                        box observed
                                        box deadline
                                    |]
                                    token

                            let disclosure =
                                DisclosureReads.success actor DisclosureKind.Digest None None

                            let! trail =
                                DisclosureStorage.append
                                    connection
                                    signer
                                    (installation: Installation).InstallationId
                                    disclosure
                                    token

                            do! DatabaseSession.commit transaction token

                            // Only an acknowledged commit can authorize this worker to continue.
                            // The flush position from this connection covers both writes.
                            let! evidence = WitnessPrimary.read connection token

                            return
                                Some
                                    {
                                        AttemptId = attemptId
                                        Actor = actor
                                        Occurrence = occurrence
                                        BusinessDate = today
                                        RequestedAt = requestedAt
                                        AuthorizedAt = observed
                                        Deadline = deadline
                                        Payload = payload
                                        Evidence = evidence
                                        Trail = trail
                                    }
                    | _ -> return None
                })

    /// Whether the person still receives digests at the authorized address. The authorization's
    /// transaction ended before its evidence was acknowledged, so the person may have changed.
    let stillAddressed source installation (authorization: Authorization) token =
        DatabaseSession.read source token (fun connection ->
            task {
                do! admitted installation connection token

                let! rows =
                    DatabaseSession.rows
                        connection
                        "SELECT EXISTS(SELECT FROM claimgrind.actors WHERE actor_id=$1 AND enabled AND digest_email=$2)"
                        [|
                            box (ActorId.value authorization.Actor)
                            box (EmailAddress.format (fst authorization.Payload))
                        |]
                        token

                return DatabaseSession.value<bool> 0 (List.exactlyOne rows)
            })

    let private decodeOutcome value =
        Vocabulary.tryParse DigestOutcome.vocabulary value
        |> Option.defaultWith (fun () -> raise (RecordCorruptException "Invalid digest outcome."))

    let private settled source installation attemptId token =
        DatabaseSession.read source token (fun connection ->
            task {
                do! admitted installation connection token

                let! rows =
                    DatabaseSession.rows
                        connection
                        "SELECT outcome FROM claimgrind.digest_runs WHERE attempt_id=$1"
                        [| box attemptId |]
                        token

                return
                    rows
                    |> List.tryExactlyOne
                    |> Option.bind (DatabaseSession.optional<string> 0)
                    |> Option.map decodeOutcome
            })

    let complete (source: NpgsqlDataSource) installation attemptId outcome token =
        let write () =
            DatabaseSession.transaction
                source
                IsolationLevel.ReadCommitted
                token
                (fun connection transaction ->
                    task {
                        do! admitted installation connection token

                        let! changed =
                            DatabaseSession.execute
                                connection
                                """UPDATE claimgrind.digest_runs
                               SET outcome=$2,completed_at=GREATEST(authorized_at,claimgrind.digest_observed_at())
                               WHERE attempt_id=$1 AND outcome IS NULL"""
                                [| box attemptId; box (DigestOutcome.token outcome) |]
                                token

                        do! DatabaseSession.commit transaction token
                        return changed = 1
                    })

        task {
            try
                let! committed = write ()

                if committed then
                    return Some outcome
                else
                    return! settled source installation attemptId token
            with :? AdministrationOutcomeUnknownException ->
                return! settled source installation attemptId token
        }

    let reconcile (source: NpgsqlDataSource) installation token =
        DatabaseSession.transaction
            source
            IsolationLevel.ReadCommitted
            token
            (fun connection transaction ->
                task {
                    do! admitted installation connection token

                    let! _ =
                        DatabaseSession.execute
                            connection
                            """WITH clock AS MATERIALIZED (SELECT claimgrind.digest_observed_at() AS now),
                           stale AS MATERIALIZED (
                               SELECT attempt_id FROM claimgrind.digest_runs,clock
                               WHERE outcome IS NULL AND deadline<=clock.now
                               ORDER BY deadline,attempt_id LIMIT 128 FOR UPDATE OF digest_runs SKIP LOCKED
                           )
                           UPDATE claimgrind.digest_runs d SET outcome=$1,completed_at=clock.now
                           FROM stale,clock WHERE d.attempt_id=stale.attempt_id AND d.outcome IS NULL"""
                            [| box (DigestOutcome.token DigestOutcome.Unknown) |]
                            token

                    do! DatabaseSession.commit transaction token
                })

    let summary source installation token =
        DatabaseSession.read source token (fun connection ->
            task {
                do! admitted installation connection token

                let! rows =
                    DatabaseSession.rows
                        connection
                        """WITH clock AS MATERIALIZED (SELECT claimgrind.digest_observed_at() AS now)
                           SELECT outcome, outcome IS NULL AND deadline<=clock.now AS expired,count(*),
                                  max(greatest(0,extract(epoch from (clock.now-authorized_at))))::double precision
                           FROM claimgrind.digest_runs,clock GROUP BY outcome,expired"""
                        [||]
                        token

                return
                    rows
                    |> List.fold
                        (fun state row ->
                            let count = DatabaseSession.value<int64> 2 row

                            let unsettled =
                                { state with
                                    OldestUnsettledAge =
                                        max
                                            state.OldestUnsettledAge
                                            (DatabaseSession.optional<double> 3 row
                                             |> Option.map TimeSpan.FromSeconds)
                                }

                            match DatabaseSession.optional<string> 0 row with
                            | Some outcome ->
                                { state with
                                    Terminal =
                                        Map.add (decodeOutcome outcome) count state.Terminal
                                }
                            | None when DatabaseSession.value<bool> 1 row ->
                                { unsettled with Expired = count }
                            | None -> { unsettled with InFlight = count })
                        {
                            InFlight = 0L
                            OldestUnsettledAge = None
                            Expired = 0L
                            Terminal = Map.empty
                        }
            })
