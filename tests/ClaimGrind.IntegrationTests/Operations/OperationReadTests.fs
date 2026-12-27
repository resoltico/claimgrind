module ClaimGrind.IntegrationTests.OperationReadTests

open System
open System.Threading
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Application
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None
let private sync (pending: System.Threading.Tasks.Task<'a>) = pending.GetAwaiter().GetResult()

let private runtime () =
    let database = PostgresFixture.create () |> sync

    try
        let fixture = database.Fixture
        let service = core fixture fixture.Owner

        let bootstrap =
            Service.provisionOwner
                (operatorCore fixture fixture.Owner)
                (id fixture 1)
                DomainInputs.ownerProfile
                ClaimGrind.Domain.Tasks.Registry.initialOwnerRoles
                token
            |> sync

        match bootstrap with
        | Ok(Verdict.Proceed _) -> ()
        | other -> failtestf "Bootstrap required: %A" other

        let opened =
            ApprovedService.executeSubmission
                service
                (((request
                    (fixture)
                    (2)
                    ("ROOT-READ")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))))
                token
            |> sync
            |> accepted

        Expect.equal
            opened.Position.Sequence
            (Sequence.create 2L |> Option.get)
            "Bootstrap person part consumes one operation position"

        let caseId = (caseReceipt opened).CaseId

        let read work =
            fixture.Store.Read
                {
                    Work = work
                    Requester = ignore
                    CancellationToken = token
                }
            |> sync
            |> Result.defaultWith (fun error -> failtestf "Read failed: %A" error)

        let first =
            read (fun tx ->
                PeopleReads.peopleHistoryPage
                    tx
                    {
                        TargetActorId = None
                        BeforePosition = None
                        Limit = 2
                    })

        Expect.equal
            (first.Items |> List.map _.Index)
            [ 0 ]
            "Bootstrap has one person part containing every initial role"

        Expect.isNone first.Next "The complete bootstrap fits in one part"

        match first.Items.Head.Change.Value with
        | PartValue.Person person ->
            Expect.equal
                person.Grants.Length
                5
                "All explicit initial assignments are retained in that part"
        | _ -> failtest "Bootstrap person part required"

        let timeline =
            read (fun tx ->
                LedgerReads.timelinePage
                    tx
                    {
                        CaseId = caseId
                        Filter = None
                        Range = None
                        BeforePosition = None
                        Limit = 2
                    })

        Expect.equal timeline.Items.Length 1 "One opening effect"

        Expect.equal
            timeline.Items.Head.OperationId
            opened.OperationId
            "Timeline binds actual retained root"

        let retained =
            read (fun tx -> LedgerReads.findOperation tx opened.OperationId) |> Option.get

        Expect.equal
            retained.Root.Hash
            opened.Position.EntryHash
            "Receipt and stored root share proof"

        let target = CaseSelector.Id caseId

        let execute input =
            ApprovedService.executeSubmission service input token |> sync |> accepted

        execute (
            (ClaimGrind.TestSupport.Submissions.createRaw)
                "work.update"
                (id fixture 3)
                (ClaimGrind.Application.Contracts.OperationBinding.Work((target), (0L)))
                (ClaimGrind.TestSupport.Submissions.work (
                    {
                        Responsible = WorkValue.Keep
                        Summary = WorkValue.Set "Root summary"
                    }
                ))
        )
        |> ignore

        execute (
            (ClaimGrind.TestSupport.Submissions.createRaw)
                "note.add"
                (id fixture 4)
                (ClaimGrind.Application.Contracts.OperationBinding.Note((target), None))
                (Map.ofList
                    [
                        TaskInputId.Target InputTarget.NoteText,
                        ClaimGrind.Application.Contracts.SubmissionValue.Text("Root note")
                    ])
        )
        |> ignore

        let notes =
            read (fun tx ->
                NoteReads.notePage
                    tx
                    {
                        CaseId = caseId
                        Before = None
                        Limit = 2
                    })

        Expect.equal notes.Items.Length 1 "Note projection joins exact source effect"

        Expect.equal
            notes.Items.Head.CreatedPosition
            (EffectPosition.create (Sequence.create 4L |> Option.get) 0 |> Option.get)
            "Note provenance includes effect index"

        let due =
            opened.Basis.BusinessDate
                .AddDays(1)
                .ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture)

        execute (
            (ClaimGrind.TestSupport.Submissions.createRaw)
                "reminder.create"
                (id fixture 5)
                (ClaimGrind.Application.Contracts.OperationBinding.Reminder((target), None))
                (ClaimGrind.TestSupport.Submissions.reminderPlan ("First reminder") (due))
        )
        |> ignore

        let compound =
            execute (
                (ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.completeAndPlanNext"
                    (id fixture 6)
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                        (target),
                        Some((id fixture 5), (1L))
                    ))
                    (ClaimGrind.TestSupport.Submissions.reminderPlan ("Next reminder") (due))
            )

        let compoundPage =
            read (fun tx ->
                LedgerReads.timelinePage
                    tx
                    {
                        CaseId = caseId
                        Filter = None
                        Range = None
                        BeforePosition = None
                        Limit = 1
                    })

        Expect.equal compoundPage.Items.Head.Index 1 "Compound secondary effect orders last"

        let primaryPage =
            read (fun tx ->
                LedgerReads.timelinePage
                    tx
                    {
                        CaseId = caseId
                        Filter = None
                        Range = None
                        BeforePosition = compoundPage.Next
                        Limit = 1
                    })

        Expect.equal primaryPage.Items.Head.Index 0 "Timeline cursor preserves compound primary"

        Expect.equal
            primaryPage.Items.Head.OperationId
            compound.OperationId
            "Both effects bind one root"

        let predecessors = read (fun tx -> LedgerReads.previousEntries tx primaryPage.Items)

        Expect.equal
            predecessors.Count
            1
            "Primary reminder predecessor is found through root effects"

        let finalReceipt =
            execute (
                (ClaimGrind.TestSupport.Submissions.createRaw)
                    "note.remove"
                    (id fixture 7)
                    (ClaimGrind.Application.Contracts.OperationBinding.Note(
                        (target),
                        Some((id fixture 4))
                    ))
                    (Map.empty)
            )

        use administration =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        let status = administration.Status token |> sync
        Expect.isSome status.InitialOwner "Status reads owner from root effects"
        Expect.equal status.Position finalReceipt.Position "Status reports operation head"

        match administration.Verify(None, None, System.DateTimeOffset.UtcNow, token) |> sync with
        | VerificationResult.Verified _ -> ()
        | other -> failtestf "Actual root replay verification: %A" other

        // A valid source FK is insufficient: storage refuses a grant that cites another part's
        // change, and verification detects a grant row that accepted history does not hold.
        use ownerConnection = database.OwnerSource.OpenConnection()

        let foreign =
            try
                DatabaseSession.execute
                    ownerConnection
                    "UPDATE claimgrind.grants SET granted_sequence=2,granted_effect_index=0 WHERE role='CASE_HANDLER'"
                    [||]
                    token
                |> sync
                |> ignore

                None
            with :? Npgsql.PostgresException as error ->
                Some error.SqlState

        Expect.equal foreign (Some "CC004") "Storage refuses a grant citing another part's change"

        let removed =
            DatabaseSession.execute
                ownerConnection
                "DELETE FROM claimgrind.grants WHERE role='CASE_HANDLER'"
                [||]
                token
            |> sync

        Expect.equal removed 1 "The poison removes the accepted grant row"

        match administration.Verify(None, None, System.DateTimeOffset.UtcNow, token) |> sync with
        | VerificationResult.Diverged finding ->
            Expect.equal
                finding.Finding
                VerificationFinding.PeopleProjection
                "A grant row missing from accepted history's projection is detected"
        | other -> failtestf "Poisoned grant provenance must diverge: %A" other

        administration.Maintenance(
            (MaintenanceChange.Acquire(0L, System.Guid.Parse "10000000-0000-4000-8000-000000000099")),
            token
        )
        |> sync
        |> ignore

        let checkpoint =
            InstallationCheckpoint.create fixture.InstallationId finalReceipt.Position None
            |> Option.get

        let rebuilt =
            administration.Rebuild(
                checkpoint,
                (MaintenanceHandle.create
                    1L
                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                 |> Option.get),
                token
            )
            |> sync

        let rebuilt =
            rebuilt
            |> Result.defaultWith (fun error -> failtestf "Rebuild failed: %A" error)

        Expect.equal
            (rebuilt.PreviousDivergence |> Option.map _.Finding)
            (Some VerificationFinding.PeopleProjection)
            "Rebuild reports and restores the accepted grant"

        match
            administration.Verify(Some checkpoint, None, System.DateTimeOffset.UtcNow, token)
            |> sync
        with
        | VerificationResult.Verified _ -> ()
        | other -> failtestf "Rebuilt actual root verification: %A" other
    finally
        database.Fixture.Dispose()

