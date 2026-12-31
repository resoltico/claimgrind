namespace ClaimGrind.Application.Storage




open ClaimGrind.Application
open ClaimGrind.Application.Contracts

open System
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open Npgsql
open ClaimGrind.Domain

module internal SessionRows =
    // Start locks browser order. Completion takes order, then principal, then ticket rows.
    // Person transitions take head then principals. Termination and restore take head
    // then order. Retrieval and renewal only lock the ticket and read committed facts.
    let lockOrder connection token =
        DatabaseSession.rows
            connection
            "SELECT position FROM claimgrind.browser_flow_order FOR UPDATE"
            [||]
            token

    let advanceOrder connection token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    "UPDATE claimgrind.browser_flow_order SET position=position+1 RETURNING position"
                    [||]
                    token

            return DatabaseSession.value<int64> 0 (List.exactlyOne rows)
        }

    let maximumPayload = 1048576

    // Status counts use the same database-instant deadline predicate as end_expired_sessions.
    let expiredPredicate =
        "(absolute_expiry <= $1 OR last_activity + idle_seconds * interval '1 second' <= $1)"

    /// Rows are keyed by the digest of the cookie key, so the stored table never holds a usable key.
    let digest (key: string) =
        Convert.ToHexStringLower(SHA256.HashData(Text.Encoding.UTF8.GetBytes key))

    let private count connection statement (parameters: objnull array) token =
        task {
            let! rows = DatabaseSession.rows connection statement parameters token
            return int (DatabaseSession.value<int64> 0 (List.exactlyOne rows))
        }

    let admitPayload (payload: byte array) =
        if payload.Length = 0 || payload.Length > maximumPayload then
            invalidArg (nameof payload) "The protected session ticket must be bounded."

    let now connection token =
        task {
            let! rows = DatabaseSession.rows connection "SELECT clock_timestamp()" [||] token
            return DatabaseSession.instant 0 rows.Head
        }

    let terminationCutoff connection token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    """SELECT greatest(o.termination_floor,r.credential_floor)
                       FROM claimgrind.browser_flow_order o CROSS JOIN claimgrind.recovery_generation r"""
                    [||]
                    token

            return
                DatabaseSession.optional<DateTime> 0 (List.exactlyOne rows)
                |> Option.map DateTimeOffset
        }

    let endRows connection (digests: string list) token =
        count
            connection
            "SELECT claimgrind.end_sessions($1::text[])"
            [| box (Array.ofList digests) |]
            token

    let remove connection key token = endRows connection [ digest key ] token

    /// Leaves room for one more live session of this person, of the kind that has a credential or of
    /// the kind that has none, so signing in without a second factor cannot end a proven session.
    /// Callers hold the order row.
    let makeRoom
        connection
        (principalKey: string)
        (credential: bool)
        (instant: DateTimeOffset)
        token
        =
        count
            connection
            """SELECT claimgrind.end_sessions(coalesce(array_agg(key_digest),'{}')) FROM (
                   SELECT key_digest FROM claimgrind.sessions
                   WHERE principal_key=$1 AND (credential_actor IS NOT NULL)=$4
                       AND absolute_expiry > $2
                       AND last_activity + idle_seconds * interval '1 second' > $2
                   ORDER BY last_activity DESC,created_at DESC,key_digest OFFSET $3) surplus"""
            [|
                box principalKey
                box instant
                box (SessionLimits.perPerson - 1)
                box credential
            |]
            token

    let pruneFlows connection (instant: DateTimeOffset) token =
        task {
            let! _ =
                DatabaseSession.execute
                    connection
                    "DELETE FROM claimgrind.browser_flows WHERE expires_at <= $1"
                    [| box instant |]
                    token

            // Callers hold the order row, so an earlier start cannot be enqueued after this prune.
            let! _ =
                DatabaseSession.execute
                    connection
                    "DELETE FROM claimgrind.browser_session_cuts WHERE expires_at <= $1"
                    [| box instant |]
                    token

            return ()
        }

    let pruneResults connection instant token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    """UPDATE claimgrind.browser_flow_order SET termination_floor=greatest(termination_floor,$1)
                       RETURNING termination_floor"""
                    [| box (OperationLifetime.cutoff instant) |]
                    token

            let floor = DatabaseSession.instant 0 (List.exactlyOne rows)

            let! _ =
                DatabaseSession.execute
                    connection
                    "DELETE FROM claimgrind.session_termination_results WHERE requested_at < $1"
                    [| box floor |]
                    token

            return ()
        }

    /// Refuses the sign-ins under way that have everything a cut names: the person, the session at
    /// the provider, or both. Sign-ins that start later are not concerned. Callers hold the order row,
    /// so a sign-in either stored its session before this, and the caller ends it, or finds the cut.
    let private cut
        connection
        (position: int64)
        (instant: DateTimeOffset)
        (principals: string option array)
        (provider: string option)
        token
        =
        task {
            do! pruneFlows connection instant token

            let! _ =
                DatabaseSession.execute
                    connection
                    """INSERT INTO claimgrind.browser_session_cuts(principal_key,provider_session,position,expires_at)
                       SELECT key,$4,$1,greatest($2,(SELECT max(expires_at) FROM claimgrind.browser_flows))
                       FROM unnest($3::text[]) key
                       ON CONFLICT ON CONSTRAINT browser_session_cuts_named DO UPDATE SET position=EXCLUDED.position,
                           expires_at=greatest(browser_session_cuts.expires_at,EXCLUDED.expires_at)"""
                    [|
                        box position
                        box (instant + SessionLimits.flowLifetime)
                        box (principals |> Array.map Option.toObj)
                        DatabaseSession.parameter provider
                    |]
                    token

            return ()
        }

    let cutProviderSession connection position instant provider principal token =
        cut connection position instant [| principal |] (Some provider) token

    let terminate connection position (instant: DateTimeOffset) (keys: string array) token =
        task {
            do! cut connection position instant (keys |> Array.map Some) None token

            return!
                count
                    connection
                    "SELECT claimgrind.end_principal_sessions($1::text[])"
                    [| box keys |]
                    token
        }

    let lockRow connection key token =
        DatabaseSession.rows
            connection
            "SELECT protected_ticket,payload_version,absolute_expiry,last_activity,idle_seconds,principal_key,recovery_generation,credential_actor,credential_generation,provider_session FROM claimgrind.claim_session($1)"
            [| box (digest key) |]
            token

    /// The facts the row's ticket must have been sealed to.
    let binding (installation: Installation) key row =
        {
            KeyDigest = digest key
            PrincipalKey = DatabaseSession.value<string> 5 row
            Installation = installation.InstallationId
            RecoveryGeneration = DatabaseSession.value<Guid> 6 row
            CredentialActor = DatabaseSession.optional<Guid> 7 row
            CredentialGeneration = DatabaseSession.optional<int64> 8 row
            ProviderSession = DatabaseSession.optional<string> 9 row
            AbsoluteExpiry = DatabaseSession.instant 2 row
            IdleSeconds = DatabaseSession.value<double> 4 row
        }

    let private wellFormed row =
        let idle = DatabaseSession.value<double> 4 row
        let payload = DatabaseSession.value<byte array> 0 row

        DatabaseSession.value<int> 1 row = 2
        && payload.Length > 0
        && payload.Length <= maximumPayload
        && Double.IsFinite idle
        && idle > 0.

    let private endReason instant row =
        if not (wellFormed row) || instant < DatabaseSession.instant 3 row then
            SessionEndReason.Invalid
        else
            SessionEndReason.Expired

    let valid instant row =
        let activity = DatabaseSession.instant 3 row
        let expiry = DatabaseSession.instant 2 row
        let idle = DatabaseSession.value<double> 4 row

        wellFormed row
        && instant >= activity
        && instant < expiry
        && (instant - activity).TotalSeconds < idle

    let current connection row token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    """SELECT EXISTS(SELECT FROM claimgrind.recovery_generation WHERE generation=$1)
                              AND ($2::uuid IS NULL OR EXISTS(SELECT FROM claimgrind.actors WHERE
                                  actor_id=$2 AND principal_key=$3 AND credential_generation=$4 AND enabled))"""
                    [|
                        box (DatabaseSession.value<Guid> 6 row)
                        DatabaseSession.parameter (DatabaseSession.optional<Guid> 7 row)
                        box (DatabaseSession.value<string> 5 row)
                        DatabaseSession.parameter (DatabaseSession.optional<int64> 8 row)
                    |]
                    token

            return DatabaseSession.value<bool> 0 (List.exactlyOne rows)
        }

    let withRow source installation key token action =
        DatabaseSession.transaction
            source
            Data.IsolationLevel.ReadCommitted
            token
            (fun connection transaction ->
                task {
                    let! _ = Transactions.configure connection Transactions.timeouts token
                    do! Baseline.requireExpected installation connection token
                    FailureDiagnostics.phase FailurePhase.Session
                    let! rows = lockRow connection key token
                    // This must remain a separate statement after FOR UPDATE has acquired the row.
                    let! instant = now connection token

                    let! credentialCurrent =
                        match rows with
                        | [ row ] when valid instant row -> current connection row token
                        | _ -> Task.FromResult false

                    let! result =
                        match rows with
                        | [ row ] when credentialCurrent ->
                            task { return! action connection instant row }
                        | [ row ] ->
                            task {
                                let! removed = remove connection key token

                                return
                                    {
                                        Value = None
                                        Ended =
                                            List.replicate
                                                removed
                                                (if valid instant row then
                                                     SessionEndReason.Invalid
                                                 else
                                                     endReason instant row)
                                    }
                            }
                        | [] -> Task.FromResult(SessionChanges.unchanged None)
                        | _ -> invalidOp "A session key must identify at most one row."

                    token.ThrowIfCancellationRequested()
                    FailureDiagnostics.phase FailurePhase.Commit
                    do! transaction.CommitAsync token
                    return result
                })

    let cleanup connection (instant: DateTimeOffset) token =
        count connection "SELECT claimgrind.end_expired_sessions($1,128)" [| box instant |] token

