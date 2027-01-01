namespace ClaimGrind.Application.Storage

open System
open System.Data
open System.Threading
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

/// Provider identity is taken from a connected primary, independent of the last checkpoint.
type internal WitnessPrimary =
    {
        Generation: Guid
        PrimaryId: Guid
        SystemId: int64
        Timeline: string
        Flushed: string
        CredentialFloor: DateTimeOffset option
        /// The ledger head committed when the position was read. Every acknowledgement anchors it.
        LedgerSequence: int64
        LedgerHash: byte array
    }

module internal WitnessPrimary =
    let samePrimary (expected: WitnessPrimary) (observed: WitnessPrimary) =
        observed.Generation = expected.Generation
        && observed.PrimaryId = expected.PrimaryId
        && observed.SystemId = expected.SystemId
        && observed.Timeline = expected.Timeline

    /// A PostgreSQL log sequence number in its text form, as an ordered value.
    let logPosition (text: string) =
        let half (value: string) =
            match
                UInt32.TryParse(
                    value,
                    Globalization.NumberStyles.AllowHexSpecifier,
                    Globalization.CultureInfo.InvariantCulture
                )
            with
            | true, part -> Some part
            | _ -> None

        match text.Split '/' with
        | [| high; low |] ->
            match half high, half low with
            | Some high, Some low -> Some((uint64 high <<< 32) ||| uint64 low)
            | _ -> None
        | _ -> None

    let private storedPosition text =
        logPosition text
        |> Option.defaultWith (fun () ->
            raise (RecordCorruptException "Invalid log sequence number."))

    /// Whether the witness recorded a flushed position beyond this primary's. The primary must be
    /// read after the witness answered: a position the witness recorded was flushed before it
    /// answered, and a primary's flushed position never moves back, so a writer acknowledging
    /// meanwhile cannot make an honest primary look behind.
    let behind (recorded: string option) (readAfterwards: WitnessPrimary) =
        recorded
        |> Option.exists (fun recorded ->
            storedPosition recorded > storedPosition readAfterwards.Flushed)

    let configureDisclosure connection token =
        DatabaseSession.execute connection "SET LOCAL synchronous_commit = 'local'" [||] token

    let read connection token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    """SELECT i.generation, c.system_identifier,
                              left(pg_catalog.pg_walfile_name(pg_catalog.pg_current_wal_insert_lsn()),8),
                              pg_catalog.pg_current_wal_flush_lsn()::text, i.primary_id, i.credential_floor,
                              h.sequence, h.entry_hash
                       FROM claimgrind.recovery_generation i CROSS JOIN pg_catalog.pg_control_system() c
                            CROSS JOIN claimgrind.ledger_head h
                       WHERE NOT pg_catalog.pg_is_in_recovery() AND current_setting('fsync')='on'"""
                    [||]
                    token

            match rows with
            | [ row ] ->
                return
                    {
                        Generation = DatabaseSession.value<Guid> 0 row
                        PrimaryId = DatabaseSession.value<Guid> 4 row
                        SystemId = DatabaseSession.value<int64> 1 row
                        Timeline = DatabaseSession.value<string> 2 row
                        Flushed = DatabaseSession.value<string> 3 row
                        CredentialFloor =
                            DatabaseSession.optional<DateTime> 5 row |> Option.map DateTimeOffset
                        LedgerSequence = DatabaseSession.value<int64> 6 row
                        LedgerHash = DatabaseSession.value<byte array> 7 row
                    }
            | _ ->
                return
                    raise (RecordCorruptException "Disclosure evidence requires a durable primary.")
        }

module internal WitnessCluster =
    let private admission mainSystemId connection token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    """SELECT pg_catalog.obj_description(pg_catalog.to_regnamespace('claimgrind_witness'),'pg_namespace'),
                              system_identifier<>$1 AND NOT pg_catalog.pg_is_in_recovery() AND current_setting('fsync')='on'
                       FROM pg_catalog.pg_control_system()"""
                    [| box mainSystemId |]
                    token

            let row = List.exactlyOne rows

            let compatible =
                DatabaseSession.optional<string> 0 row = Some InstallationFormat.Identity

            return compatible, DatabaseSession.value<bool> 1 row
        }

    let isIndependent mainSystemId connection token =
        task {
            let! compatible, independent = admission mainSystemId connection token
            return compatible && independent
        }

    let requireIndependent mainSystemId connection token =
        task {
            let! compatible, independent = admission mainSystemId connection token

            if not independent then
                raise (OperatorFaultException OperatorFault.ConnectionFileInvalid)

            if not compatible then
                raise (OperatorFaultException OperatorFault.WitnessMismatch)
        }