let private profileReplayBeforeAdmission () =
    let database = PostgresFixture.create () |> sync

    try
        let fixture = database.Fixture
        let service = bootstrap fixture |> sync
        let raw = Guid.CreateVersion7()
        let identity = OperationId.create raw |> Option.get

        let input: ActorProfileInput =
            {
                DisplayName = " retained name "
                DigestEmail = None
                Contact = Some " retained contact "
            }

        let profile =
            ActorProfile.restore input
            |> Result.defaultWith (fun error -> failtestf "%A" error)

        Expect.isError
            (ActorProfile.admit profile)
            "Current policy refuses the historical authored shape"

        let target = ActorId.ofOperationId (CaseFixtures.operationId (id fixture 1))

        let acceptedRoot =
            fixture.Store.Write
                {
                    WriteOperation.RequiresEncryption = true
                    Work =
                        fun tx ->
                            task {
                                let! before = PersonAcquisition.principal tx fixture.Owner
                                let person = before |> Option.get

                                let header =
                                    {
                                        OperationHeader.InstallationId = fixture.InstallationId
                                        Sequence = Sequence.successor tx.Head.Sequence
                                        PreviousHash = tx.Head.EntryHash
                                        OperationId = identity
                                        Authority = Authority.Actor target
                                        RecordedAt = tx.ObservedAt
                                        BusinessDate = None
                                    }

                                let change =
                                    {
                                        PartChange.Aggregate = AggregateReference.Person target
                                        PartId = ActorId.value target
                                        Revision = Revision.successor person.Revision
                                        NaturalKey = None
                                        Value =
                                            PartValue.Person
                                                {
                                                    Principal = None
                                                    Enabled = person.Actor.Enabled
                                                    Grants = []
                                                    Profile = ProfileValue.Present(Some profile)
                                                }
                                        Erases = None
                                        Stamp =
                                            {
                                                Position =
                                                    EffectPosition.create header.Sequence 0
                                                    |> Option.get
                                                OperationId = identity
                                                RecordedAt = tx.ObservedAt
                                                Authority = Authority.Actor target
                                            }
                                    }

                                let inputs =
                                    InputMap.create
                                        (Map.ofList
                                            [
                                                Submissions.input InputTarget.ProfileDisplayName,
                                                InputValue.Text input.DisplayName
                                                Submissions.input InputTarget.ProfileContact,
                                                InputValue.Text input.Contact.Value
                                            ])
                                        Map.empty
                                    |> Option.get

                                let retained =
                                    RetainedOperation.create
                                        header
                                        (TaskId.ofLiteral "people.setProfile")
                                        (Binding.People(target, Revision.first))
                                        inputs
                                        [ change ]
                                        tx.NewPayloadNonce
                                    |> Result.defaultWith (fun error -> failtestf "%A" error)

                                do! tx.Append retained

                                let after =
                                    Person.apply (Some person) change
                                    |> Result.defaultWith (fun error -> failtestf "%A" error)

                                let rows =
                                    ProjectionRows.person after
                                    |> Result.defaultWith (fun error -> failtestf "%A" error)

                                do! tx.ProjectPerson rows
                                return Verdict.Proceed retained
                            }
                    Requester = ignore
                    CancellationToken = token
                }
            |> sync
            |> Result.defaultWith (fun error -> failtestf "Historical profile setup: %A" error)
            |> function
                | Verdict.Proceed retained -> retained
                | other -> failtestf "Historical profile setup verdict: %A" other

        let execute operation expected =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (service).Store
                        (operation)
                        (fixture.Owner)
                        (Some expected)
                        "people.setProfile"
                        (ClaimGrind.TestSupport.Submissions.profile (input))

                return! ApprovedService.executeSubmission (service) submission (token)
            })
            |> sync

        let replayed = execute raw 1L |> replayReceipt

        Expect.equal
            replayed.OperationId
            identity
            "Exact accepted retry precedes current profile admission"

        Expect.equal replayed.Position acceptedRoot.Root.Position "Replay retains original proof"

        match (execute (Guid.CreateVersion7()) 2L).Outcome with
        | ExecuteResult.Rejected(Refusal.InvalidInput issues) ->
            Expect.equal
                (InputIssues.toList issues |> List.map _.Target)
                [ InputTarget.ProfileDisplayName; InputTarget.ProfileContact ]
                "Independent current profile issues accumulate once"
        | other -> failtestf "Fresh operation must receive current profile policy: %A" other

        use administration =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        Expect.equal
            (administration.Head token |> sync |> _.Position)
            acceptedRoot.Root.Position
            "Refusal does not append"

        match administration.Verify(None, None, System.DateTimeOffset.UtcNow, token) |> sync with
        | VerificationResult.Verified _ -> ()
        | other -> failtestf "Replay checks permanent typed profile semantics: %A" other
    finally
        database.Fixture.Dispose()

