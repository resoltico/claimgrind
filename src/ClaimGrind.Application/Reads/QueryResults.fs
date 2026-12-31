namespace ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open System
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

/// Every read authorizes and decodes its continuation inside one store snapshot.
module internal QueryResults =
    let fault =
        function
        | StoreFailure.Internal -> CoreFault.InternalError
        | StoreFailure.Unavailable -> CoreFault.StoreUnavailable
        | StoreFailure.SchemaMismatch -> CoreFault.SchemaMismatch
        // Writes without a reply kind for it ask the client to send again, which confirms it.
        | StoreFailure.CommittedUnanchored -> CoreFault.StoreUnavailable
        | StoreFailure.Integrity
        | StoreFailure.Cancelled
        | StoreFailure.CommitOutcomeUnknown -> CoreFault.StoreIntegrityError

    let failure =
        function
        | StoreFailure.Cancelled -> Outcome.Failed CoreFault.StoreUnavailable
        | value -> Outcome.Failed(fault value)

    let unavailable<'Value> : Outcome<'Value> =
        Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable)

    let validLimit limit =
        limit >= 1 && limit <= Paging.MaximumPageSize

    let invalidLimitRefusal =
        Refusal.invalidInput (InputTarget.Limit, Violation.PageLimitRange Paging.MaximumPageSize)

    let invalidLimit () = Outcome.Rejected invalidLimitRefusal

    let unavailableFor actor =
        match AccessView.inactiveRefusal actor with
        | Some refusal -> Outcome.Rejected refusal
        | None -> unavailable

    let unauthorizedFor actor capability =
        AccessView.inactiveRefusal actor
        |> Option.defaultValue (Refusal.Access(AccessRefusal.NotAuthorized capability))

    /// The capability that a read of the register needs.
    let private registerCapability task =
        match QueryTaskId.entry task with
        | ReadEntry.Register capability -> capability
        | ReadEntry.SelectedCase
        | ReadEntry.Requester -> invalidOp "Only a read of the register has one capability."

    let refusedEntry actor task =
        unauthorizedFor actor (registerCapability task)

    let mayEnter principal actor task =
        Access.can principal actor (registerCapability task) Scope.Installation

    let currentActor principal actor =
        match AccessView.inactiveRefusal actor with
        | Some refusal -> Error refusal
        | None when Access.validActor principal actor -> Ok actor
        | None -> Error(Refusal.Access AccessRefusal.ResourceUnavailable)

    let readResult result = result |> Result.defaultWith failure

    let succeeded result = Outcome.ofResult result

    let collect results =
        List.foldBack
            (fun item rest ->
                Result.bind (fun value -> Result.map (fun rest -> value :: rest) rest) item)
            results
            (Ok [])

    let cursor decode =
        function
        | None -> Ok None
        | Some value -> decode value |> Result.map Some