[<RequireQualifiedAccess>]
type WitnessAdmission =
    | Active
    | Inactive
    | Unavailable
    /// The primary did not report its ledger head, so the witness was not asked; this is no
    /// witness outage.
    | RegisterUnavailable

/// Whether the witness answers, as its calls find it. One failed call opens an outage and one
/// answered call ends it; each change is reported once, however many requests meet it.
[<Sealed>]
type internal WitnessAvailability() =
    let sync = obj ()
    let mutable answeredAt = Diagnostics.Stopwatch.GetTimestamp()
    let mutable outageSince: int64 option = None
    let mutable refused = 0L

    do ApplicationMetrics.witnessAvailable true

    /// The witness answered, whatever it decided.
    member _.Answered() =
        lock sync (fun () ->
            answeredAt <- Diagnostics.Stopwatch.GetTimestamp()

            match outageSince with
            | None -> ()
            | Some since ->
                let count = refused
                outageSince <- None
                refused <- 0L
                ApplicationMetrics.witnessAvailable true

                SecurityEvents.reportWitnessRecovered
                    (Diagnostics.Stopwatch.GetElapsedTime(since, answeredAt))
                    count)

    /// A call that started at this timestamp got no answer. One answered since then is later
    /// evidence, so the failure opens no outage.
    member _.Failed(started: int64) =
        lock sync (fun () ->
            if outageSince.IsNone && started >= answeredAt then
                outageSince <- Some started
                ApplicationMetrics.witnessAvailable false
                SecurityEvents.report SecurityEvent.WitnessUnavailable 1)

    /// A reply was refused, or sent unanchored, because the witness did not answer.
    member _.Refused() =
        lock sync (fun () ->
            if outageSince.IsSome then
                refused <- refused + 1L)

    member _.OutageExceeds(duration: TimeSpan) =
        lock sync (fun () ->
            outageSince
            |> Option.exists (fun since -> Diagnostics.Stopwatch.GetElapsedTime since > duration))

/// The message an acknowledgement's HMAC covers, as `claimgrind_witness.acknowledged` rebuilds it:
/// the kind, the primary it names, its flushed position and the kind's own fields. Variable-length
/// fields carry a 32-bit big-endian length; integers are big-endian; UUIDs are in RFC 4122 order.
module internal AcknowledgementMessage =
    let private int32Bytes (value: int) =
        let bytes = Array.zeroCreate<byte> 4
        Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(), value)
        bytes

    let int64 (value: int64) =
        let bytes = Array.zeroCreate<byte> 8
        Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(), value)
        bytes

    let field (bytes: byte array) =
        Array.append (int32Bytes bytes.Length) bytes

    let private epoch = DateOnly(2000, 1, 1).DayNumber

    /// Days since 2000-01-01, as PostgreSQL subtracts dates.
    let date (value: DateOnly) = int32Bytes (value.DayNumber - epoch)

    let private text (value: string) =
        field (Text.Encoding.UTF8.GetBytes value)

    let message
        (kind: string)
        (installation: Guid)
        (primary: WitnessPrimary)
        (fields: byte array list)
        =
        Array.concat (
            [
                Text.Encoding.UTF8.GetBytes $"claimgrind witness {kind} v1"
                installation.ToByteArray(true)
                primary.Generation.ToByteArray(true)
                int64 primary.SystemId
                text primary.Timeline
                primary.PrimaryId.ToByteArray(true)
                text primary.Flushed
            ]
            @ fields
        )

