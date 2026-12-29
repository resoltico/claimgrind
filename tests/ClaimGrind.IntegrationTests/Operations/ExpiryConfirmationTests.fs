module ClaimGrind.IntegrationTests.ExpiryConfirmationTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None
let private sync (pending: Task<'a>) = pending.GetAwaiter().GetResult()

let private owner fixture =
    let service = core fixture fixture.Owner

    match
        Service.provisionOwner
            (operatorCore fixture fixture.Owner)
            (id fixture 1)
            DomainInputs.ownerProfile
            ClaimGrind.Domain.Tasks.Registry.initialOwnerRoles
            token
        |> sync
    with
    | Ok(Verdict.Proceed _) -> service
    | other -> failtestf "Owner bootstrap: %A" other

let private frontier (database: PostgresFixture.Database) =
    DatabaseSession.read database.RuntimeSource token (fun connection ->
        ExpiryFrontierStorage.read connection token)
    |> sync

/// The database's instant: the expiry rule reads only that clock, and the host's may differ.
let private databaseNow (store: IStore) =
    store.Read
        {
            Work = (fun tx -> Task.FromResult tx.ObservedAt)
            Requester = ignore
            CancellationToken = CancellationToken.None
        }
    |> fun pending -> pending.GetAwaiter().GetResult()
    |> Result.defaultWith (fun error -> failtestf "%A" error)

let private oldIdentity store =
    Guid.CreateVersion7((databaseNow store).AddMinutes -11)

let private lookup service identity cancellation =
    let reply =
        Service.operationGet service { OperationId = identity } cancellation |> sync

    Expect.equal reply.OperationId identity "Lookup keeps exact operation correlation"
    reply.Outcome

let private openCase identity _reference =
    (ClaimGrind.TestSupport.Submissions.createRaw
        "case.open"
        (identity)
        (ClaimGrind.Application.Contracts.OperationBinding.CaseNew(0L))
        (ClaimGrind.TestSupport.Submissions.fields (
            RegistrationInput.values (DomainInputs.registration)
        )))

let private confirmed () =
    let database = PostgresFixture.create () |> sync

    try
        let fixture = database.Fixture
        let service = owner fixture
        let original = openCase (Guid.CreateVersion7()) "EXPIRY-AVAILABLE"

        let acceptedReceipt =
            ApprovedService.executeSubmission service original token |> sync |> accepted

        let erasedInput = openCase (Guid.CreateVersion7()) "EXPIRY-ERASED"

        let erased =
            ApprovedService.executeSubmission service erasedInput token |> sync |> accepted

        let cleared =
            ApprovedService.executeSubmission
                service
                ((ClaimGrind.TestSupport.Submissions.createRaw
                    "case.erase"
                    (Guid.CreateVersion7())
                    (ClaimGrind.Application.Contracts.OperationBinding.Case(
                        CaseSelector.Id((caseReceipt erased).CaseId),
                        (1L),
                        (Some(
                            reviewedErasureToken
                                fixture.Store
                                fixture.Owner
                                (CaseSelector.Id((caseReceipt erased).CaseId))
                        ))
                    ))
                    (Map.empty)))
                token
            |> sync
            |> accepted

        let old = oldIdentity fixture.Store

        Expect.equal
            (lookup service old token)
            (Outcome.Succeeded OperationLookupResult.NotAccepted)
            "Final absence is confirmed through the real execution lock"

        let committed = frontier database |> Option.get

        Expect.isTrue
            (OperationId.issuedAt (CaseFixtures.operationId old) < committed)
            "Independent connection observes committed expiry before reply consumption"

        let mutable writes = 0

        let readOnlyStore =
            { new IStore with
                member _.RecordDisclosure(event, token) =
                    fixture.Store.RecordDisclosure(event, token)

                member _.KeyAttachment attachment = fixture.Store.KeyAttachment attachment
                member _.Context query = fixture.Store.Context query
                member _.Read query = fixture.Store.Read query

                member _.Write query =
                    Interlocked.Increment(&writes) |> ignore
                    fixture.Store.Write query
            }

        let readOnly = { service with Store = readOnlyStore }

        Expect.equal
            (lookup readOnly old token)
            (Outcome.Succeeded OperationLookupResult.NotAccepted)
            "Committed frontier alone establishes final absence"

        Expect.equal writes 0 "Read-only lookup never republishes a cutoff"

        // Issued before the frontier below, yet still inside the ordinary admission window.
        // UUIDv7 keeps milliseconds, so these are issued no later than the instant read here.
        let issuedAt = databaseNow fixture.Store
        let current = Guid.CreateVersion7 issuedAt
        let issued = Array.init 4 (fun _ -> Guid.CreateVersion7 issuedAt)
        Thread.Sleep 5

        let future =
            fixture.Store.Write
                {
                    WriteOperation.RequiresEncryption = false
                    Work =
                        fun tx ->
                            task {
                                let! raised = tx.AdvanceExpiryFrontier tx.ObservedAt
                                return Verdict.Proceed raised
                            }
                    Requester = ignore
                    CancellationToken = token
                }
            |> sync
            |> Result.defaultWith (fun error -> failtestf "%A" error)

        let future =
            match future with
            | Verdict.Proceed value -> value
            | other -> failtestf "%A" other

        Expect.isGreaterThan future issuedAt "The frontier lies past the instant the IDs carry"

        let observed =
            fixture.Store.Read
                {
                    Work = (fun tx -> Task.FromResult tx.ObservedAt)
                    Requester = ignore
                    CancellationToken = token
                }
            |> sync
            |> Result.defaultWith (fun error -> failtestf "%A" error)

        Expect.isTrue
            (OperationLifetime.admits observed (CaseFixtures.operationId current))
            "Negative control: ordinary wall-window admission would allow this ID"

        let target = CaseSelector.Id((caseReceipt acceptedReceipt).CaseId)

        let inputs =
            [
                openCase current "EXPIRY-REFUSED"
                (ClaimGrind.TestSupport.Submissions.createRaw)
                    "work.update"
                    issued[0]
                    (ClaimGrind.Application.Contracts.OperationBinding.Work((target), (0L)))
                    (ClaimGrind.TestSupport.Submissions.work (
                        {
                            Responsible = WorkValue.Keep
                            Summary = WorkValue.Set "Not saved"
                        }
                    ))
                (ClaimGrind.TestSupport.Submissions.createRaw)
                    "note.add"
                    issued[1]
                    (ClaimGrind.Application.Contracts.OperationBinding.Note((target), None))
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.NoteText,
                            ClaimGrind.Application.Contracts.SubmissionValue.Text("Not saved")
                        ])
                (ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.create"
                    issued[2]
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder((target), None))
                    (ClaimGrind.TestSupport.Submissions.reminderPlan ("Not saved") ("2027-01-01"))
                (personSubmission
                    fixture.Store
                    issued[3]
                    fixture.Owner
                    None
                    "people.setProfile"
                    (Submissions.profile DomainInputs.actorProfile)
                 |> sync)

            ]

        for input in inputs do
            match (ApprovedService.executeSubmission service input token |> sync).Outcome with
            | ExecuteResult.Rejected(Refusal.OperationClockUnavailable(cutoff, _)) ->
                Expect.equal cutoff future "Each actual command consults committed frontier"
            | other -> failtestf "Current-window unseen operation must refuse: %A" other

            match (Service.previewSubmission service input token |> sync).Outcome with
            | Outcome.Rejected(Refusal.OperationClockUnavailable(cutoff, _)) ->
                Expect.equal cutoff future "Preview consults same frontier"
            | other -> failtestf "Preview must refuse expired unseen operation: %A" other

        let replay =
            ApprovedService.executeSubmission service original token
            |> sync
            |> replayReceipt

        Expect.equal
            replay.Position
            acceptedReceipt.Position
            "Exact accepted replay precedes frontier"

        for receipt in [ acceptedReceipt; erased ] do
            match lookup service (OperationId.value receipt.OperationId) token with
            | Outcome.Succeeded(OperationLookupResult.Accepted(actual, true)) ->
                Expect.equal
                    actual.Position
                    receipt.Position
                    "Acceptance survives expiry and private erasure"
            | other -> failtestf "Known acceptance must not become absence: %A" other

        let unknown =
            PrincipalKey.human "https://issuer.example/" "expiry-unknown"
            |> Result.defaultWith (string >> failtest)

        let denied = core fixture unknown

        match
            (ApprovedService.executeSubmission
                denied
                (openCase (Guid.CreateVersion7()) "EXPIRY-HIDDEN")
                token
             |> sync)
                .Outcome
        with
        | ExecuteResult.Rejected(Refusal.Access(AccessRefusal.RequesterNotActive RequesterKind.NotRegistered)) ->
            ()
        | other -> failtestf "Clock diagnostic must not precede account privacy: %A" other

        Expect.equal (frontier database) (Some future) "Refusals and replays never lower frontier"

        Expect.equal
            (Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token
             |> sync)
            (VerificationResult.Verified(cleared.Position, []))
            "Frontier updates and refusals append no business root"
    finally
        database.Fixture.Dispose()