[<Sealed>]
type internal SessionStore(source: NpgsqlDataSource, installation: Installation) =
    interface ISessionStore with
        member _.StartFlow token =
            DatabaseSession.transaction
                source
                Data.IsolationLevel.ReadCommitted
                token
                (fun connection transaction ->
                    task {
                        let! _ = Transactions.configure connection Transactions.timeouts token
                        do! Baseline.requireExpected installation connection token
                        let! position = SessionRows.advanceOrder connection token
                        let! instant = SessionRows.now connection token

                        do! SessionRows.pruneFlows connection instant token

                        let! counts =
                            DatabaseSession.rows
                                connection
                                "SELECT count(*) FROM claimgrind.browser_flows"
                                [||]
                                token

                        if
                            DatabaseSession.value<int64> 0 (List.exactlyOne counts)
                            >= SessionLimits.flowCapacity
                        then
                            raise (IO.IOException "The browser sign-in flow store is full.")

                        let id = Guid.NewGuid()

                        let! _ =
                            DatabaseSession.execute
                                connection
                                "INSERT INTO claimgrind.browser_flows(flow_id,position,expires_at) VALUES ($1,$2,$3)"
                                [|
                                    box id
                                    box position
                                    box (instant + SessionLimits.flowLifetime)
                                |]
                                token

                        do! transaction.CommitAsync token
                        return id
                    })

        member _.Create(principal, login, protect, expiry, idle, absolute, token) =
            if idle <= TimeSpan.Zero || absolute < idle then
                invalidArg (nameof idle) "Session lifetimes must be positive and ordered."

            DatabaseSession.transaction
                source
                Data.IsolationLevel.ReadCommitted
                token
                (fun connection transaction ->
                    task {
                        let! _ = Transactions.configure connection Transactions.timeouts token
                        do! Baseline.requireExpected installation connection token
                        FailureDiagnostics.phase FailurePhase.Session
                        // The order lock also serializes the active-ticket capacity check.
                        let! _ = SessionRows.lockOrder connection token
                        let! _ = PrincipalLock.acquire connection principal token

                        let! instant = SessionRows.now connection token

                        let! signIn =
                            task {
                                match login with
                                | None -> return None
                                | Some completed ->
                                    let! rows =
                                        DatabaseSession.rows
                                            connection
                                            """DELETE FROM claimgrind.browser_flows f
                                                       WHERE flow_id=$1 AND expires_at > $2
                                                       AND NOT EXISTS (
                                                           SELECT FROM claimgrind.browser_session_cuts c
                                                           WHERE c.position >= f.position
                                                           AND ((c.principal_key=$3 AND c.provider_session IS NULL)
                                                             OR (c.principal_key=$3 AND c.provider_session=$4)
                                                             OR (c.principal_key IS NULL AND c.provider_session=$4)))
                                                       RETURNING position"""
                                            [|
                                                box completed.Flow
                                                box instant
                                                box (PrincipalKey.naturalKey principal)
                                                DatabaseSession.parameter completed.ProviderSession
                                            |]
                                            token

                                    if rows.IsEmpty then
                                        raise (
                                            Security.Authentication.AuthenticationException
                                                "The browser sign-in flow is unavailable."
                                        )

                                    return Some completed.Person
                            }

                        // Whoever signed in without an accepted method gets one fixed answer, so
                        // nothing about them is read.
                        let! recovery, admission =
                            task {
                                match signIn with
                                | Some(PersonSignIn.Unproven _) ->
                                    let! recovery = Credentials.recoveryGeneration connection token

                                    return recovery, BrowserAdmission.Unproven
                                | Some(PersonSignIn.Proven _)
                                | None ->
                                    let! state = Credentials.current connection principal token

                                    return
                                        state.RecoveryGeneration,
                                        signIn
                                        |> Option.map PersonSignIn.authentication
                                        |> Credentials.browser
                                            installation.InstallationId
                                            instant
                                            state
                                        |> BrowserAdmission.Proven
                            }

                        let actor, generation =
                            match admission with
                            | BrowserAdmission.Unproven
                            | BrowserAdmission.Proven BrowserCredential.StatusOnly -> None, None
                            | BrowserAdmission.Proven(BrowserCredential.Protected(_,
                                                                                  _,
                                                                                  actor,
                                                                                  generation)) ->
                                Some(ActorId.value actor), Some(Sequence.value generation)

                        // Completing the sign-in may take minutes; its lifetime runs from the
                        // authentication.
                        let authenticated =
                            signIn
                            |> Option.map PersonSignIn.authentication
                            |> Option.fold
                                (fun earliest value -> min earliest value.AuthenticatedAt)
                                instant

                        let deadline =
                            (min
                                (authenticated + absolute)
                                (defaultArg expiry DateTimeOffset.MaxValue))
                                .ToUniversalTime()

                        if deadline <= instant then
                            raise (
                                Security.Authentication.AuthenticationException
                                    "The session ticket has expired."
                            )

                        let! expired = SessionRows.cleanup connection instant token

                        let! surplus =
                            SessionRows.makeRoom
                                connection
                                (PrincipalKey.naturalKey principal)
                                actor.IsSome
                                instant
                                token

                        let! counts =
                            DatabaseSession.rows
                                connection
                                "SELECT count(*) FROM claimgrind.sessions WHERE absolute_expiry > $1 AND last_activity + idle_seconds * interval '1 second' > $1"
                                [| box instant |]
                                token

                        if
                            DatabaseSession.value<int64> 0 counts.Head
                            >= SessionLimits.sessionCapacity
                        then
                            raise (IO.IOException "The OIDC session store is full.")

                        let key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes 32)

                        let binding =
                            {
                                KeyDigest = SessionRows.digest key
                                PrincipalKey = PrincipalKey.naturalKey principal
                                Installation = installation.InstallationId
                                RecoveryGeneration = recovery
                                CredentialActor = actor
                                CredentialGeneration = generation
                                ProviderSession = login |> Option.bind _.ProviderSession
                                AbsoluteExpiry = deadline
                                IdleSeconds = idle.TotalSeconds
                            }

                        let payload = protect binding admission
                        SessionRows.admitPayload payload

                        let! _ =
                            DatabaseSession.execute
                                connection
                                "SELECT claimgrind.create_session($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)"
                                [|
                                    box binding.KeyDigest
                                    box binding.PrincipalKey
                                    box payload
                                    box recovery
                                    DatabaseSession.parameter actor
                                    DatabaseSession.parameter generation
                                    DatabaseSession.parameter binding.ProviderSession
                                    box instant
                                    box deadline
                                    box idle.TotalSeconds
                                |]
                                token

                        token.ThrowIfCancellationRequested()
                        FailureDiagnostics.phase FailurePhase.Commit
                        do! transaction.CommitAsync token

                        return
                            {
                                Value = key
                                Ended =
                                    List.replicate expired SessionEndReason.Expired
                                    @ List.replicate surplus SessionEndReason.PersonLimit
                            }
                    })

        member _.Retrieve(key, idleFor, token) =
            SessionRows.withRow source installation key token (fun connection instant row ->
                task {
                    let recorded = DatabaseSession.instant 3 row

                    let! activity =
                        match idleFor |> Option.map (fun age -> instant - age) with
                        | Some stated when stated > recorded ->
                            task {
                                let! _ =
                                    DatabaseSession.execute
                                        connection
                                        "SELECT claimgrind.touch_session($1,$2)"
                                        [| box (SessionRows.digest key); box stated |]
                                        token

                                return stated
                            }
                        | _ -> Task.FromResult recorded

                    let binding = SessionRows.binding installation key row

                    return
                        SessionChanges.unchanged (
                            Some
                                {
                                    Ticket =
                                        {
                                            Binding = binding
                                            Payload = DatabaseSession.value<byte array> 0 row
                                        }
                                    End =
                                        SessionEnd.from
                                            instant
                                            activity
                                            (TimeSpan.FromSeconds binding.IdleSeconds)
                                            binding.AbsoluteExpiry
                                }
                        )
                })

        member _.Renew(key, principal, protect, validateExisting, token) =
            task {
                let! changes =
                    SessionRows.withRow source installation key token (fun connection _ row ->
                        task {
                            let binding = SessionRows.binding installation key row

                            if
                                binding.PrincipalKey <> PrincipalKey.naturalKey principal
                                || not (
                                    validateExisting
                                        binding
                                        (DatabaseSession.value<byte array> 0 row)
                                )
                            then
                                let! removed = SessionRows.remove connection key token

                                return
                                    {
                                        Value = None
                                        Ended = List.replicate removed SessionEndReason.Invalid
                                    }
                            else
                                let payload = protect binding
                                SessionRows.admitPayload payload

                                let! _ =
                                    DatabaseSession.execute
                                        connection
                                        "SELECT claimgrind.renew_session($1,$2)"
                                        [| box binding.KeyDigest; box payload |]
                                        token

                                return SessionChanges.unchanged (Some())
                        })

                return { Value = (); Ended = changes.Ended }
            }

        member _.Remove(key, reason, token) =
            DatabaseSession.transaction
                source
                Data.IsolationLevel.ReadCommitted
                token
                (fun connection transaction ->
                    task {
                        let! _ = Transactions.configure connection Transactions.timeouts token
                        do! Baseline.requireExpected installation connection token
                        FailureDiagnostics.phase FailurePhase.Session
                        let! removed = SessionRows.remove connection key token
                        token.ThrowIfCancellationRequested()
                        FailureDiagnostics.phase FailurePhase.Commit
                        do! transaction.CommitAsync token

                        return
                            {
                                Value = ()
                                Ended = List.replicate removed reason
                            }
                    })

        member _.EndFromProvider(signOut, token) =
            DatabaseSession.transaction
                source
                Data.IsolationLevel.ReadCommitted
                token
                (fun connection transaction ->
                    task {
                        let! _ = Transactions.configure connection Transactions.timeouts token
                        do! Baseline.requireExpected installation connection token
                        FailureDiagnostics.phase FailurePhase.Session
                        // The order row keeps this wholly before or after a sign-in that completes now:
                        // one stored before is found here, and a later one finds the cut.
                        let! position = SessionRows.advanceOrder connection token
                        let! instant = SessionRows.now connection token

                        let find condition parameters =
                            DatabaseSession.rows
                                connection
                                ("SELECT key_digest,credential_actor FROM claimgrind.sessions WHERE "
                                 + condition)
                                parameters
                                token

                        let endProviderSession tag principal rows =
                            task {
                                do!
                                    SessionRows.cutProviderSession
                                        connection
                                        position
                                        instant
                                        tag
                                        principal
                                        token

                                return!
                                    SessionRows.endRows
                                        connection
                                        (rows |> List.map (DatabaseSession.value<string> 0))
                                        token
                            }

                        let! rows, ended =
                            match signOut with
                            | ProviderSignOut.Person person ->
                                task {
                                    let key = PrincipalKey.naturalKey person
                                    let! rows = find "principal_key=$1" [| box key |]

                                    let! ended =
                                        SessionRows.terminate
                                            connection
                                            position
                                            instant
                                            [| key |]
                                            token

                                    return rows, ended
                                }
                            | ProviderSignOut.Session(tag, None) ->
                                task {
                                    let! rows = find "provider_session=$1" [| box tag |]
                                    let! ended = endProviderSession tag None rows
                                    return rows, ended
                                }
                            | ProviderSignOut.Session(tag, Some person) ->
                                task {
                                    let key = PrincipalKey.naturalKey person

                                    let! rows =
                                        find
                                            "provider_session=$1 AND principal_key=$2"
                                            [| box tag; box key |]

                                    let! ended = endProviderSession tag (Some key) rows
                                    return rows, ended
                                }

                        FailureDiagnostics.phase FailurePhase.Commit
                        do! transaction.CommitAsync token

                        return
                            {
                                Value =
                                    rows
                                    |> List.choose (DatabaseSession.optional<Guid> 1)
                                    |> List.distinct
                                Ended = List.replicate ended SessionEndReason.ProviderSignOut
                            }
                    })