/// No case, actor, or disclosure content enters these calls. Each acknowledgement carries an HMAC
/// under the key derived from the ledger signing key, which the witness holds from enrollment.
type internal RecoveryWitness
    (source: NpgsqlDataSource, installationId: Guid, signer: LedgerSigningKey) =
    static let workloadCapacity = 4
    let admission = new SemaphoreSlim(workloadCapacity, workloadCapacity)
    let observation = new SemaphoreSlim(1, 1)
    let anchoring = new SemaphoreSlim(1, 1)
    let availability = WitnessAvailability()

    /// Opening a connection takes about eight round trips and a call on an open one about four,
    /// so each has its own budget. Waiting for a permit counts as opening.
    static let openBudget = TimeSpan.FromSeconds 3.
    static let callBudget = TimeSpan.FromSeconds 1.
    /// How long past a budget the provider may take to report the failure itself.
    static let settling = TimeSpan.FromMilliseconds 250.

    /// Confirms the witness is independent and runs one statement in its own transaction.
    let transact primary sql extra (answering: unit -> unit) ct =
        DatabaseSession.transaction source IsolationLevel.ReadCommitted ct (fun connection tx ->
            task {
                answering ()
                FailureDiagnostics.phase FailurePhase.Call

                let! _ =
                    DatabaseSession.execute
                        connection
                        "SET LOCAL statement_timeout='750ms'; SET LOCAL lock_timeout='750ms'; SET LOCAL synchronous_commit='local'"
                        [||]
                        ct

                let! independent = WitnessCluster.isIndependent primary.SystemId connection ct

                if not independent then
                    return WitnessAdmission.Inactive
                else
                    let! result =
                        DatabaseSession.rows
                            connection
                            sql
                            (Array.append
                                [|
                                    box installationId
                                    box primary.Generation
                                    box primary.SystemId
                                    box primary.Timeline
                                    box primary.PrimaryId
                                |]
                                extra)
                            ct

                    do! DatabaseSession.commit tx ct

                    return
                        if DatabaseSession.value<bool> 0 (List.exactlyOne result) then
                            WitnessAdmission.Active
                        else
                            WitnessAdmission.Inactive
            })

    /// Answers within the budgets whatever the provider does. On a silent path the provider can
    /// take several more seconds to give a cancelled command up; it then finishes by itself,
    /// holding its permit, and an answer that arrives that late is not one the caller had.
    let call (permits: SemaphoreSlim) primary sql extra (token: CancellationToken) =
        task {
            use _dependency = FailureDiagnostics.within StorageDependency.Witness
            token.ThrowIfCancellationRequested()
            let requested = Diagnostics.Stopwatch.GetTimestamp()
            let deadline = CancellationTokenSource.CreateLinkedTokenSource token
            let expiry = new CancellationTokenSource()

            let allow (budget: TimeSpan) =
                deadline.CancelAfter budget
                expiry.CancelAfter(budget + settling)

            allow openBudget

            let expired =
                Threading.Tasks.TaskCompletionSource<WitnessAdmission>(
                    Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                )

            expiry.Token.Register(fun () ->
                expired.TrySetResult WitnessAdmission.Unavailable |> ignore)
            |> ignore

            let started = ref (Diagnostics.Stopwatch.GetTimestamp())
            // When the open transaction began its call; zero while the connection is opening.
            let calling = ref 0L

            let work =
                task {
                    try
                        let! admitted =
                            task {
                                try
                                    do! permits.WaitAsync deadline.Token
                                    return true
                                with :? OperationCanceledException when
                                    not token.IsCancellationRequested ->
                                    // The calls holding the permits decide whether the witness
                                    // answers.
                                    return false
                            }

                        if not admitted then
                            // No call failed, so no transaction reports this wait.
                            FailureDiagnostics.reportTimed
                                FailurePhase.Admission
                                (Diagnostics.Stopwatch.GetElapsedTime requested)
                                (TimeoutException "No witness permit was free within the budget.")

                            return WitnessAdmission.Unavailable
                        else
                            try
                                try
                                    started.Value <- Diagnostics.Stopwatch.GetTimestamp()

                                    let! answer =
                                        transact
                                            primary
                                            sql
                                            extra
                                            (fun () ->
                                                calling.Value <-
                                                    Diagnostics.Stopwatch.GetTimestamp()

                                                allow callBudget)
                                            deadline.Token

                                    if not expired.Task.IsCompleted then
                                        availability.Answered()

                                    return answer
                                with
                                | _ when token.IsCancellationRequested ->
                                    return raise (OperationCanceledException(token))
                                | (:? NpgsqlException | :? TimeoutException | :? OperationCanceledException | :? IO.IOException | :? AdministrationOutcomeUnknownException) ->
                                    // The transaction reported the failure with its phase and
                                    // elapsed time.
                                    if not expired.Task.IsCompleted then
                                        availability.Failed started.Value

                                    return WitnessAdmission.Unavailable
                            finally
                                permits.Release() |> ignore
                    finally
                        deadline.Dispose()
                        expiry.Dispose()
                }

            let! first = Threading.Tasks.Task.WhenAny(work, expired.Task)

            if obj.ReferenceEquals(first, expired.Task) then
                token.ThrowIfCancellationRequested()
                availability.Failed started.Value

                // The provider has not given the command up, so its transaction has not reported
                // the failure; name the phase the budget ran out in.
                let phase, since =
                    if calling.Value <> 0L then
                        FailurePhase.Call, calling.Value
                    else
                        // Waiting for a permit counts as opening, as the budget does.
                        FailurePhase.Open, requested

                FailureDiagnostics.reportTimed
                    phase
                    (Diagnostics.Stopwatch.GetElapsedTime since)
                    (TimeoutException "The witness did not answer within the budget.")

            return! first
        }

    let mac kind primary fields =
        box (
            signer.AcknowledgeWitness(
                AcknowledgementMessage.message kind installationId primary fields
            )
        )

    let active operation =
        task {
            let! result = operation
            return result = WitnessAdmission.Active
        }

    static member WorkloadCapacity = workloadCapacity
    static member OpenBudget = openBudget
    static member CallBudget = callBudget

    /// What a provider gets, once a budget is spent, to report the failure itself.
    static member Settling = settling

    /// On a path that delivers nothing the provider ignores cancellation while it connects, and
    /// cancels a command by connecting again and waiting, for as long as a command may run, for the
    /// server to close. Its own timeouts are what end these.
    static member Bound(settings: NpgsqlConnectionStringBuilder) =
        settings.Timeout <- int openBudget.TotalSeconds
        settings.CommandTimeout <- int callBudget.TotalSeconds
        settings.CancellationTimeout <- 500

    member _.Availability = availability

    member private _.Check(permits, primary, token) =
        call
            permits
            primary
            "SELECT claimgrind_witness.is_active($1,$2,$3,$4,$5,$6)"
            [| DatabaseSession.parameter primary.CredentialFloor |]
            token

    member this.Observe(primary, token) = this.Check(observation, primary, token)
    member this.Admission(primary, token) = this.Check(admission, primary, token)

    member this.IsActive(primary, token) = active (this.Admission(primary, token))

    /// The runtime login reads the witness's anchors through its definer function.
    member _.Source = source

    member _.Acknowledge(primary, position: DisclosureStorage.DisclosurePosition, token) =
        call
            admission
            primary
            "SELECT claimgrind_witness.acknowledge_disclosure($1,$2,$3,$4,$5,$6::pg_lsn,$7,$8,$9,$10,$11)"
            [|
                box primary.Flushed
                box position.Id
                box position.Hash
                box primary.LedgerSequence
                box primary.LedgerHash
                mac
                    "acknowledge_disclosure"
                    primary
                    [
                        AcknowledgementMessage.int64 position.Id
                        AcknowledgementMessage.field position.Hash
                        AcknowledgementMessage.int64 primary.LedgerSequence
                        AcknowledgementMessage.field primary.LedgerHash
                    ]
            |]
            token

    member _.DispatchOpen(primary, scheduled: DateOnly, token) =
        active
        <| call
            admission
            primary
            "SELECT claimgrind_witness.dispatch_open($1,$2,$3,$4,$5,$6)"
            [| box scheduled |]
            token

    member _.AcknowledgeDispatch
        (
            primary,
            scheduled: DateOnly,
            authorized: DateOnly,
            position: DisclosureStorage.DisclosurePosition,
            token
        ) =
        call
            admission
            primary
            "SELECT claimgrind_witness.acknowledge_dispatch($1,$2,$3,$4,$5,$6::pg_lsn,$7,$8,$9,$10,$11,$12,$13)"
            [|
                box primary.Flushed
                box scheduled
                box authorized
                box position.Id
                box position.Hash
                box primary.LedgerSequence
                box primary.LedgerHash
                mac
                    "acknowledge_dispatch"
                    primary
                    [
                        AcknowledgementMessage.date scheduled
                        AcknowledgementMessage.date authorized
                        AcknowledgementMessage.int64 position.Id
                        AcknowledgementMessage.field position.Hash
                        AcknowledgementMessage.int64 primary.LedgerSequence
                        AcknowledgementMessage.field primary.LedgerHash
                    ]
            |]
            token

    /// Anchors the committed ledger head. The witness refuses a lower sequence, another hash at
    /// the anchored one, or a flushed position behind one already acknowledged.
    member _.AcknowledgeLedger(primary, sequence: int64, hash: byte array, token) =
        call
            admission
            primary
            "SELECT claimgrind_witness.acknowledge_ledger($1,$2,$3,$4,$5,$6::pg_lsn,$7,$8,$9)"
            [|
                box primary.Flushed
                box sequence
                box hash
                mac
                    "acknowledge_ledger"
                    primary
                    [ AcknowledgementMessage.int64 sequence; AcknowledgementMessage.field hash ]
            |]
            token

    /// Confirms in one call that this primary is still the active one and anchors its committed
    /// ledger head. Only the ledger anchor calls it, one flight at a time.
    member _.AnchorHead(primary, floor: DateTimeOffset option, token) =
        call
            anchoring
            primary
            """SELECT CASE WHEN claimgrind_witness.is_active($1,$2,$3,$4,$5,$9)
                           THEN claimgrind_witness.acknowledge_ledger($1,$2,$3,$4,$5,$6::pg_lsn,$7,$8,$10)
                           ELSE false END"""
            [|
                box primary.Flushed
                box primary.LedgerSequence
                box primary.LedgerHash
                DatabaseSession.parameter floor
                mac
                    "acknowledge_ledger"
                    primary
                    [
                        AcknowledgementMessage.int64 primary.LedgerSequence
                        AcknowledgementMessage.field primary.LedgerHash
                    ]
            |]
            token

    interface IDisposable with
        member _.Dispose() =
            // The permits hold no wait handle, and a call the provider is still giving up releases
            // its permit after this.
            source.Dispose()