/// A continuation authenticates the requester, selection, date and authorized traversal witness.
module internal ScopedTraversal =
    type Continued<'Page> =
        {
            Page: 'Page
            Next: string option
            ListChanged: bool
        }

    /// Stands in a cursor for the first page's witness once a page reported the change.
    [<Literal>]
    let private Changed = "changed"

    /// The mode is sealed with the cursor, so neither mode accepts a cursor of the other.
    let private cursorPurpose purpose =
        function
        | ListTraversal.EndOnChange -> purpose
        | ListTraversal.KeepPosition -> purpose + "-position"

    type Basis =
        {
            Generation: string
            ValidUntil: DateTimeOffset
        }

    let private ledgerBasis (tx: ReadTx) () =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    "SELECT h.sequence,m.publication_generation FROM claimgrind.ledger_head h CROSS JOIN claimgrind.register_maintenance m"
                    [||]
                    tx.CancellationToken

            let row = List.exactlyOne rows

            return
                {
                    Generation =
                        FormattableString.Invariant(
                            $"{DatabaseSession.value<int64> 0 row}.{DatabaseSession.value<int64> 1 row}"
                        )
                    ValidUntil = DateTimeOffset.MaxValue
                }
        }

    // A continuation from a different build is re-observed before its witness can be reused.
    let private caseWitnessBuild =
        [
            typeof<ReadTx>.Module.ModuleVersionId.ToString("N")
            typeof<CaseView>.Module.ModuleVersionId.ToString("N")
        ]
        |> String.concat "."

    // Selection inputs change through ledger acceptance or fenced projection publication.
    // Bind export witness reuse to the prefix hash as well as the publication generation.
    let private exportCaseBasis (tx: ReadTx) () =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    "SELECT h.sequence,h.entry_hash,m.publication_generation FROM claimgrind.ledger_head h CROSS JOIN claimgrind.register_maintenance m"
                    [||]
                    tx.CancellationToken

            let row = List.exactlyOne rows
            let hash = DatabaseSession.value<byte array> 1 row |> Convert.ToHexStringLower

            return
                {
                    Generation =
                        FormattableString.Invariant(
                            $"case-export.{caseWitnessBuild}.{DatabaseSession.value<int64> 0 row}.{hash}.{DatabaseSession.value<int64> 2 row}"
                        )
                    ValidUntil = DateTimeOffset.MaxValue
                }
        }

    let private ticks (value: string) =
        match
            Int64.TryParse(
                value,
                Globalization.NumberStyles.None,
                Globalization.CultureInfo.InvariantCulture
            )
        with
        | true, value when value >= 0L && value <= DateTimeOffset.MaxValue.UtcTicks -> Some value
        | _ -> None

    /// Every continuation ends with the business date it was issued on, whichever list it belongs to.
    let pageWithBasis
        (tx: ReadTx)
        purpose
        maximumCharacters
        requester
        (businessDate: System.DateOnly)
        decode
        encode
        (readBasis: unit -> System.Threading.Tasks.Task<Basis>)
        (readWitness: unit -> System.Threading.Tasks.Task<string>)
        readPage
        proveFirst
        traversal
        caseSelection
        next
        after
        =
        task {
            let date =
                businessDate.ToString(
                    "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture
                )

            let requester = ActorId.value requester
            let purpose = cursorPurpose purpose traversal

            let readWitness =
                if tx.ExportSnapshot && not tx.PagedExport then
                    fun () -> System.Threading.Tasks.Task.FromResult "export-snapshot"
                else
                    readWitness

            let admit (token: string) =
                if token.Length > maximumCharacters then
                    Error Refusal.InvalidCursor
                else
                    match
                        tx.Cipher.OpenCursor(purpose, requester, token)
                        |> Option.map (fun bytes -> Text.Encoding.ASCII.GetString(bytes).Split(':'))
                    with
                    | Some [| recordedDate; generation; observed; validUntil; witness; encoded |] when
                        recordedDate = date
                        ->
                        match ticks observed, ticks validUntil with
                        | Some start, Some expires when start <= expires ->
                            decode encoded
                            |> Result.map (fun position ->
                                (generation, start, expires, witness), position)
                        | _ -> Error Refusal.InvalidCursor
                    | Some [| _; _; _; _; _; _ |] -> Error Refusal.TraversalChanged
                    | _ -> Error Refusal.InvalidCursor

            match QueryResults.cursor admit after with
            | Error refusal -> return Error refusal
            | Ok continuation ->
                let! basis =
                    if tx.PagedExport && Option.isSome caseSelection then
                        exportCaseBasis tx ()
                    elif tx.ExportSnapshot then
                        System.Threading.Tasks.Task.FromResult
                            {
                                Generation = tx.Cipher.Generation.ToString("N")
                                ValidUntil = DateTimeOffset.MaxValue
                            }
                    else
                        readBasis ()

                let cachedWitness =
                    continuation
                    |> Option.bind (fun ((generation, observed, validUntil, witness), _) ->
                        let now = tx.ObservedAt.UtcTicks

                        if
                            generation = basis.Generation && observed <= now && now < validUntil
                        then
                            Some witness
                        else
                            None)

                let releaseWitness =
                    match caseSelection, continuation, tx.PreparedCaseWitness with
                    | Some selected, Some((_, _, _, digest), _), Some prepared ->
                        let observedSelection =
                            { prepared.Selection with
                                DateBasis =
                                    { prepared.Selection.DateBasis with
                                        ObservedAt = tx.ObservedAt
                                    }
                            }

                        if
                            prepared.Generation = basis.Generation
                            && prepared.Digest = digest
                            && prepared.Selection.DateBasis.ObservedAt <= tx.ObservedAt
                            && observedSelection = selected
                        then
                            Some prepared.Digest
                        else
                            None
                    | _ -> None

                let! witness =
                    task {
                        match continuation with
                        | _ when tx.PagedExport ->
                            let! current =
                                match cachedWitness |> Option.orElse releaseWitness with
                                | Some witness when Option.isSome caseSelection ->
                                    System.Threading.Tasks.Task.FromResult witness
                                | _ -> readWitness ()

                            tx.ObserveExportTraversal current
                            return Some current
                        | Some((_, _, _, Changed), _) -> return None
                        | None when not proveFirst -> return None
                        | _ ->
                            match cachedWitness with
                            | Some witness -> return Some witness
                            | None ->
                                let! current = readWitness ()
                                return Some current
                    }

                let listChanged =
                    continuation
                    |> Option.exists (fun ((_, _, _, digest), _) -> Some digest <> witness)

                if listChanged && traversal = ListTraversal.EndOnChange then
                    return Error Refusal.TraversalChanged
                else
                    match caseSelection, continuation, witness with
                    | Some selected, Some _, Some digest when
                        tx.PagedExport && cachedWitness.IsNone && releaseWitness.IsNone
                        ->
                        tx.ObservedCaseWitness <-
                            Some
                                {
                                    Generation = basis.Generation
                                    Selection = selected
                                    Digest = digest
                                }
                    | _ -> ()

                    let! page = readPage witness (Option.map snd continuation)

                    match next page with
                    | None ->
                        return
                            Ok
                                {
                                    Page = page
                                    Next = None
                                    ListChanged = listChanged
                                }
                    | Some position ->
                        let! current =
                            match witness with
                            | _ when listChanged -> System.Threading.Tasks.Task.FromResult Changed
                            | Some value -> System.Threading.Tasks.Task.FromResult value
                            | None -> readWitness ()

                        let invariant (value: int64) =
                            value.ToString(Globalization.CultureInfo.InvariantCulture)

                        let plain =
                            [
                                date
                                basis.Generation
                                invariant tx.ObservedAt.UtcTicks
                                invariant basis.ValidUntil.UtcTicks
                                current
                                encode position
                            ]
                            |> String.concat ":"
                            |> Text.Encoding.ASCII.GetBytes

                        let token = tx.Cipher.SealCursor(purpose, requester, plain)

                        if token.Length > maximumCharacters then
                            return
                                raise (
                                    RecordCorruptException
                                        "A generated continuation exceeds its transport limit."
                                )
                        else
                            return
                                Ok
                                    {
                                        Page = page
                                        Next = Some token
                                        ListChanged = listChanged
                                    }
        }

    let pageByGeneration
        traversal
        caseSelection
        tx
        purpose
        requester
        date
        decode
        encode
        readWitness
        readPage
        next
        after
        =
        pageWithBasis
            tx
            purpose
            Paging.MaximumCaseCursorCharacters
            requester
            date
            decode
            encode
            (ledgerBasis tx)
            readWitness
            (fun _ -> readPage)
            false
            traversal
            caseSelection
            next
            after

    let report (tx: ReadTx) purpose requester date decode encode readWitness readPage next after =
        task {
            // Bounded report pages share one snapshot. Only the release comparison needs its full witness.
            if tx.ExportSnapshot && not tx.PagedExport && Option.isNone after then
                let! current = readWitness ()
                tx.ObserveExportTraversal current

            return!
                pageWithBasis
                    tx
                    purpose
                    Paging.MaximumCaseCursorCharacters
                    requester
                    date
                    decode
                    encode
                    (ledgerBasis tx)
                    readWitness
                    readPage
                    true
                    ListTraversal.EndOnChange
                    None
                    next
                    after
        }