let private openingAdmission () =
    let database = PostgresFixture.create () |> sync

    try
        let service = caseWorker database.Fixture |> sync

        let submission =
            StoreFixtures.request
                database.Fixture
                40
                "TEST-ADMISSION"
                0L
                "case.open"
                (Submissions.fields
                    [
                        BusinessField.ReceivedDate, "2099-01-01"
                        BusinessField.IncidentDate, "2099-01-02"
                        BusinessField.IncidentCountry, "QQ"
                        BusinessField.ClaimedAmount, "100"
                    ])

        let reply = ApprovedService.executeSubmission service submission token |> sync

        match reply.Outcome with
        | ExecuteResult.Rejected(Refusal.InvalidInput issues) ->
            Expect.equal
                (issues |> InputIssues.toList |> List.map _.Target |> Set.ofList)
                (set
                    [
                        InputTarget.Field BusinessField.ReceivedDate
                        InputTarget.Field BusinessField.IncidentDate
                        InputTarget.Field BusinessField.IncidentCountry
                        InputTarget.Field BusinessField.ClaimedCurrency
                    ])
                "Delivery framing leaves contextual and independent field checks to one decision"
        | other -> failtestf "Expected input refusal, got %A" other
    finally
        database.Fixture.Dispose()

[<Tests>]
let tests =
    testList
        "operation root runtime"
        [
            testCase
                "PostgreSQL operation readers, same-root continuation and projection rebuild"
                runtime
            testCase
                "accepted people replay precedes current profile admission"
                profileReplayBeforeAdmission
            testCase "operation admission collects syntax and business date issues" openingAdmission
        ]