module internal WitnessAcknowledgement =
    /// The witness refuses a flushed position below one it recorded, which a rolled-back primary
    /// reports. Concurrent requests can reach the witness in another order than they read the
    /// position, so a refusal is retried with a fresh read of the same primary: a primary that was
    /// not rolled back has since flushed at least as far as any position acknowledged before it.
    let withFreshPosition
        (refresh: unit -> Threading.Tasks.Task<WitnessPrimary>)
        (admitted: WitnessPrimary)
        (first: WitnessPrimary)
        (attempt: WitnessPrimary -> Threading.Tasks.Task<WitnessAdmission>)
        =
        task {
            let mutable primary = first
            let mutable result = WitnessAdmission.Inactive
            let mutable remaining = 3

            while remaining > 0 do
                remaining <- remaining - 1

                if WitnessPrimary.samePrimary admitted primary then
                    let! admission = attempt primary
                    result <- admission

                    if admission = WitnessAdmission.Inactive && remaining > 0 then
                        let! next = refresh ()
                        primary <- next
                    else
                        remaining <- 0
                else
                    result <- WitnessAdmission.Inactive
                    remaining <- 0

            return result
        }

/// Anchors the committed ledger head in the recovery witness before the writer answers. Callers
/// share flights: a caller waits for a flight that started after it asked, so that flight read the
/// head after any commit the caller made and confirmed the primary active after the caller arrived.
/// One flight runs at a time; callers that ask during a flight share the next one.
type internal LedgerAnchor
    (
        witness: RecoveryWitness,
        admitted: WitnessPrimary,
        read: CancellationToken -> Threading.Tasks.Task<WitnessPrimary>
    ) =
    static let readBudget = TimeSpan.FromSeconds 2.
    let sync = obj ()

    /// One read at a time, so that reads abandoned on a silent path hold one pooled connection.
    let reading = new SemaphoreSlim(1)

    let waiting =
        Collections.Generic.List<Threading.Tasks.TaskCompletionSource<WitnessAdmission>>()

    let mutable flying = false
    let mutable current: Threading.Tasks.Task<WitnessAdmission> option = None
    let mutable anchored: int64 option = None
    let mutable flights = 0L

    let fresh () =
        task {
            let deadline = new CancellationTokenSource(readBudget)

            let work =
                task {
                    try
                        do! reading.WaitAsync deadline.Token

                        try
                            return! read deadline.Token
                        finally
                            reading.Release() |> ignore
                    finally
                        deadline.Dispose()
                }

            try
                // On a silent path the provider ends the read long after its cancellation; the
                // requests waiting for this flight do not wait for that.
                return! work.WaitAsync(readBudget + RecoveryWitness.Settling)
            with
            | :? NpgsqlException
            | :? TimeoutException
            | :? OperationCanceledException
            | :? IO.IOException as error ->
                FailureDiagnostics.report error

                return
                    raise (TimeoutException("The primary did not report its ledger head.", error))
        }

    let attempt () =
        task {
            Interlocked.Increment(&flights) |> ignore

            try
                let! first = fresh ()
                let used = ref first

                let! result =
                    WitnessAcknowledgement.withFreshPosition fresh admitted first (fun primary ->
                        used.Value <- primary

                        witness.AnchorHead(
                            primary,
                            admitted.CredentialFloor,
                            CancellationToken.None
                        ))

                if result = WitnessAdmission.Active then
                    lock sync (fun () ->
                        anchored <- Some(max used.Value.LedgerSequence (defaultArg anchored 0L)))

                return result
            with :? TimeoutException ->
                return WitnessAdmission.RegisterUnavailable
        }

    let take () =
        lock sync (fun () ->
            if waiting.Count = 0 then
                flying <- false
                current <- None
                [||]
            else
                let batch = waiting.ToArray()
                waiting.Clear()
                current <- Some batch[0].Task
                batch)

    let drain () =
        task {
            let mutable batch = take ()

            while batch.Length > 0 do
                let! outcome =
                    task {
                        try
                            let! result = attempt ()
                            return Ok result
                        with error ->
                            return Error error
                    }

                // The flight is over before anyone learns its result: a caller it wakes that
                // needs a later head must wait for the next flight, never join this one again.
                lock sync (fun () -> current <- None)

                for waiter in batch do
                    match outcome with
                    | Ok result -> waiter.TrySetResult result |> ignore
                    | Error error -> waiter.TrySetException error |> ignore

                batch <- take ()
        }

    /// The highest ledger sequence a flight anchored; unknown until the first flight succeeds.
    member _.Anchored = lock sync (fun () -> anchored)

    /// Whether the witness has anchored a head at or after this sequence.
    member _.Covers(sequence: int64) =
        lock sync (fun () -> anchored |> Option.exists (fun head -> head >= sequence))

    /// Flights started, for growth checks.
    member _.Flights = Interlocked.Read(&flights)

    /// Waits for a flight that starts after this call. Cancelling stops the wait, not the flight.
    /// Joins the flight in progress when one runs and joinRunning allows it; otherwise waits for
    /// the next flight, starting one when none is scheduled. One lock decides, so a caller never
    /// misses a flight that started while it decided.
    member private _.Await(joinRunning: bool, token: CancellationToken) =
        let waiter =
            Threading.Tasks.TaskCompletionSource<WitnessAdmission>(
                Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
            )

        // Once an outage outlasts a connection attempt, one flight at a time tests the witness
        // and callers that would wait for it are refused at once, holding no request permit.
        let known = witness.Availability.OutageExceeds RecoveryWitness.OpenBudget

        let flight, start =
            lock sync (fun () ->
                match current with
                | _ when known && flying ->
                    Threading.Tasks.Task.FromResult WitnessAdmission.Unavailable, false
                | Some running when joinRunning -> running, false
                | _ ->
                    waiting.Add waiter

                    if flying then
                        waiter.Task, false
                    else
                        flying <- true
                        waiter.Task, true)

        if start then
            Threading.Tasks.Task.Run(fun () -> drain () :> Threading.Tasks.Task) |> ignore

        flight.WaitAsync token

    member private _.Counted result =
        if result = WitnessAdmission.Unavailable then
            witness.Availability.Refused()

        result

    /// Waits for a flight that starts after this call. Cancelling stops the wait, not the flight.
    member this.Fresh(token: CancellationToken) =
        task {
            let! result = this.Await(false, token)
            return this.Counted result
        }

    /// Waits until the witness anchored a head at or after this sequence. It joins a flight in
    /// progress, whose head may already reach it, and otherwise the next flight. A flight that
    /// starts after the first one this call awaited read the head after the commit, so at most
    /// three flights are awaited.
    member this.Ensure(sequence: int64, token: CancellationToken) =
        task {
            let mutable result = None
            let mutable rounds = 0

            while result.IsNone do
                if this.Covers sequence then
                    result <- Some WitnessAdmission.Active
                elif rounds = 3 then
                    result <- Some(invalidOp "Flights after the commit did not reach it.")
                else
                    rounds <- rounds + 1
                    let! awaited = this.Await(true, token)

                    if awaited <> WitnessAdmission.Active then
                        result <- Some awaited

            return this.Counted result.Value
        }