let private cancellation () =
    let database = PostgresFixture.create () |> sync

    try
        let fixture = database.Fixture
        let service = owner fixture
        use cancelled = new CancellationTokenSource()
        let mutable sawAdvance = false

        let interruptedStore =
            { new IStore with
                member _.RecordDisclosure(event, token) =
                    fixture.Store.RecordDisclosure(event, token)

                member _.KeyAttachment attachment = fixture.Store.KeyAttachment attachment
                member _.Context query = fixture.Store.Context query
                member _.Read query = fixture.Store.Read query

                member _.Write query =
                    fixture.Store.Write
                        { query with
                            Work =
                                fun tx ->
                                    task {
                                        let! result = query.Work tx
                                        let! local = RegisterReads.expiredBefore tx ()
                                        sawAdvance <- local.IsSome
                                        cancelled.Cancel()
                                        return result
                                    }
                        }
            }

        let interrupted =
            { service with
                Store = interruptedStore
            }

        match lookup interrupted (oldIdentity fixture.Store) cancelled.Token with
        | Outcome.Failed CoreFault.StoreUnavailable -> ()
        | other -> failtestf "Cancelled confirmation cannot report final absence: %A" other

        Expect.isTrue sawAdvance "Cancellation reaches the post-advance precommit boundary"
        Expect.isNone (frontier database) "Cancelled confirmation rolls back cutoff"
    finally
        database.Fixture.Dispose()

