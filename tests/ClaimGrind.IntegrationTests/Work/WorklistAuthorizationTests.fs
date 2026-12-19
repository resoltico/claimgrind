module ClaimGrind.IntegrationTests.WorklistAuthorizationTests

open System
open System.Threading
open System.Globalization
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport

[<Tests>]
let tests =
    testCase
        "installation reads fail closed on a contradicted service grant and recover when repaired"
        (fun () ->
            let adminPrincipal =
                PrincipalKey.human "https://scope.example/" "admin"
                |> Result.defaultWith (string >> failtest)

            let database =
                PostgresFixture.createFor adminPrincipal
                |> fun pending -> pending.GetAwaiter().GetResult()

            use _owned =
                { new IDisposable with
                    member _.Dispose() = database.Fixture.Dispose()
                }

            let operationId = StoreFixtures.id database.Fixture

            let admin =
                StoreFixtures.caseWorker database.Fixture
                |> fun pending -> pending.GetAwaiter().GetResult()

            let core principal =
                StoreFixtures.core database.Fixture principal

            let context =
                Service.context admin () CancellationToken.None
                |> fun pending -> pending.GetAwaiter().GetResult()

            let today =
                match context with
                | Outcome.Succeeded {
                                        Requester = RequesterState.Active current
                                    } -> current.Runtime.Basis.BusinessDate
                | other -> failtestf "Expected current fixture date: %A" other

            let dueDate = today.AddDays(7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)

            let references = ResizeArray<string>()

            for index in 0..1 do
                let opened =
                    Service.executeSubmission
                        (core adminPrincipal)
                        ((ClaimGrind.TestSupport.Submissions.createRaw
                            "case.open"
                            (operationId (3 + index))
                            (ClaimGrind.Application.Contracts.OperationBinding.CaseNew(0L))
                            (ClaimGrind.TestSupport.Submissions.fields (
                                RegistrationInput.values (DomainInputs.registration)
                            ))))
                        CancellationToken.None
                    |> fun task -> task.GetAwaiter().GetResult()

                match opened.Outcome with
                | ExecuteResult.Accepted receipt ->
                    references.Add(
                        CaseReference.format (StoreFixtures.caseReceipt receipt).Reference
                    )
                | _ -> failtestf "Fixture opening failed: %A" opened

            let servicePrincipal =
                PrincipalKey.service "https://scope.example/" "service"
                |> Result.defaultWith (string >> failtest)

            let serviceId = operationId 10

            let registered =
                (task {
                    let! submission =
                        ClaimGrind.TestSupport.StoreFixtures.personSubmission
                            (admin).Store
                            (serviceId)
                            (servicePrincipal)
                            (Some 0L)
                            "people.register"
                            (ClaimGrind.TestSupport.Submissions.profile (DomainInputs.actorProfile))

                    return! Service.executeSubmission (admin) submission (CancellationToken.None)
                })
                |> fun pending -> pending.GetAwaiter().GetResult()

            StoreFixtures.acceptedPeople registered

            let granted =
                StoreFixtures.grant
                    admin
                    (operationId 11)
                    servicePrincipal
                    {
                        Role = Role.CaseReader
                        Scope = GrantTarget.Installation
                    }
                    true
                |> fun pending -> pending.GetAwaiter().GetResult()

            StoreFixtures.acceptedPeople granted

            let changed =
                task {
                    use! connection = database.OwnerSource.OpenConnectionAsync()

                    return!
                        DatabaseSession.execute
                            connection
                            "INSERT INTO claimgrind.grants(actor_id,role,case_id,granted_sequence,granted_effect_index) SELECT $1,'DATA_STEWARD',$2,operation_sequence,effect_index FROM claimgrind.ledger_effects WHERE part_kind='PERSON' AND part_id=$1 AND revision=1"
                            [| box serviceId; box (operationId 3) |]
                            CancellationToken.None
                }
                |> fun pending -> pending.GetAwaiter().GetResult()

            Expect.equal
                changed
                1
                "The negative control inserts exactly one forbidden scoped projection role"

            let corruptedCase = CaseFixtures.caseId (operationId 3)

            // The row contradicts the service's accepted history, so every read it makes fails as
            // an integrity fault instead of excluding only the affected case.
            let persisted =
                database.Fixture.Store.Read
                    {
                        Work =
                            (fun tx ->
                                AccessReads.accessCases tx (servicePrincipal, [ corruptedCase ]))
                        Requester = ignore
                        CancellationToken = CancellationToken.None
                    }
                |> fun pending -> pending.GetAwaiter().GetResult()

            Expect.equal
                (persisted |> Result.map ignore)
                (Error StoreFailure.Integrity)
                "The people loader refuses rows that contradict accepted history"

            let service = core servicePrincipal

            let get () =
                Service.get
                    service
                    {
                        Target = CaseSelector.Reference references[0]
                    }
                    CancellationToken.None
                |> fun task -> task.GetAwaiter().GetResult()

            let list () =
                Service.list
                    service
                    (Inputs.caseListPage { AfterCursor = None; Limit = 50 })
                    CancellationToken.None
                |> fun task -> task.GetAwaiter().GetResult()

            let integrity outcome message =
                match outcome with
                | Outcome.Failed CoreFault.StoreIntegrityError -> ()
                | other -> failtestf "%s: %A" message other

            integrity (get ()) "A contradicted grant refuses case.get"
            integrity (list ()) "A contradicted grant refuses case.list"

            task {
                use! connection = database.OwnerSource.OpenConnectionAsync()

                let! removed =
                    DatabaseSession.execute
                        connection
                        "DELETE FROM claimgrind.grants WHERE actor_id=$1 AND role='DATA_STEWARD'"
                        [| box serviceId |]
                        CancellationToken.None

                Expect.equal removed 1 "The repair removes exactly the injected row"
            }
            |> fun pending -> pending.GetAwaiter().GetResult()

            let listed = list ()

            match listed with
            | Outcome.Succeeded page ->
                Expect.equal
                    (page.Items
                     |> List.map (fun row -> CaseReference.format row.Reference)
                     |> List.sort)
                    (List.sort [ references[0]; references[1] ])
                    "A repaired installation read lists every case"

                let row =
                    page.Items
                    |> List.find (fun row -> CaseReference.format row.Reference = references[1])

                Expect.isNone
                    row.NextReminder
                    "A case without reminders has no next-reminder identity"

                Expect.isNone
                    row.Responsible
                    "An unassigned case has no responsible actor reference"

                Expect.equal row.PendingReminders 0L "The list exposes the core pending count"

                Expect.equal
                    row.Headline
                    CaseHeadline.Undecided
                    "The core headline reflects case progress"

                Expect.equal
                    row.Attention
                    [ CaseAttention.NoPendingReminder; CaseAttention.Unassigned ]
                    "A readable open case reports independent attention reasons"
            | _ -> failtestf "Expected an authorized unrelated-case page, got %A" listed

            for query, expected in
                [
                    references[0].ToLowerInvariant(), Some references[0]
                    references[1].ToLowerInvariant(), Some references[1]
                    "CC-", None
                ] do
                let request = Inputs.caseListPage { AfterCursor = None; Limit = 1 }

                let request =
                    { request with
                        Filter =
                            { request.Filter with
                                Text = Some query
                            }
                    }

                match
                    Service.list service request CancellationToken.None
                    |> fun task -> task.GetAwaiter().GetResult()
                with
                | Outcome.Succeeded page ->
                    Expect.equal
                        (page.ExactReference
                         |> Option.map (fun exact -> CaseReference.format exact.CaseReference))
                        expected
                        "Exact matches use case-folding and the same read authorization"
                | result -> failtestf "Expected authorized search page, got %A" result

            let target =
                {
                    Target = CaseSelector.Reference references[1]
                }

            for principal, expected in
                [ adminPrincipal, Some(TaskId.ofLiteral "case.decide"); servicePrincipal, None ] do
                match
                    Service.get (core principal) target CancellationToken.None
                    |> fun task -> task.GetAwaiter().GetResult()
                with
                | Outcome.Succeeded model ->
                    Expect.equal
                        model.Advice.Recommended
                        expected
                        "A recommendation requires an offered act"

                    Expect.equal
                        model.Headline
                        CaseHeadline.Undecided
                        "Detail and listing use core headline semantics"

                    Expect.equal
                        model.Attention
                        [ CaseAttention.NoPendingReminder; CaseAttention.Unassigned ]
                        "Detail and listing agree"
                | result -> failtestf "Expected readable detail, got %A" result

            let reminderId = operationId 20

            let created =
                Service.executeSubmission
                    (core adminPrincipal)
                    ((ClaimGrind.TestSupport.Submissions.createRaw)
                        "reminder.create"
                        (reminderId)
                        (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                            (CaseSelector.Reference references[1]),
                            None
                        ))
                        (ClaimGrind.TestSupport.Submissions.reminderPlan
                            ("Review evidence")
                            (dueDate)))
                    CancellationToken.None
                |> fun task -> task.GetAwaiter().GetResult()

            match created.Outcome with
            | ExecuteResult.Accepted _ -> ()
            | result -> failtestf "Expected accepted reminder, got %A" result

            match
                Service.list
                    service
                    (Inputs.caseListPage { AfterCursor = None; Limit = 50 })
                    CancellationToken.None
                |> fun task -> task.GetAwaiter().GetResult()
            with
            | Outcome.Succeeded page ->
                let row =
                    page.Items
                    |> List.find (fun row -> CaseReference.format row.Reference = references[1])

                Expect.equal
                    row.PendingReminders
                    1L
                    "The current snapshot includes the created reminder"

                match row.NextReminder with
                | Some next ->
                    Expect.equal
                        (ReminderId.value next.ReminderId)
                        reminderId
                        "The renderer can open the exact next reminder"

                    Expect.equal
                        (ReminderAction.format next.Action)
                        "Review evidence"
                        "The action is core supplied"

                    Expect.equal
                        (CalendarDate.format next.Due)
                        dueDate
                        "The due date belongs to that reminder"

                    Expect.equal
                        next.Timing
                        NextReminderTiming.Upcoming
                        "Due state uses the snapshot business date"
                | None -> failtest "A pending reminder must have a next reminder"
            | result -> failtestf "Expected readable scheduled case, got %A" result)