module internal WitnessEnrollment =
    let enroll
        (source: NpgsqlDataSource)
        (witness: NpgsqlDataSource)
        (signer: LedgerSigningKey)
        installation
        token
        =
        task {
            let! primary, eligible, checkpoint =
                DatabaseSession.read source token (fun connection ->
                    task {
                        let! primary = WitnessPrimary.read connection token

                        let! rows =
                            DatabaseSession.rows
                                connection
                                """SELECT i.installation_id=$1 AND i.ledger_public_key=$2 AND m.publication_generation=0
                                    AND NOT EXISTS(SELECT FROM claimgrind.disclosure_trail)
                                    FROM claimgrind.installation i CROSS JOIN claimgrind.register_maintenance m"""
                                [| box installation; box signer.PublicKey |]
                                token

                        let! checkpoint = CheckpointEvidence.read connection installation token

                        return
                            primary,
                            DatabaseSession.value<bool> 0 (List.exactlyOne rows),
                            checkpoint
                    })

            if eligible then
                return!
                    DatabaseSession.transaction
                        witness
                        IsolationLevel.ReadCommitted
                        token
                        (fun connection tx ->
                            task {
                                do!
                                    WitnessCluster.requireIndependent
                                        primary.SystemId
                                        connection
                                        token

                                let! _ = WitnessPrimary.configureDisclosure connection token

                                let! _ =
                                    DatabaseSession.execute
                                        connection
                                        "SELECT claimgrind_witness.enroll($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)"
                                        [|
                                            box installation
                                            box primary.Generation
                                            box primary.SystemId
                                            box primary.Timeline
                                            box primary.PrimaryId
                                            box (Sequence.value checkpoint.Position.Sequence)
                                            box (EntryHash.toBytes checkpoint.Position.EntryHash)
                                            DatabaseSession.parameter (
                                                checkpoint.ExpiredBefore |> Option.map _.UtcTicks
                                            )
                                            box (int16 DisclosureTrail.retentionMonths)
                                            box signer.PublicKey
                                            box signer.WitnessKey
                                        |]
                                        token

                                do! DatabaseSession.commit tx token
                                return primary
                            })
            else
                return primary
        }

