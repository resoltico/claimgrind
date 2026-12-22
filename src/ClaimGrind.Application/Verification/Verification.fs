namespace ClaimGrind.Application.Verification

open ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open System
open System.Threading
open ClaimGrind.Application
open ClaimGrind.Application.Verification.VerificationChecks
open Npgsql

/// Fetched bytes held in pages the replay has not finished. A page is admitted when it fits
/// under the ceiling or when no other page is held, so a page larger than the ceiling still
/// passes, alone; the page waiting for admission is held as well.
type internal PageBudget(ceiling: int64) =
    let gate = obj ()
    let released = new SemaphoreSlim(0)
    let mutable held = 0L
    let mutable peak = 0L
    let mutable largest = 0L

    member _.Peak = lock gate (fun () -> peak)
    member _.Largest = lock gate (fun () -> largest)

    member _.Admit(bytes: int64, token: CancellationToken) =
        task {
            let mutable admitted = false

            while not admitted do
                admitted <-
                    lock gate (fun () ->
                        if held = 0L || held + bytes <= ceiling then
                            held <- held + bytes
                            peak <- max peak held
                            largest <- max largest bytes
                            true
                        else
                            false)

                if not admitted then
                    do! released.WaitAsync token
        }

    member _.Release(bytes: int64) =
        lock gate (fun () -> held <- held - bytes)
        released.Release() |> ignore

    interface IDisposable with
        member _.Dispose() = released.Dispose()