let private acknowledgementLoss () =
    let database = PostgresFixture.create () |> sync

    try
        let fixture = database.Fixture
        let service = owner fixture
        let mutable committed = false

        let interruptedStore =
            { new IStore with
                member _.RecordDisclosure(event, token) =
                    fixture.Store.RecordDisclosure(event, token)

                member _.KeyAttachment attachment = fixture.Store.KeyAttachment attachment
                member _.Context query = fixture.Store.Context query
                member _.Read query = fixture.Store.Read query

                member _.Write query =
                    task {
                        let! result = fixture.Store.Write query

                        match result with
                        | Ok(Verdict.Proceed _) ->
                            committed <- true
                            return Error StoreFailure.CommitOutcomeUnknown
                        | _ -> return result
                    }
            }

        let interrupted =
            { service with
                Store = interruptedStore
            }

        let identity = oldIdentity fixture.Store

        match lookup interrupted identity token with
        | Outcome.Failed CoreFault.StoreUnavailable -> ()
        | other -> failtestf "Lost acknowledgement cannot report final absence: %A" other

        Expect.isTrue committed "Actual transaction committed before simulated acknowledgement loss"
        Expect.isSome (frontier database) "Committed frontier survives lost acknowledgement"

        Expect.equal
            (lookup service identity token)
            (Outcome.Succeeded OperationLookupResult.NotAccepted)
            "Later lookup establishes durable final absence"
    finally
        database.Fixture.Dispose()

[<Tests>]
let tests =
    testList
        "expiry confirmation"
        [
            testCase
                "durable absence, all-subject admission and accepted/erased acceptance"
                confirmed
            testCase "precommit cancellation publishes no absence" cancellation
            testCase "commit acknowledgement loss requires a later lookup" acknowledgementLoss
        ]