module internal WitnessRestore =
    type Fence =
        {
            PrimaryId: Guid
            SystemId: int64
            Timeline: string
            Required: string option
            DispatchDates: (DateOnly * DateOnly) option
            Suppressed: DateOnly option
            Gap: bool
            AlreadyActive: bool
            Evidence: byte array option
            SealedEvidence: byte array option
            SealedApproval: byte array option
            CheckpointDigest: byte array option
            RequiredCheckpoint: InstallationCheckpoint
            Preparation: byte array option
            CredentialFloor: DateTimeOffset option
        }

    let fence source systemId installation transition token =
        DatabaseSession.read source token (fun connection ->
            task {
                do! WitnessCluster.requireIndependent systemId connection token

                let! rows =
                    DatabaseSession.rows
                        connection
                        """SELECT system_id,timeline,disclosure_lsn,latest_dispatch,suppress_through,gap,already_active,
                                  primary_id,fence_digest,sealed_digest,preparation_digest,sealed_approval,
                                  checkpoint_digest,required_sequence,required_hash,required_expiry_ticks,
                                  credential_floor,latest_occurrence
                           FROM claimgrind_witness.fence_state($1,$2)"""
                        [| box installation; box transition |]
                        token

                return
                    match rows with
                    | [ row ] ->
                        let dates =
                            match
                                DatabaseSession.optional<DateOnly> 17 row,
                                DatabaseSession.optional<DateOnly> 3 row
                            with
                            | None, None -> None
                            | Some scheduled, Some authorized when scheduled <= authorized ->
                                Some(scheduled, authorized)
                            | _ -> raise (RecordCorruptException "Invalid witness dispatch dates.")

                        Some
                            {
                                PrimaryId = DatabaseSession.value 7 row
                                SystemId = DatabaseSession.value 0 row
                                Timeline = DatabaseSession.value 1 row
                                Required = DatabaseSession.optional 2 row
                                DispatchDates = dates
                                Suppressed = DatabaseSession.optional 4 row
                                Gap = DatabaseSession.value 5 row
                                AlreadyActive = DatabaseSession.value 6 row
                                Evidence = DatabaseSession.optional 8 row
                                SealedEvidence = DatabaseSession.optional 9 row
                                Preparation = DatabaseSession.optional 10 row
                                SealedApproval = DatabaseSession.optional 11 row
                                CheckpointDigest = DatabaseSession.optional 12 row
                                CredentialFloor =
                                    DatabaseSession.optional<DateTime> 16 row
                                    |> Option.map DateTimeOffset
                                RequiredCheckpoint =
                                    CheckpointEvidence.fromStorage
                                        installation
                                        (DatabaseSession.value 13 row)
                                        (DatabaseSession.value 14 row)
                                        (DatabaseSession.optional 15 row)
                            }
                    | _ -> None
            })

    // PostgreSQL's history file names the parent, then records its final position on the child.
    let forkPoint (timeline: string) (history: string) =
        let parent =
            UInt32.Parse(
                timeline,
                Globalization.NumberStyles.AllowHexSpecifier,
                Globalization.CultureInfo.InvariantCulture
            )

        history.Split '\n'
        |> Array.map _.Trim()
        |> Array.filter (fun line -> line.Length > 0 && not (line.StartsWith('#')))
        |> Array.tryPick (fun line ->
            let fields = line.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)

            if fields.Length >= 2 then
                match
                    UInt32.TryParse(
                        fields[0],
                        Globalization.NumberStyles.None,
                        Globalization.CultureInfo.InvariantCulture
                    )
                with
                | true, actual when
                    actual = parent && (WitnessPrimary.logPosition fields[1]).IsSome
                    ->
                    Some fields[1]
                | _ -> None
            else
                None)

    let provesCoverage (primary: WitnessPrimary) old fork =
        match old.Required, fork with
        | None, _ -> true
        | Some required, Some split when
            primary.SystemId = old.SystemId && primary.Timeline <> old.Timeline
            ->
            match
                WitnessPrimary.logPosition required,
                WitnessPrimary.logPosition split,
                WitnessPrimary.logPosition primary.Flushed
            with
            | Some needed, Some forked, Some flushed -> needed <= forked && forked <= flushed
            | _ -> false
        | _ -> false

    let widenReopenFloor source installation (primary: WitnessPrimary) (date: DateOnly) token =
        DatabaseSession.transaction source IsolationLevel.ReadCommitted token (fun connection tx ->
            task {
                do! WitnessCluster.requireIndependent primary.SystemId connection token
                let! _ = WitnessPrimary.configureDisclosure connection token

                let! rows =
                    DatabaseSession.rows
                        connection
                        """SELECT CASE WHEN current_setting('fsync')='on' THEN
                               claimgrind_witness.widen_reopen_floor($1,$2,$3,$4,$5,$6) ELSE false END"""
                        [|
                            box installation
                            box primary.Generation
                            box primary.PrimaryId
                            box primary.SystemId
                            box primary.Timeline
                            box date
                        |]
                        token

                do! DatabaseSession.commit tx token
                return DatabaseSession.value<bool> 0 (List.exactlyOne rows)
            })

    let sealFence
        source
        installation
        transition
        (primary: WitnessPrimary)
        fork
        (evidence: byte array)
        (target: Guid)
        (approval: byte array)
        (checkpointDigest: byte array)
        token
        =
        DatabaseSession.transaction source IsolationLevel.ReadCommitted token (fun connection tx ->
            task {
                do! WitnessCluster.requireIndependent primary.SystemId connection token
                let! _ = WitnessPrimary.configureDisclosure connection token

                let! rows =
                    DatabaseSession.rows
                        connection
                        """SELECT CASE WHEN current_setting('fsync')='on' THEN
                               claimgrind_witness.seal_fence($1,$2,$3,$4,$5,$6::pg_lsn,$7::pg_lsn,$8,$9,$10)
                               ELSE false END"""
                        [|
                            box installation
                            box transition
                            box evidence
                            box primary.SystemId
                            box primary.Timeline
                            box primary.Flushed
                            DatabaseSession.parameter fork
                            box target
                            box approval
                            box checkpointDigest
                        |]
                        token

                do! DatabaseSession.commit tx token
                return DatabaseSession.value<bool> 0 (List.exactlyOne rows)
            })

    /// Sample the independently owned provider while the chosen target is fenced.
    let credentialClock source systemId installation transition token =
        DatabaseSession.read source token (fun connection ->
            task {
                do! WitnessCluster.requireIndependent systemId connection token

                let! rows =
                    DatabaseSession.rows
                        connection
                        "SELECT observed_at,credential_floor FROM claimgrind_witness.credential_clock($1,$2)"
                        [| box installation; box transition |]
                        token

                return
                    rows
                    |> List.tryExactlyOne
                    |> Option.map (fun row ->
                        DatabaseSession.instant 0 row,
                        DatabaseSession.optional<DateTime> 1 row |> Option.map DateTimeOffset)
            })

    let bindTarget
        source
        installation
        transition
        (primary: WitnessPrimary)
        (evidence: byte array)
        (preparation: byte array)
        (checkpoint: InstallationCheckpoint)
        (credentialFloor: DateTimeOffset)
        token
        =
        DatabaseSession.transaction source IsolationLevel.ReadCommitted token (fun connection tx ->
            task {
                do! WitnessCluster.requireIndependent primary.SystemId connection token
                let! _ = WitnessPrimary.configureDisclosure connection token

                let! rows =
                    DatabaseSession.rows
                        connection
                        """SELECT CASE WHEN current_setting('fsync')='on' THEN
                              claimgrind_witness.prepare_target($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                              ELSE false END"""
                        [|
                            box installation
                            box transition
                            box primary.PrimaryId
                            box primary.SystemId
                            box primary.Timeline
                            box evidence
                            box preparation
                            box (Sequence.value checkpoint.Position.Sequence)
                            box (EntryHash.toBytes checkpoint.Position.EntryHash)
                            DatabaseSession.parameter (
                                checkpoint.ExpiredBefore |> Option.map _.UtcTicks
                            )
                            box credentialFloor
                        |]
                        token

                do! DatabaseSession.commit tx token
                return DatabaseSession.value<bool> 0 (List.exactlyOne rows)
            })

    let activate
        source
        installation
        transition
        (primary: WitnessPrimary)
        fork
        suppression
        (preparation: byte array)
        (keptThrough: int64)
        token
        =
        DatabaseSession.transaction source IsolationLevel.ReadCommitted token (fun connection tx ->
            task {
                do! WitnessCluster.requireIndependent primary.SystemId connection token
                let! _ = WitnessPrimary.configureDisclosure connection token

                let! rows =
                    DatabaseSession.rows
                        connection
                        """SELECT CASE WHEN current_setting('fsync')='on' THEN
                               claimgrind_witness.activate($1,$2,$3,$4,$5::pg_lsn,$6::pg_lsn,$7,$8,$9,$10)
                               ELSE false END"""
                        [|
                            box installation
                            box transition
                            box primary.SystemId
                            box primary.Timeline
                            box primary.Flushed
                            DatabaseSession.parameter fork
                            box suppression
                            box primary.PrimaryId
                            box preparation
                            box keptThrough
                        |]
                        token

                do! DatabaseSession.commit tx token
                return DatabaseSession.value<bool> 0 (List.exactlyOne rows)
            })