/// Deterministic precedence: ledger order with link/hash/commitment/format checks first, then
/// history and retained access rules; erasure, projections, head and checkpoint follow.
module internal Verification =
    /// Pages of verified entries that may wait ahead of the ledger-order replay. With the page
    /// being fetched and the page being replayed, at most `lookahead + 2` pages of 128 entries
    /// are held, whatever the ledger's length.
    let internal lookahead = 4

    /// Fetched bytes the waiting pages may hold. Write limits allow an entry of about 3.3 MiB (a
    /// 64 KiB root, 50 effects of 64 KiB and 2 compartments of 32 KiB): about 416 MiB for a page
    /// of 128 and 1.7 GB for the pages `lookahead` admits, and stored bytes are untrusted until
    /// checked, so a page count alone does not bound memory. The held total stays under this
    /// ceiling plus the one page waiting for admission: at worst 64 MiB and one page of 416 MiB.
    let internal pageBytes = 64L * 1024L * 1024L

    /// Decryption and signature checks for one page, on up to `degree` threads (-1 leaves the
    /// number to the thread pool). An unexpected failure is kept, to be rethrown when the
    /// ledger-order walk reaches its entry, never ahead of an earlier finding.
    let private boundedPages<'page> capacity =
        Channels.Channel.CreateBounded<System.Threading.Tasks.Task<'page>>(
            Channels.BoundedChannelOptions(
                capacity,
                SingleReader = true,
                SingleWriter = true,
                FullMode = Channels.BoundedChannelFullMode.Wait
            )
        )

    let private verifyPage
        degree
        (rows: obj array array)
        (roots: Map<Guid, unit -> 'record>)
        (bytes: int64)
        token
        =
        System.Threading.Tasks.Task.Run(fun () ->
            let identity = DatabaseSession.value<Guid> 2
            let captured = Array.zeroCreate rows.Length

            System.Threading.Tasks.Parallel.For(
                0,
                rows.Length,
                System.Threading.Tasks.ParallelOptions(
                    MaxDegreeOfParallelism = degree,
                    CancellationToken = token
                ),
                fun index ->
                    let row = rows[index]

                    captured[index] <-
                        try
                            Ok(
                                Map.tryFind (identity row) roots
                                |> Option.map (fun restore ->
                                    VerificationRows.capture
                                        (DatabaseSession.value<int64> 0 row |> Sequence.create)
                                        VerificationFinding.PayloadFormat
                                        restore)
                            )
                        with error ->
                            Error(Runtime.ExceptionServices.ExceptionDispatchInfo.Capture error)
            )
            |> ignore

            rows, captured, bytes)

    /// One repeatable-read snapshot, read as a pipeline: one task fetches bounded root pages on
    /// the connection and starts each page's checks; the replay walks the verified pages in
    /// ledger order while later pages are fetched and checked, so the first finding is the
    /// earliest failing sequence's, exactly as a serial scan reports it.
    let private scanWith
        degree
        pages
        (budget: PageBudget)
        connection
        (installation: Installation)
        cipher
        (expected: LedgerPosition option)
        (token: CancellationToken)
        =
        task {
            use stop = CancellationTokenSource.CreateLinkedTokenSource token

            let pages = boundedPages pages

            let fetching =
                task {
                    let mutable after = 0L
                    let mutable running = true

                    try
                        while running do
                            let! rows =
                                DatabaseSession.rows
                                    connection
                                    "SELECT sequence,previous_hash,operation_id FROM claimgrind.ledger WHERE sequence>$1 ORDER BY sequence LIMIT 128"
                                    [| box after |]
                                    stop.Token

                            if rows.IsEmpty then
                                running <- false
                            else
                                let! roots, bytes =
                                    OperationStorage.prepareMany
                                        connection
                                        cipher
                                        (List.map (DatabaseSession.value<Guid> 2) rows)
                                        stop.Token

                                let rows = Array.ofList rows
                                after <- DatabaseSession.value<int64> 0 rows[rows.Length - 1]

                                do! budget.Admit(bytes, stop.Token)

                                do!
                                    pages.Writer.WriteAsync(
                                        verifyPage degree rows roots bytes stop.Token,
                                        stop.Token
                                    )

                        pages.Writer.Complete()
                    with error ->
                        pages.Writer.Complete error
                }

            let mutable state = Ok(Replay.initial expected)

            try
                let mutable reading = true

                while reading && Result.isOk state do
                    let! available = pages.Reader.WaitToReadAsync token

                    if not available then
                        reading <- false
                    else
                        let! page = pages.Reader.ReadAsync token
                        let! rows, captured, bytes = page

                        for index in 0 .. Array.length rows - 1 do
                            let row = rows[index]

                            if Result.isOk state then
                                token.ThrowIfCancellationRequested()

                                let sequence =
                                    DatabaseSession.value<int64> 0 row
                                    |> DatabaseSession.admitted Sequence.create

                                let previous = DatabaseSession.value<byte array> 1 row

                                state <-
                                    state
                                    |> Result.bind (fun state ->
                                        result {
                                            do! Replay.link state sequence previous

                                            let! captured =
                                                match captured[index] with
                                                | Ok captured -> captured
                                                | Error thrown ->
                                                    thrown.Throw()
                                                    None
                                                |> known
                                                    (Some sequence)
                                                    VerificationFinding.MissingRoot

                                            let! root = captured

                                            do!
                                                require
                                                    (Some sequence)
                                                    VerificationFinding.Bootstrap
                                                    (sequence <> Sequence.first
                                                     || Baseline.matchesBootstrap installation root)

                                            return!
                                                Replay.append
                                                    installation.InstallationId
                                                    expected
                                                    state
                                                    root
                                        })

                        budget.Release bytes
            finally
                // The connection is free again only once the fetch has stopped; checks already
                // started end with the cancellation.
                stop.Cancel()

                (try
                    fetching.GetAwaiter().GetResult()
                 with _ ->
                     ())

                let mutable pending = Unchecked.defaultof<_>

                while pages.Reader.TryRead(&pending) do
                    (try
                        pending.Wait()
                     with _ ->
                         ())

            return state
        }


    let private head connection (state: Replay.Scan) token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT sequence,entry_hash FROM claimgrind.ledger_head"
                    [||]
                    token

            return
                VerificationRows.capture None VerificationFinding.Head (fun () ->
                    match rows with
                    | [ row ] ->
                        Some(
                            StoredEntries.position
                                (DatabaseSession.value 0 row)
                                (DatabaseSession.value 1 row)
                        )
                    | _ -> None)
                |> Result.bind (Replay.head state)
        }

    let private attachments connection cipher state token =
        task {
            let! references =
                AttachmentStorage.checkReferences
                    connection
                    (Replay.attachmentReferences state)
                    token

            let current = Replay.attachmentProjection state
            let mutable projection = Map.empty

            let verified blob (bytes: byte array) =
                for reference, name in Map.tryFind blob current |> Option.defaultValue [] do
                    let candidate =
                        (AttachmentPreviewProfile.forName name (ReadOnlySpan<byte> bytes)).IsSome

                    projection <- Map.add reference candidate projection

            let! blobs =
                AttachmentStorage.checkBlobs
                    connection
                    cipher
                    (Replay.attachmentBlobs state)
                    (Replay.attachmentDescriptors state)
                    verified
                    token

            return
                match references, blobs with
                | Ok(), Ok() -> Ok projection
                | Error finding, Ok()
                | Ok(), Error finding -> Error finding
                | Error link, Error blob ->
                    let order (finding: VerificationDivergence) =
                        finding.Sequence.IsNone,
                        finding.Sequence,
                        finding.Attachment |> Option.bind _.EffectIndex

                    Error(if order link <= order blob then link else blob)
        }

    let private erasureWithLinkCoverage connection state token =
        task {
            match Replay.erasure state with
            | Error error -> return Error error
            | Ok() ->
                let! covered = OperationStorage.linkCoverageIsComplete connection token

                if covered then
                    return Ok()
                else
                    return
                        Error
                            {
                                Sequence = None
                                Finding = VerificationFinding.ErasureIncomplete
                                Attachment = None
                            }
        }

    let private erasureAndAttachments connection cipher state token =
        task {
            match! erasureWithLinkCoverage connection state token with
            | Error error -> return Error error
            | Ok() -> return! attachments connection cipher state token
        }

    /// The thread pool sizes parallel checks itself; a core count would be an ambient input.
    let private unbounded = -1

    /// History with decryption and signature checks on up to `degree` threads and up to `pages`
    /// checked pages, within `budget`'s fetched bytes, waiting for the replay.
    let historyWithin degree pages budget connection installation cipher expected token =
        task {
            let! scanned =
                scanWith degree pages budget connection installation cipher expected token

            match scanned with
            | Error finding -> return Error finding
            | Ok state ->
                match! erasureWithLinkCoverage connection state token with
                | Error finding -> return Error finding
                | Ok() ->
                    let! checkedHead = head connection state token

                    return
                        checkedHead
                        |> Result.bind (fun () -> Replay.complete expected state)
                        |> Result.map (fun _ -> state)
        }

    let historyWith degree connection installation cipher expected token =
        task {
            use budget = new PageBudget(pageBytes)

            return!
                historyWithin degree lookahead budget connection installation cipher expected token
        }

    let history connection installation cipher expected token =
        historyWith unbounded connection installation cipher expected token

    /// Authoritative scan for maintenance; projection divergence must not prevent repair.
    let authoritative connection installation cipher expected token =
        task {
            let! verified = history connection installation cipher expected token

            match verified with
            | Error finding -> return Error finding
            | Ok state ->
                let! checkedAttachments = attachments connection cipher state token
                return checkedAttachments |> Result.map (fun projection -> state, projection)
        }

    let private payments connection families token =
        task {
            let expected = Replay.payments families

            try
                let! rows = PaymentStorage.projections connection token

                let actual =
                    rows |> List.map (fun payment -> payment.PaymentId, payment) |> Map.ofList

                return
                    require
                        None
                        VerificationFinding.CasePaymentsProjection
                        (rows.Length = actual.Count && expected = Ok actual)
            with :? RecordCorruptException ->
                return Error(divergence None VerificationFinding.CasePaymentsProjection)
        }

    let private paymentTotals
        connection
        (families: Result<Map<CaseId, FamilyProjectionDelta>, VerificationDivergence>)
        token
        =
        task {
            let expected =
                families
                |> Result.map (fun rows ->
                    rows
                    |> Map.toList
                    |> List.choose (fun (id, row) ->
                        CaseState.fields row.Snapshot.State
                        |> Option.map (fun fields -> fields.Finance.CurrencyTotals)
                        |> Option.filter (Map.isEmpty >> not)
                        |> Option.map (fun totals -> id, totals))
                    |> Map.ofList)

            try
                let! actual = PaymentStorage.totals connection None token

                return
                    require
                        None
                        VerificationFinding.CasePaymentTotalsProjection
                        (expected = Ok actual)
            with :? RecordCorruptException ->
                return Error(divergence None VerificationFinding.CasePaymentTotalsProjection)
        }

    let private attachmentProjection connection expected token =
        task {
            try
                let! matches = AttachmentStorage.checkProjection connection expected token

                return require None VerificationFinding.CaseAttachmentsProjection matches
            with :? RecordCorruptException ->
                return Error(divergence None VerificationFinding.CaseAttachmentsProjection)
        }

    let projections connection installationId families people attachments token =
        task {
            let! cases = VerificationRows.cases connection installationId families token

            match cases with
            | Error error -> return Error error
            | Ok workIndexes ->
                let! people = VerificationRows.people connection people token

                match people with
                | Error error -> return Error error
                | Ok() ->
                    let! work = VerificationRows.family connection families workIndexes token

                    match work with
                    | Error finding -> return Error finding
                    | Ok() ->
                        let! payments = payments connection families token

                        match payments with
                        | Error finding -> return Error finding
                        | Ok() ->
                            let! totals = paymentTotals connection families token

                            match totals with
                            | Error finding -> return Error finding
                            | Ok() -> return! attachmentProjection connection attachments token
        }

    let private finish
        connection
        installationId
        cipher
        (expected: LedgerPosition option)
        (state: Replay.Scan)
        token
        =
        task {
            let! evidence = erasureAndAttachments connection cipher state token

            match evidence with
            | Error error -> return VerificationResult.Diverged error
            | Ok attachments ->
                let! projections =
                    projections
                        connection
                        installationId
                        (Replay.familyRows state)
                        (Replay.peopleRows state)
                        attachments
                        token

                match projections with
                | Error error -> return VerificationResult.Diverged error
                | Ok() ->
                    let! checkedHead = head connection state token

                    return
                        match checkedHead with
                        | Error error -> VerificationResult.Diverged error
                        | Ok() ->
                            Replay.complete expected state
                            |> Result.map (fun position ->
                                VerificationResult.Verified(position, []))
                            |> Result.defaultWith VerificationResult.Diverged
        }

    /// The checks after admission, against a cipher the caller owns.
    /// The register must still hold the ledger position the recovery witness anchored: the entry
    /// at the anchored sequence, with the anchored hash. The chain makes that the whole prefix. A
    /// register rolled back behind the anchor, or whose history was rewritten, does not, and
    /// neither does one that pins another ledger key than it enrolled with.
    let internal ledgerAnchored
        connection
        (witnessed: DisclosureTrailVerification.Witnessed)
        (token: CancellationToken)
        =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    """SELECT l.entry_hash,i.ledger_public_key FROM claimgrind.ledger l
                       CROSS JOIN claimgrind.installation i WHERE l.sequence=$1"""
                    [| box witnessed.LedgerSequence |]
                    token

            let held =
                match rows with
                | [ row ] ->
                    DatabaseSession.value<byte array> 0 row = witnessed.LedgerHash
                    && DatabaseSession.value<byte array> 1 row = witnessed.LedgerPublicKey
                | _ -> false

            return
                if held && not witnessed.Behind then
                    Ok()
                else
                    Error
                        {
                            Sequence = Sequence.create witnessed.LedgerSequence
                            Finding = VerificationFinding.LedgerAnchor
                            Attachment = None
                        }
        }

    let private verified
        connection
        (installation: Installation)
        cipher
        (expected: InstallationCheckpoint option)
        witnessed
        observedAt
        token
        =
        task {
            let identity =
                expected
                |> Option.map (CheckpointEvidence.installation installation.InstallationId)
                |> Option.defaultValue (Ok())

            match identity with
            | Error finding -> return VerificationResult.Diverged finding
            | Ok() ->
                let position = expected |> Option.map _.Position

                use budget = new PageBudget(pageBytes)

                let! result =
                    scanWith
                        unbounded
                        lookahead
                        budget
                        connection
                        installation
                        cipher
                        position
                        token

                match result with
                | Error error -> return VerificationResult.Diverged error
                | Ok state ->
                    let! result =
                        finish connection installation.InstallationId cipher position state token

                    match result with
                    | VerificationResult.Diverged _ -> return result
                    | VerificationResult.Verified _ ->
                        let! frontier = CheckpointEvidence.frontier connection expected token

                        match frontier with
                        | Error divergence -> return VerificationResult.Diverged divergence
                        | Ok() ->
                            let! anchored =
                                match witnessed with
                                | Some witnessed -> ledgerAnchored connection witnessed token
                                | None -> System.Threading.Tasks.Task.FromResult(Ok())

                            match anchored with
                            | Error divergence -> return VerificationResult.Diverged divergence
                            | Ok() ->
                                let! trail =
                                    DisclosureTrailVerification.verify
                                        connection
                                        installation.InstallationId
                                        cipher.Ledger
                                        witnessed
                                        observedAt
                                        token

                                match trail, witnessed with
                                | Error divergence, _ ->
                                    return VerificationResult.Diverged divergence
                                | Ok(), None -> return result
                                | Ok(), Some witnessed ->
                                    let! gaps =
                                        DisclosureTrailVerification.acceptedGaps
                                            witnessed.Source
                                            installation.InstallationId
                                            token

                                    let! corrections =
                                        DisclosureTrailVerification.anchorCorrections
                                            witnessed.Source
                                            installation.InstallationId
                                            token

                                    let notices =
                                        (gaps |> List.map VerificationNotice.HistoryGapAccepted)
                                        @ (corrections
                                           |> List.map VerificationNotice.AnchorCorrected)

                                    return
                                        match result with
                                        | VerificationResult.Verified(position, _) ->
                                            VerificationResult.Verified(position, notices)
                                        | diverged -> diverged
        }

    let private witnessedBy (source: NpgsqlDataSource) (witness: NpgsqlDataSource option) token =
        match witness with
        | None -> System.Threading.Tasks.Task.FromResult(Ok None)
        | Some witness ->
            task {
                let! installation =
                    DatabaseSession.read source token (fun connection ->
                        Baseline.require connection token)

                let! witnessed =
                    DisclosureTrailVerification.witnessed
                        witness
                        installation.InstallationId
                        None
                        token

                // A configured witness that never enrolled this installation witnesses nothing.
                return
                    match witnessed with
                    | Some witnessed -> Ok(Some witnessed)
                    | None -> Error()
            }

    let private unanchored =
        VerificationResult.Diverged
            {
                Sequence = None
                Finding = VerificationFinding.DisclosureAnchor
                Attachment = None
            }

    /// Verifies the ledger, its projections and the disclosure trail. With the recovery witness,
    /// the trail must still hold the position the witness anchored. `observedAt` is the
    /// verifier's own clock. Any login that reads the register and owns nothing may verify.
    let verify
        (source: NpgsqlDataSource)
        masterKey
        (expected: InstallationCheckpoint option)
        (witness: NpgsqlDataSource option)
        (observedAt: DateTimeOffset)
        (token: CancellationToken)
        =
        task {
            let! witnessed = witnessedBy source witness token

            match witnessed with
            | Error() -> return unanchored
            | Ok witnessed ->
                return!
                    DatabaseSession.read source token (fun connection ->
                        task {
                            do! AdministrationAdmission.verifier connection token
                            let! installation = Baseline.require connection token

                            use! cipher =
                                Baseline.loadCipher
                                    connection
                                    installation.InstallationId
                                    masterKey
                                    token

                            return!
                                verified
                                    connection
                                    installation
                                    cipher
                                    expected
                                    witnessed
                                    observedAt
                                    token
                        })
        }

    /// A PostgreSQL log sequence number in its text form, as an ordered value.
    let private lsn (text: string) =
        match text.Split '/' with
        | [| high; low |] ->
            (UInt64.Parse(high, Globalization.NumberStyles.HexNumber) <<< 32)
            + UInt64.Parse(low, Globalization.NumberStyles.HexNumber)
        | _ -> raise (RecordCorruptException "Invalid log sequence number.")

    /// What an owner's verify adds with the recovery witness: the witness must hold this database
    /// as its active primary, and the flushed position it recorded must not lie beyond the
    /// primary's. The primary is read after the witness answered: a position the witness recorded
    /// was flushed before it answered, and a primary's flushed position never moves back, so a
    /// writer acknowledging meanwhile cannot make an honest witness look ahead.
    /// `named` is the restore transition the operator named. Only that one, open at the witness,
    /// stands in for the comparison; any other open transition leaves the register unanchored.
    let witnessAgreement
        (source: NpgsqlDataSource)
        (witness: NpgsqlDataSource)
        (named: Guid option)
        token
        =
        task {
            let! installation =
                DatabaseSession.read source token (fun connection ->
                    Baseline.require connection token)

            let! held =
                task {
                    use! connection = witness.OpenConnectionAsync(token)

                    let! rows =
                        DatabaseSession.rows
                            connection
                            """SELECT generation,primary_id,system_id,timeline,disclosure_lsn::text,transition
                               FROM claimgrind_witness.installation_state($1)"""
                            [| box installation.InstallationId |]
                            token

                    return List.tryExactlyOne rows
                }

            let! primary =
                DatabaseSession.read source token (fun connection ->
                    task {
                        try
                            let! primary = WitnessPrimary.read connection token
                            return Some primary
                        with :? RecordCorruptException ->
                            // A standby reports no durable position, so the witness anchors none.
                            return None
                    })

            return
                match held, primary with
                // While the operator's own restore is fenced the witness anchors no primary: the
                // writer refuses to serve, and admission checks the restored register against
                // the fence. A transition the operator did not name compares nothing.
                | Some row, _ when (DatabaseSession.optional<Guid> 5 row).IsSome ->
                    if DatabaseSession.optional<Guid> 5 row = named then
                        WitnessAgreement.RestoreFenced
                    else
                        WitnessAgreement.Unanchored
                | Some row, Some primary when
                    DatabaseSession.value<Guid> 0 row = primary.Generation
                    && DatabaseSession.value<Guid> 1 row = primary.PrimaryId
                    && DatabaseSession.value<int64> 2 row = primary.SystemId
                    && DatabaseSession.value<string> 3 row = primary.Timeline
                    ->
                    match DatabaseSession.optional<string> 4 row with
                    | Some recorded when lsn recorded > lsn primary.Flushed ->
                        WitnessAgreement.WitnessDiverged
                    | _ -> WitnessAgreement.Agrees
                | _ -> WitnessAgreement.Unanchored
        }

    /// Continuous verification inside the writer, with the runtime's own cipher. The stored
    /// installation must be the one the runtime admitted.
    let verifyAdmitted
        (source: NpgsqlDataSource)
        (installation: Installation)
        cipher
        (witness: NpgsqlDataSource option)
        (observedAt: DateTimeOffset)
        (token: CancellationToken)
        =
        task {
            let! witnessed = witnessedBy source witness token

            match witnessed with
            | Error() -> return unanchored
            | Ok witnessed ->
                return!
                    DatabaseSession.read source token (fun connection ->
                        task {
                            do! AdministrationAdmission.verifier connection token
                            let! stored = Baseline.require connection token

                            if stored.InstallationId <> installation.InstallationId then
                                raise (OperatorFaultException OperatorFault.SchemaMismatch)

                            return!
                                verified
                                    connection
                                    installation
                                    cipher
                                    None
                                    witnessed
                                    observedAt
                                    token
                        })
        }
