module ClaimGrind.TestSupport.CaseWorkContract

open System
open System.Threading
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.RecordFormat
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None

let private read =
    function
    | Outcome.Succeeded value -> value
    | other -> failtestf "Expected read success: %A" other

let private caseCount view (counts: WorkViews) =
    counts.CaseViews |> List.find (fun row -> row.View = view) |> _.Count

let private reminderCount view (counts: WorkViews) =
    counts.ReminderViews |> List.find (fun row -> row.View = view) |> _.Count

let private execute fixture core operation reference revision task values =
    ApprovedService.executeSubmission
        core
        (((request fixture operation reference revision task values)))
        token

let private get core caseId =
    Service.get core { Target = CaseSelector.Id caseId } token

let private candidates core caseId after limit =
    Service.assignees
        core
        {
            Target = CaseSelector.Id caseId
            AfterCursor = after
            Limit = limit
        }
        token

let private list core filter =
    Service.list
        core
        {
            Traversal = None
            Page = { AfterCursor = None; Limit = 50 }
            Filter = filter
        }
        token

let internal assignmentAndDisclosure fixture =
    task {
        let! owner = caseWorker fixture

        let person =
            PrincipalKey.human "https://issuer.example/" "case-work-assignee"
            |> Result.defaultWith (string >> failtest)

        let reader =
            PrincipalKey.human "https://issuer.example/" "scoped-reader"
            |> Result.defaultWith (string >> failtest)

        let automation =
            PrincipalKey.service "https://issuer.example/" "service-handler"
            |> Result.defaultWith (string >> failtest)

        for operation, principal in [ 10, person; 11, reader; 12, automation ] do
            let! registered =
                (task {
                    let! submission =
                        ClaimGrind.TestSupport.StoreFixtures.personSubmission
                            (fixture.Store)
                            ((id fixture operation))
                            (principal)
                            (None)
                            "people.register"
                            (ClaimGrind.TestSupport.Submissions.profile (
                                ClaimGrind.TestSupport.DomainInputs.actorProfile
                            ))

                    return! ApprovedService.executeSubmission (owner) submission (token)
                })

            acceptedPeople registered

        let! opened =
            execute
                (fixture)
                (owner)
                (20)
                ("WORK-A")
                (0L)
                "case.open"
                (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values registration)
                 |> Map.add
                     (TaskCollectionId.input TaskCollectionId.Parties)
                     (SubmissionValue.Rows
                         [
                             Map.ofList
                                 [
                                     TaskInputId.Target InputTarget.PartyRole,
                                     SubmissionValue.Text "CLAIMANT"
                                     TaskInputId.Target InputTarget.PartyName,
                                     SubmissionValue.Text "Reminder parent claimant"
                                 ]
                         ]))

        let caseId = accepted opened |> caseReceipt |> _.CaseId

        let! other =
            execute
                (fixture)
                (owner)
                (21)
                ("WORK-B")
                (0L)
                "case.open"
                (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values (registration)))

        let otherId = accepted other |> caseReceipt |> _.CaseId

        for operation, principal, role, scope in
            [
                22, person, Role.CaseHandler, GrantTarget.caseId caseId
                23, reader, Role.CaseReader, GrantTarget.caseId caseId
                24, automation, Role.CaseHandler, GrantTarget.Installation
            ] do
            let! changed =
                grant owner (id fixture operation) principal { Role = role; Scope = scope } true

            acceptedPeople changed

        let observations = ResizeArray<DateTimeOffset>()

        let observedStore =
            { new IStore with
                member _.RecordDisclosure(event, token) =
                    fixture.Store.RecordDisclosure(event, token)

                member _.KeyAttachment attachment = fixture.Store.KeyAttachment attachment
                member _.Context query = fixture.Store.Context query
                member _.Write operation = fixture.Store.Write operation

                member _.Read operation =
                    fixture.Store.Read
                        { operation with
                            Work =
                                fun tx ->
                                    task {
                                        observations.Add tx.ObservedAt
                                        return! operation.Work tx
                                    }
                        }
            }

        let observedOwner = { owner with Store = observedStore }
        let! first = candidates observedOwner caseId None 1
        let first = read first
        Expect.equal observations.Count 1 "Candidate paging uses one authorized snapshot"

        Expect.equal
            first.Basis.ObservedAt
            observations[0]
            "Observation is the exact picker transaction instant"

        Expect.equal
            first.Basis.BusinessDate
            (fixture.Calendar.DateAt observations[0])
            "Business date comes from the installation calendar"

        Expect.equal
            first.Basis.TimeZoneId
            fixture.Calendar.TimeZoneId
            "Installation zone is retained"

        Expect.equal
            (first.Items |> List.map _.ActorId)
            [ CaseFixtures.actorId (id fixture 1) ]
            "First bounded eligible human"

        Expect.isSome first.NextCursor "The second eligible account remains discoverable"
        let! second = candidates owner caseId first.NextCursor 1
        let second = read second

        Expect.equal
            second.Items
            [
                {
                    ActorId = CaseFixtures.actorId (id fixture 10)
                    DisplayName =
                        DisplayName.Named(
                            PartyName.parse DomainInputs.actorProfile.DisplayName
                            |> Result.defaultWith (string >> failtest)
                        )
                    PrincipalKind = PrincipalKind.Human
                    Availability = ActorAvailability.Available
                }
            ]
            "Only purpose-limited account identity is disclosed"

        Expect.isNone second.NextCursor "No reader, service or unrelated account is included"
        let! wrongScope = candidates owner otherId first.NextCursor 1

        Expect.equal
            wrongScope
            (Outcome.Rejected Refusal.InvalidCursor)
            "Candidate cursors bind the actual case"

        for principal in [ reader; automation ] do
            let! denied = candidates (core fixture principal) caseId None 10

            Expect.equal
                denied
                (Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable))
                "Reading a case cannot reveal an assignee directory"

        let! readerCase = get (core fixture reader) caseId
        Expect.isFalse (read readerCase).Mine "A scoped read grant is not responsibility"

        let! serviceNote =
            ApprovedService.executeSubmission
                (core fixture automation)
                (Submissions.createRaw
                    "note.add"
                    (id fixture 27)
                    (OperationBinding.Note(CaseSelector.Id caseId, None))
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.NoteText,
                            SubmissionValue.Text "A service account cannot add this note"
                        ]))
                token

        Expect.equal
            serviceNote.Outcome
            (ExecuteResult.Rejected(
                Refusal.Access(AccessRefusal.HumanAccountRequired Capability.ManageCaseWork)
            ))
            "The case handler grant does not make the service account eligible for human case work"

        let! context = Service.context owner () token
        let today = (Inputs.activeContext (read context)).Runtime.Basis.BusinessDate
        let tomorrow = CalendarDate.ofDate (today.AddDays 1) |> CalendarDate.format

        let update: OperationSubmission =
            ClaimGrind.TestSupport.Submissions.createRaw
                "work.update"
                (id fixture 30)
                (ClaimGrind.Application.Contracts.OperationBinding.Work(
                    (CaseSelector.Id caseId),
                    (0L)
                ))
                (ClaimGrind.TestSupport.Submissions.work (
                    {
                        Responsible =
                            WorkValue.Set(ActorId.format (CaseFixtures.actorId (id fixture 10)))
                        Summary = WorkValue.Set "Awaiting evidence"
                    }
                ))

        let! assigned = ApprovedService.executeSubmission owner ((update)) token
        let receipt = accepted assigned

        match receipt.Subject with
        | ReceiptSubject.Work work ->
            Expect.equal (Revision.value work.Revision) 1L "First independent work edit"
        | _ -> failtest "Expected work receipt"

        let! planned =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.create"
                    (id fixture 130)
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                        (CaseSelector.Id caseId),
                        None
                    ))
                    (ClaimGrind.TestSupport.Submissions.reminderPlan ("Request evidence") (tomorrow)))
                token

        accepted planned |> ignore
        let! current = get owner caseId
        let current = read current

        Expect.equal
            (Revision.value current.Snapshot.Revision)
            1L
            "Work and reminder writes preserve fact revision"

        Expect.equal
            (Revision.value current.Work.Revision)
            1L
            "Reminder does not advance work revision"

        Expect.equal
            current.Work.NextReminderTiming
            NextReminderTiming.Upcoming
            "Future planned reminder is supported"

        Expect.equal current.Work.PendingReminders 1L "Reminder units"

        Expect.equal
            (current.Work.Responsible
             |> Option.map (fun value ->
                 value.ActorId, (value.Availability = ActorAvailability.Available)))
            (Some(CaseFixtures.actorId (id fixture 10), true))
            "Relation-scoped identity and eligibility"

        let! mine =
            list
                (core fixture person)
                { CaseListFilter.empty with
                    Assignment = Some CaseAssignment.AssignedToMe
                }

        Expect.equal
            ((read mine).Items |> List.map _.CaseId)
            [ caseId ]
            "Mine follows responsibility inside access"

        let! notMine =
            list
                (core fixture reader)
                { CaseListFilter.empty with
                    Assignment = Some CaseAssignment.AssignedToMe
                }

        Expect.isEmpty (read notMine).Items "Read grant does not assign"

        let scopedQueue: ReminderListRequest =
            {
                Traversal = None
                Target = Some(CaseSelector.Id caseId)
                State = Some(ReminderStateSelection.State ReminderState.Pending)
                Kind = None
                DeadlineOutcome = None
                Due = None
                Assignment = None
                Text = None
                AfterCursor = None
                Limit = 50
                View = None
                IncludeInactive = None
            }

        for target in [ Some(CaseSelector.Id caseId); None ] do
            let! queue =
                Service.reminders (core fixture person) { scopedQueue with Target = target } token

            let queue = read queue
            Expect.equal queue.Items.Length 1 "Scoped-only current reminder visibility"

            Expect.equal
                (queue.Items.Head.Claimants |> List.map PartyName.format)
                [ "Reminder parent claimant" ]
                "Queue context comes from the current parent case"

            Expect.equal
                (queue.Items.Head.Responsible |> Option.map _.ActorId)
                (Some(CaseFixtures.actorId (id fixture 10)))
                "The responsible person is not substituted with the recorder"

            Expect.notEqual
                (Some queue.Items.Head.RecordedBy.ActorId)
                (queue.Items.Head.Responsible |> Option.map _.ActorId)
                "Independent attribution control"

            Expect.contains
                queue.Items.Head.Acts
                (TaskId.ofLiteral "reminder.completeAndPlanNext")
                "Scoped current work people supplies actions"

        let! invisiblePage =
            list
                (core fixture person)
                { CaseListFilter.empty with
                    Text = Some "Nothing matches this filter"
                }

        Expect.isEmpty (read invisiblePage).Items "Independent page filter control"

        let! scopedOverview =
            Service.workViews (core fixture person) WorkViewsRequest.overview token

        Expect.equal
            (caseCount CaseView.All (read scopedOverview))
            1L
            "View counts ignore the text page filter but obey scope"

        Expect.equal
            (caseCount CaseView.NeedsAttention (read scopedOverview))
            0L
            "An active open case with an available assignee and future reminder is not attention work"

        let! mineOverview =
            Service.workViews (core fixture person) WorkViewsRequest.overview token

        Expect.equal
            (caseCount CaseView.Mine (read mineOverview))
            1L
            "Mine inherits current case responsibility"

        let peopleOnly =
            PrincipalKey.human "https://issuer.example/" "people-only-owner"
            |> Result.defaultWith (string >> failtest)

        let! registeredOwner =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 13))
                        (peopleOnly)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            ClaimGrind.TestSupport.DomainInputs.actorProfile
                        ))

                return! ApprovedService.executeSubmission (owner) submission (token)
            })

        acceptedPeople registeredOwner

        let! ownerGrant =
            grant
                owner
                (id fixture 25)
                peopleOnly
                {
                    Role = Role.Owner
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople ownerGrant

        let! noCounts =
            Service.workViews (core fixture peopleOnly) WorkViewsRequest.overview token

        Expect.equal
            noCounts
            (Outcome.Rejected(Refusal.Access(AccessRefusal.NotAuthorized Capability.ReadCase)))
            "People-only role learns no case counts"

        let pending =
            Submissions.createRaw
                "work.update"
                (id fixture 31)
                (OperationBinding.Work(CaseSelector.Id caseId, 1L))
                (Submissions.work
                    {
                        Responsible =
                            WorkValue.Set(ActorId.format (CaseFixtures.actorId (id fixture 10)))
                        Summary = WorkValue.Set "Reviewed draft"
                    })

        let! preview = Service.previewSubmission owner pending token

        match preview.Outcome with
        | Outcome.Succeeded(Previewed.Reviewed _) -> ()
        | other -> failtestf "Preview control: %A" other

        let! revoked =
            grant
                owner
                (id fixture 32)
                person
                {
                    Role = Role.CaseHandler
                    Scope = GrantTarget.caseId caseId
                }
                false

        acceptedPeople revoked
        let! refused = ApprovedService.executeSubmission owner pending token

        Expect.equal
            refused.Outcome
            (ExecuteResult.Rejected(Refusal.Case CaseRefusal.AssigneeUnavailable))
            "Action rechecks selected assignee after preview"

        let! retained = get owner caseId
        let retained = read retained

        Expect.equal
            (Revision.value retained.Snapshot.Revision)
            1L
            "No financial revision from refusal or revocation"

        Expect.equal (Revision.value retained.Work.Revision) 1L "No work revision from refusal"

        Expect.equal
            (retained.Work.Responsible
             |> Option.map (fun value -> value.Availability = ActorAvailability.Available))
            (Some false)
            "Unavailable relation remains factual"

        let resubmitted =
            Submissions.createRaw
                "work.update"
                (id fixture 37)
                (OperationBinding.Work(CaseSelector.Id caseId, 1L))
                (Submissions.work
                    {
                        Responsible =
                            WorkValue.Set(ActorId.format (CaseFixtures.actorId (id fixture 10)))
                        Summary = WorkValue.Keep
                    })

        let! invalidRetention = ApprovedService.executeSubmission owner resubmitted token

        Expect.equal
            invalidRetention.Outcome
            (ExecuteResult.Rejected(Refusal.Case CaseRefusal.AssigneeUnavailable))
            "Resubmitting the unavailable current assignee is refused"

        let! hidden = get (core fixture person) caseId

        Expect.equal
            hidden
            (Outcome.Rejected(
                Refusal.Access(AccessRefusal.RequesterNotActive RequesterKind.NoRoles)
            ))
            "Assignment cannot restore revoked access"

        let! stale =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.withOperationId (id fixture 33) (update)))
                token

        match stale.Outcome with
        | ExecuteResult.Rejected(Refusal.RevisionConflict conflict) ->
            Expect.equal
                (Revision.value conflict.ActualRevision)
                1L
                "Independent work revision conflict"

            Expect.isSome conflict.Changes "The authorized snapshot supplies conflict history"
        | other -> failtestf "Expected revision conflict, got %A" other

        for principal in [ reader; automation ] do
            let! denied =
                ApprovedService.executeSubmission
                    (core fixture principal)
                    (Submissions.createRaw
                        "work.update"
                        (id fixture 34)
                        (OperationBinding.Work(CaseSelector.Id caseId, 1L))
                        (Submissions.work
                            {
                                Responsible = WorkValue.Clear
                                Summary = WorkValue.Keep
                            }))
                    token

            Expect.isFalse
                (match denied.Outcome with
                 | ExecuteResult.Accepted _ -> true
                 | _ -> false)
                "Reader/service cannot manage work"

        let! disabled =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 35))
                        (person)
                        (None)
                        "people.disable"
                        (Map.empty)

                return! ApprovedService.executeSubmission (owner) submission (token)
            })

        acceptedPeople disabled
        let! afterDisable = get owner caseId

        Expect.equal
            (read afterDisable).Work.Revision
            retained.Work.Revision
            "Disable changes no authored work revision"

        let! cleared =
            ApprovedService.executeSubmission
                owner
                (Submissions.createRaw
                    "work.update"
                    (id fixture 36)
                    (OperationBinding.Work(CaseSelector.Id caseId, 1L))
                    (Submissions.work
                        {
                            Responsible = WorkValue.Clear
                            Summary = WorkValue.Keep
                        }))
                token

        accepted cleared |> ignore
        let! clearedView = get owner caseId
        Expect.isNone (read clearedView).Work.Responsible "Clear assignment explicitly"

        Expect.equal
            ((read clearedView).Work.Summary |> Option.map HandlingSummary.format)
            (Some "Awaiting evidence")
            "Unrelated summary retained"

        Expect.equal
            (read clearedView).Work.PendingReminders
            1L
            "Assignment does not rewrite reminders"
    }

let internal dueFiltersAndOrder fixture =
    task {
        let! owner = caseWorker fixture
        let! context = Service.context owner () token
        let context = Inputs.activeContext (read context)
        let today = context.Runtime.Basis.BusinessDate

        let date offset =
            today.AddDays offset |> CalendarDate.ofDate |> CalendarDate.format

        let add operation reference text due =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.create"
                    (id fixture operation)
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                        ((caseTarget fixture reference)),
                        None
                    ))
                    (ClaimGrind.TestSupport.Submissions.reminderPlan (text) (due)))
                token

        for operation, reference in
            [
                50, "WORK-OVERDUE"
                51, "WORK-TODAY"
                52, "WORK-UPCOMING"
                53, "WORK-UNSCHEDULED"
            ] do
            let facts =
                if operation = 50 then
                    DomainInputs.registrationWith
                        [ BusinessField.ClaimedAmount, "500.00" ]
                        registration
                else
                    registration

            let! reply =
                execute
                    (fixture)
                    (owner)
                    (operation)
                    (reference)
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values (facts)))

            accepted reply |> ignore

        for operation, reference, text, due in
            [
                60, "WORK-OVERDUE", "Overdue action", date -1
                61, "WORK-TODAY", "Today action", date 0
                62, "WORK-UPCOMING", "Future action", date 1
                63, "WORK-OVERDUE", "Today second action", date 0
            ] do
            let! reply = add operation reference text due
            accepted reply |> ignore

        let! assigned =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "work.update"
                    (id fixture 64)
                    (ClaimGrind.Application.Contracts.OperationBinding.Work(
                        ((caseTarget fixture "WORK-TODAY")),
                        (0L)
                    ))
                    (ClaimGrind.TestSupport.Submissions.work (
                        {
                            Responsible = WorkValue.Set(ActorId.format context.ActorId)
                            Summary = WorkValue.Keep
                        }
                    )))
                token

        accepted assigned |> ignore

        for due, expected in
            [
                NextReminderTiming.Overdue, "WORK-OVERDUE"
                NextReminderTiming.Today, "WORK-TODAY"
                NextReminderTiming.Upcoming, "WORK-UPCOMING"
                NextReminderTiming.Unscheduled, "WORK-UNSCHEDULED"
            ] do
            let! page =
                list
                    owner
                    { CaseListFilter.empty with
                        NextReminderTiming = Some due
                    }

            Expect.equal
                ((read page).Items |> List.map (fun row -> caseAlias fixture row.CaseId))
                [ expected ]
                "Case minimum classification is mutually exclusive"

        let request: ReminderListRequest =
            {
                Traversal = None
                Target = None
                State = Some(ReminderStateSelection.State ReminderState.Pending)
                Kind = None
                DeadlineOutcome = None
                Due = Some ReminderDue.Today
                Assignment = None
                Text = None
                AfterCursor = None
                Limit = 1
                View = None
                IncludeInactive = None
            }

        let! first = Service.reminders owner request token
        let first = read first
        Expect.equal first.Items.Length 1 "Bounded queue"
        Expect.isSome first.NextCursor "Second today reminder exists on another/overdue case"

        let! second =
            Service.reminders
                owner
                { request with
                    AfterCursor = first.NextCursor
                }
                token

        let second = read second
        Expect.equal second.Items.Length 1 "Next keyset page"

        for page in [ first; second ] do
            Expect.equal
                page.Items.Head.Timing
                (Some ReminderDue.Today)
                "Each continuation classifies its item against that response's date basis"

        Expect.notEqual
            (Reminder.id first.Items.Head.Reminder)
            (Reminder.id second.Items.Head.Reminder)
            "Stable tie identities"

        Expect.isNone second.NextCursor "Exactly two individual today actions"

        let! summary =
            Service.caseSummary owner (CaseSummaryRequest.ungrouped CaseListFilter.empty) token

        let summary = read summary
        Expect.equal summary.Counts.Total 4L "Reminder fanout cannot duplicate cases"

        Expect.equal
            (summary.Groups
             |> List.collect _.Currencies
             |> List.choose (fun row ->
                 row.Claimed
                 |> Option.map (fun total ->
                     Currency.format row.Currency, DecimalTotal.format total.Amount)))
            [ ("EUR", "3500") ]
            "EUR500 case with two reminders contributes once"

        let! overview = Service.workViews owner WorkViewsRequest.overview token
        let overview = read overview
        Expect.equal (caseCount CaseView.All overview) 4L "Global scope"
        Expect.equal (caseCount CaseView.NoPendingReminder overview) 1L "No placeholders"
        Expect.equal (caseCount CaseView.Overdue overview) 1L "Case units"
        Expect.equal (reminderCount ReminderView.Overdue overview) 1L "Reminder units"
        Expect.equal (caseCount CaseView.Unassigned overview) 3L "Explicit responsibility"

        Expect.equal
            (caseCount CaseView.NeedsAttention overview)
            4L
            "The distinct union includes the available assignee’s due-today case"

        let! completed =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.complete"
                    (id fixture 65)
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                        ((caseTarget fixture "WORK-TODAY")),
                        Some((id fixture 61), (1L))
                    ))
                    (Map.empty))
                token

        accepted completed |> ignore
        let! after = Service.workViews owner WorkViewsRequest.overview token

        Expect.equal
            (caseCount CaseView.NoPendingReminder (read after))
            2L
            "Last completion accepts and creates monitored attention"

        let! invalid =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.completeAndPlanNext"
                    (id fixture 66)
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                        ((caseTarget fixture "WORK-OVERDUE")),
                        Some((id fixture 60), (1L))
                    ))
                    (ClaimGrind.TestSupport.Submissions.reminderPlan (" ") (date 1)))
                token

        Expect.isFalse
            (match invalid.Outcome with
             | ExecuteResult.Accepted _ -> true
             | _ -> false)
            "Invalid compound refuses"

        let! pending =
            Service.reminders
                owner
                { request with
                    Target = Some((caseTarget fixture "WORK-OVERDUE"))
                    Due = None
                    Limit = 50
                }
                token

        Expect.equal
            ((read pending).Items |> List.map (fun row -> Reminder.state row.Reminder))
            [ ReminderState.Pending; ReminderState.Pending ]
            "No partial completion"
    }

let internal reminderTiming fixture =
    task {
        let! initialOwner = caseWorker fixture

        let! stewardship =
            grant
                initialOwner
                (id fixture 699)
                fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople stewardship
        let! context = Service.context initialOwner () token

        let initialDate = (Inputs.activeContext (read context)).Runtime.Basis.BusinessDate

        let mutable businessDate = initialDate

        let calendar =
            { new IBusinessCalendar with
                member _.TimeZoneId = fixture.Calendar.TimeZoneId
                member _.CivilTime = fixture.Calendar.CivilTime
                member _.DateAt _ = businessDate
            }

        let owner = core { fixture with Calendar = calendar } fixture.Owner
        let reference = "REMINDER-TIMING"

        let! opened =
            execute
                (fixture)
                (owner)
                (700)
                (reference)
                (0L)
                "case.open"
                (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values (registration)))

        let caseId = accepted opened |> caseReceipt |> _.CaseId
        let target = CaseSelector.Id caseId

        for operation, offset in [ 701, -1; 702, 0; 703, 1; 704, 0; 705, 0 ] do
            let! created =
                ApprovedService.executeSubmission
                    owner
                    ((ClaimGrind.TestSupport.Submissions.createRaw)
                        "reminder.create"
                        (id fixture operation)
                        (ClaimGrind.Application.Contracts.OperationBinding.Reminder((target), None))
                        (ClaimGrind.TestSupport.Submissions.reminderPlan
                            (sprintf "Timing action %d" operation)
                            (initialDate.AddDays offset
                             |> CalendarDate.ofDate
                             |> CalendarDate.format)))
                    token

            accepted created |> ignore

        for operation, taskName, selected in
            [ 706, "reminder.complete", 704; 707, "reminder.cancel", 705 ] do
            let! changed =
                ApprovedService.executeSubmission
                    owner
                    (Submissions.createRaw
                        taskName
                        (id fixture operation)
                        (OperationBinding.Reminder(target, Some(id fixture selected, 1L)))
                        Map.empty)
                    token

            accepted changed |> ignore

        let request: ReminderListRequest =
            {
                Traversal = None
                Target = Some target
                State = None
                Kind = None
                DeadlineOutcome = None
                Due = None
                Assignment = None
                Text = None
                AfterCursor = None
                Limit = 50
                View = None
                IncludeInactive = None
            }

        let single operation =
            task {
                let! response =
                    Service.reminder
                        owner
                        {
                            Target = target
                            ReminderId = id fixture operation
                        }
                        token

                let response = read response

                Expect.equal
                    response.Basis.BusinessDate
                    businessDate
                    "Single timing uses its actual installation business date"

                Expect.equal
                    response.Basis.TimeZoneId
                    calendar.TimeZoneId
                    "Single observation identifies installation zone"

                return response.Item
            }

        let checkPage query expected =
            task {
                let! response = Service.reminders owner query token
                let response = read response

                Expect.equal
                    response.Basis.BusinessDate
                    businessDate
                    "Page timing uses its actual installation business date"

                Expect.equal
                    response.Basis.TimeZoneId
                    calendar.TimeZoneId
                    "Page observation identifies installation zone"

                Expect.equal
                    (response.Items
                     |> List.map (fun item ->
                         Reminder.id item.Reminder |> ReminderId.value, item.Timing)
                     |> Map.ofList)
                    (expected
                     |> List.map (fun (operation, timing) -> id fixture operation, timing)
                     |> Map.ofList)
                    "Independent expected current timing for each selected reminder"

                return response
            }

        let expected =
            [
                701, Some ReminderDue.Overdue
                702, Some ReminderDue.Today
                703, Some ReminderDue.Upcoming
                704, None
                705, None
            ]

        for operation, timing in expected do
            let! item = single operation
            Expect.isTrue item.Active "An open parent remains active even for terminal reminders"

            Expect.equal
                item.Timing
                timing
                "Single read distinguishes pending timing from terminal state"

        let pendingExpected = expected |> List.take 3
        let! _ = checkPage request pendingExpected
        let! _ = checkPage { request with Target = None } pendingExpected

        for state, operation in [ ReminderState.Completed, 704; ReminderState.Cancelled, 705 ] do
            let explicitState =
                { request with
                    State = Some(ReminderStateSelection.State state)
                }

            let! _ = checkPage explicitState [ operation, None ]
            let! _ = checkPage { explicitState with Target = None } [ operation, None ]
            ()

        let! first =
            checkPage
                { request with
                    State = Some(ReminderStateSelection.State ReminderState.Pending)
                    Kind = None
                    DeadlineOutcome = None
                    Due = Some ReminderDue.Today
                    Limit = 1
                }
                [ 702, Some ReminderDue.Today ]

        Expect.isNone
            first.NextCursor
            "Terminal reminders matching the date are excluded by the pending-state filter"

        let stored () =
            fixture.Store.Read
                {
                    Requester = ignore
                    CancellationToken = token
                    Work =
                        fun tx ->
                            task {
                                let! activity =
                                    LedgerReads.timelinePage
                                        tx
                                        {
                                            CaseId = caseId
                                            Filter = None
                                            Range = None
                                            BeforePosition = None
                                            Limit = 50
                                        }

                                let! reminder =
                                    ReminderReads.findReminder
                                        tx
                                        (ReminderId.create (id fixture 702) |> Option.get)

                                return activity, reminder
                            }
                }

        let! beforePassage = stored ()
        businessDate <- initialDate.AddDays 1
        let! yesterday = single 702

        Expect.equal
            yesterday.Timing
            (Some ReminderDue.Overdue)
            "Date passage reclassifies retained pending work"

        let! _ =
            checkPage
                { request with
                    State = Some(ReminderStateSelection.State ReminderState.Pending)
                    Kind = None
                    DeadlineOutcome = None
                    Due = Some ReminderDue.Today
                }
                [ 703, Some ReminderDue.Today ]

        let! afterPassage = stored ()

        Expect.equal
            afterPassage
            beforePassage
            "Read-time reclassification writes neither reminder state nor ledger activity"

        let! closed =
            execute
                (fixture)
                (owner)
                (708)
                (reference)
                (1L)
                "case.close"
                (CaseTransitionInputs.closed)

        accepted closed |> ignore
        let inactive = pendingExpected |> List.map (fun (operation, _) -> operation, None)
        let! hidden = checkPage request []
        Expect.isNone hidden.NextCursor "Inactive work does not leak through pagination"

        let! _ =
            checkPage
                { request with
                    IncludeInactive = Some true
                }
                inactive

        let! _ =
            checkPage
                { request with
                    Target = None
                    IncludeInactive = Some true
                }
                inactive

        let! _ =
            checkPage
                { request with
                    IncludeInactive = Some true
                    State = Some(ReminderStateSelection.State ReminderState.Completed)
                    Kind = None
                    DeadlineOutcome = None
                    Due = Some ReminderDue.Overdue
                }
                [ 704, None ]

        let! closedItem = single 702
        Expect.isFalse closedItem.Active "Closed single read clearly marks retained work inactive"
        Expect.isNone closedItem.Timing "Closed pending work has no actionable timing"

        let! reopened =
            execute
                (fixture)
                (owner)
                (709)
                (reference)
                (2L)
                "case.reopen"
                (CaseTransitionInputs.reopened)

        accepted reopened |> ignore
        let! reopenedItem = single 702
        Expect.isTrue reopenedItem.Active "Reopening reactivates retained pending work"

        Expect.equal
            reopenedItem.Timing
            (Some ReminderDue.Overdue)
            "Reopened work is classified against the current date"

        Expect.equal
            (Reminder.due reopenedItem.Reminder)
            (Reminder.due yesterday.Reminder)
            "Reopening retains the authored due date"

        let! voided =
            execute
                (fixture)
                (owner)
                (710)
                (reference)
                (3L)
                "case.void"
                (Map.ofList
                    [
                        TaskInputId.Target InputTarget.Reason,
                        ClaimGrind.Application.Contracts.SubmissionValue.Text(
                            "Timing lifecycle check"
                        )
                    ])

        accepted voided |> ignore

        let! _ =
            checkPage
                { request with
                    IncludeInactive = Some true
                }
                inactive

        let! voidedItem = single 702
        Expect.isFalse voidedItem.Active "Voided single read marks retained work inactive"
        Expect.isNone voidedItem.Timing "Voided pending work has no actionable timing"

        let! reinstated =
            execute
                (fixture)
                (owner)
                (711)
                (reference)
                (4L)
                "case.reinstate"
                (Map.ofList
                    [
                        TaskInputId.Target InputTarget.Reason,
                        ClaimGrind.Application.Contracts.SubmissionValue.Text(
                            "Restore timing lifecycle check"
                        )
                    ])

        accepted reinstated |> ignore
        let! reinstatedItem = single 702
        Expect.isTrue reinstatedItem.Active "Reinstatement reactivates work"

        Expect.equal
            reinstatedItem.Timing
            (Some ReminderDue.Overdue)
            "Reinstatement uses retained dates and current basis"
    }

let internal lifecycleAndErasure fixture =
    task {
        let! owner = caseWorker fixture

        let! stewardship =
            grant
                owner
                (id fixture 19)
                fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople stewardship

        let facts =
            DomainInputs.registrationWith
                [ BusinessField.IncidentDescription, "Erase incident narrative" ]
                registration

        let! opened =
            execute
                (fixture)
                (owner)
                (20)
                ("WORK-LIFECYCLE")
                (0L)
                "case.open"
                (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values (facts)))

        let caseId = accepted opened |> caseReceipt |> _.CaseId
        let target = CaseSelector.Id caseId

        let! work =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "work.update"
                    (id fixture 21)
                    (ClaimGrind.Application.Contracts.OperationBinding.Work((target), (0L)))
                    (ClaimGrind.TestSupport.Submissions.work (
                        {
                            Responsible =
                                WorkValue.Set(ActorId.format (CaseFixtures.actorId (id fixture 1)))
                            Summary = WorkValue.Set "Erase handling summary"
                        }
                    )))
                token

        accepted work |> ignore

        let add operation text =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.create"
                    (id fixture operation)
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder((target), None))
                    (ClaimGrind.TestSupport.Submissions.reminderPlan (text) ("2027-12-31")))
                token

        for operation, text in
            [
                22, "Erase pending action"
                23, "Erase completed action"
                24, "Erase cancelled action"
            ] do
            let! reply = add operation text
            accepted reply |> ignore

        for operation, taskName, selected in
            [ 25, "reminder.complete", 23; 26, "reminder.cancel", 24 ] do
            let! reply =
                ApprovedService.executeSubmission
                    owner
                    (Submissions.createRaw
                        taskName
                        (id fixture operation)
                        (OperationBinding.Reminder(target, Some(id fixture selected, 1L)))
                        Map.empty)
                    token

            accepted reply |> ignore

        let! closed =
            execute
                (fixture)
                (owner)
                (27)
                ("WORK-LIFECYCLE")
                (1L)
                "case.close"
                (CaseTransitionInputs.closed)

        accepted closed |> ignore

        let! summary =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "work.update"
                    (id fixture 28)
                    (ClaimGrind.Application.Contracts.OperationBinding.Work((target), (1L)))
                    (ClaimGrind.TestSupport.Submissions.work (
                        {
                            Responsible = WorkValue.Keep
                            Summary = WorkValue.Set "Closed handling summary"
                        }
                    )))
                token

        accepted summary |> ignore
        let! refused = add 29 "Closed cannot plan"

        Expect.isFalse
            (match refused.Outcome with
             | ExecuteResult.Accepted _ -> true
             | _ -> false)
            "Closed parent rejects creation"

        let! inactive = get owner caseId

        Expect.equal
            (read inactive).Work.NextReminderTiming
            NextReminderTiming.Inactive
            "Closed work inactive"

        Expect.equal
            (read inactive).Work.PendingReminders
            1L
            "Closing did not complete pending work"

        let! reopened =
            execute
                (fixture)
                (owner)
                (30)
                ("WORK-LIFECYCLE")
                (2L)
                "case.reopen"
                (CaseTransitionInputs.reopened)

        accepted reopened |> ignore
        let! active = get owner caseId

        Expect.equal
            ((read active).Work.NextReminderDate |> Option.map CalendarDate.format)
            (Some "2027-12-31")
            "Reactivation retains exact date"

        let! compound =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.completeAndPlanNext"
                    (id fixture 31)
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                        (target),
                        Some((id fixture 22), (1L))
                    ))
                    (ClaimGrind.TestSupport.Submissions.reminderPlan
                        ("Erase replacement action")
                        ("2028-01-01")))
                token

        let compoundReceipt = accepted compound

        let! replayed =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.completeAndPlanNext"
                    (id fixture 31)
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                        (target),
                        Some((id fixture 22), (1L))
                    ))
                    (ClaimGrind.TestSupport.Submissions.reminderPlan
                        ("Erase replacement action")
                        ("2028-01-01")))
                token

        expectReceipt
            (replayReceipt replayed)
            compoundReceipt
            "Compound replay preserves both effects and identity"

        let! voided =
            execute
                (fixture)
                (owner)
                (32)
                ("WORK-LIFECYCLE")
                (3L)
                "case.void"
                (Map.ofList
                    [
                        TaskInputId.Target InputTarget.Reason,
                        ClaimGrind.Application.Contracts.SubmissionValue.Text(
                            "Synthetic entry error"
                        )
                    ])

        accepted voided |> ignore

        let! blocked =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.complete"
                    (id fixture 33)
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                        (target),
                        Some((id fixture 31), (1L))
                    ))
                    (Map.empty))
                token

        Expect.isFalse
            (match blocked.Outcome with
             | ExecuteResult.Accepted _ -> true
             | _ -> false)
            "Voided rejects ordinary reminders"

        let! restored =
            execute
                (fixture)
                (owner)
                (34)
                ("WORK-LIFECYCLE")
                (4L)
                "case.reinstate"
                (Map.ofList
                    [
                        TaskInputId.Target InputTarget.Reason,
                        ClaimGrind.Application.Contracts.SubmissionValue.Text(
                            "Synthetic correction"
                        )
                    ])

        accepted restored |> ignore

        let! erased =
            execute (fixture) (owner) (35) ("WORK-LIFECYCLE") (5L) "case.erase" (Map.empty)

        accepted erased |> ignore
        let! current = get owner caseId
        Expect.equal (read current).Snapshot.State CaseState.Erased "Erased parent masks content"
        Expect.isNone (read current).Work.Summary "No current summary"
        Expect.isNone (read current).Work.NextReminderDate "No current due payload"

        let! stored =
            fixture.Store.Read
                {
                    Requester = ignore
                    CancellationToken = token
                    Work =
                        fun tx ->
                            task {
                                let! work = WorkReads.findWork tx caseId

                                let! a =
                                    ReminderReads.findReminder
                                        tx
                                        (ReminderId.create (id fixture 22) |> Option.get)

                                let! b =
                                    ReminderReads.findReminder
                                        tx
                                        (ReminderId.create (id fixture 23) |> Option.get)

                                let! c =
                                    ReminderReads.findReminder
                                        tx
                                        (ReminderId.create (id fixture 24) |> Option.get)

                                let! d =
                                    ReminderReads.findReminder
                                        tx
                                        (ReminderId.create (id fixture 31) |> Option.get)

                                let entries = ResizeArray<StoredEffect>()

                                for operation in
                                    [ 20; 21; 22; 23; 24; 25; 26; 27; 28; 30; 31; 32; 34; 35 ] do
                                    let! entry =
                                        LedgerReads.findOperation
                                            tx
                                            (OperationId.create (id fixture operation) |> Option.get)

                                    entries.AddRange(StoredEffect.ofOperation (Option.get entry))

                                return work, [ a; b; c; d ], List.ofSeq entries
                            }
                }

        let work, reminders, entries =
            match stored with
            | Ok value -> value
            | Error other -> failtestf "Erasure storage observation: %A" other

        Expect.isNone (Option.get work).Snapshot "Work tombstone"
        Expect.isEmpty (Option.get work).SnapshotBytes "No work bytes"

        for reminder in reminders do
            let reminder = Option.get reminder
            Expect.isNone reminder.Snapshot "Reminder tombstone reserves ID"
            Expect.isEmpty reminder.SnapshotBytes "No reminder bytes"

        for entry in entries do
            Expect.isTrue
                (entry.Operation.Root.Structure.Compartments
                 |> List.forall (Compartment.content >> Option.isNone))
                "All related private bytes and nonces are erased together"
    }

let internal partialUpdatesAndPaymentPeople fixture =
    task {
        let! owner = caseWorker fixture

        let! opened =
            execute
                (fixture)
                (owner)
                (40)
                ("PARTIAL-FACTS")
                (0L)
                "case.open"
                (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values (registration)))

        let caseId = accepted opened |> caseReceipt |> _.CaseId

        let partial: RegistrationUpdateInput =
            (RegistrationUpdateInput.create
                [ BusinessField.PolicyNumber, Some "Only selected claimant" ]
             |> Result.defaultWith failtest)

        let! edited =
            execute
                (fixture)
                (owner)
                (41)
                ("PARTIAL-FACTS")
                (1L)
                "case.amendRegistration"
                (ClaimGrind.TestSupport.Submissions.updates (
                    RegistrationUpdateInput.values (partial)
                ))

        let fields = disclosedFields (accepted edited)

        Expect.equal
            (Identifier.format (Registration.policyNumber fields.Registration |> Option.get))
            "Only selected claimant"
            "One asserted fact"

        let! stale =
            execute
                (fixture)
                (owner)
                (42)
                ("PARTIAL-FACTS")
                (1L)
                "case.amendRegistration"
                (ClaimGrind.TestSupport.Submissions.updates (
                    RegistrationUpdateInput.values (
                        (RegistrationUpdateInput.replace
                            [ BusinessField.PolicyNumber, Some "Stale edit" ]
                            (partial)
                         |> Result.defaultWith failtest)
                    )
                ))

        match stale.Outcome with
        | ExecuteResult.Rejected(Refusal.RevisionConflict conflict) ->
            Expect.equal (Revision.value conflict.ActualRevision) 2L "No automatic partial rebase"
            Expect.isSome conflict.Changes "The authorized snapshot supplies conflict history"
        | other -> failtestf "Expected revision conflict, got %A" other

        let! decided =
            execute
                (fixture)
                (owner)
                (43)
                ("PARTIAL-FACTS")
                (2L)
                "case.decide"
                (ClaimGrind.TestSupport.Submissions.fields (
                    DecisionInput.values (DomainInputs.decision)
                ))

        accepted decided |> ignore

        let! paid =
            execute
                (fixture)
                (owner)
                (44)
                ("PARTIAL-FACTS")
                (3L)
                "case.recordPayment"
                (ClaimGrind.TestSupport.Submissions.fields (
                    PaymentInput.values (DomainInputs.payment)
                ))

        accepted paid |> ignore

        let correction =
            Map.ofList
                [


                    Submissions.field BusinessField.PayableAmount, SubmissionValue.Text "800.00"
                    Submissions.field BusinessField.PayableCurrency, SubmissionValue.Text "EUR"
                ]

        let! revoked =
            grant
                owner
                (id fixture 46)
                fixture.Owner
                {
                    Role = Role.PaymentRecorder
                    Scope = GrantTarget.Installation
                }
                false

        acceptedPeople revoked

        let! denied =
            execute
                (fixture)
                (owner)
                (47)
                ("PARTIAL-FACTS")
                (4L)
                "case.removePayment"
                (Map.ofList
                    [
                        TaskInputId.Target InputTarget.PaymentId,
                        ClaimGrind.Application.Contracts.SubmissionValue.Text(
                            ((id fixture 44)).ToString("D")
                        )
                    ])

        Expect.equal
            denied.Outcome
            (ExecuteResult.Rejected(
                Refusal.Access(AccessRefusal.NotAuthorized Capability.RecordPayment)
            ))
            "Entry removal requires payment people"

        let! granted =
            grant
                owner
                (id fixture 48)
                fixture.Owner
                {
                    Role = Role.PaymentRecorder
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople granted
        let! updated = execute fixture owner 49 "PARTIAL-FACTS" 4L "case.correct" correction
        accepted updated |> ignore

        let! futureDecision =
            execute
                fixture
                owner
                50
                "PARTIAL-FACTS"
                5L
                "case.correct"
                (Map.ofList
                    [


                        Submissions.field BusinessField.PaymentDecisionDate,
                        SubmissionValue.Text "9999-12-31"
                    ])

        match futureDecision.Outcome with
        | ExecuteResult.Rejected(Refusal.InvalidInput issues) ->
            let issue = InputIssues.head issues

            Expect.equal
                (issue.Target, issue.Violation)
                (InputTarget.Field BusinessField.PaymentDecisionDate, Violation.FutureDate)
                "The recorded business date still bounds a corrected decision date"
        | other -> failtestf "Expected future date refusal: %A" other

        let! retained = get owner caseId

        Expect.equal
            (read retained).Snapshot.Revision
            (CaseFixtures.revision 5L)
            "A refused future date cannot create a revision or silently rebase"
    }

let internal finiteDateRange fixture =
    task {
        let! owner = caseWorker fixture

        for number, reference in [ 600, "DATE-MIN"; 601, "DATE-MAX-A"; 602, "DATE-MAX-B" ] do
            let! opened =
                execute
                    (fixture)
                    (owner)
                    (number)
                    (reference)
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    ))

            accepted opened |> ignore

        for number, reference, due in
            [
                610, "DATE-MIN", "0001-01-01"
                611, "DATE-MIN", "9999-12-31"
                612, "DATE-MIN", "9999-12-31"
                613, "DATE-MAX-A", "9999-12-31"
                614, "DATE-MAX-B", "9999-12-31"
            ] do
            let! planned =
                ApprovedService.executeSubmission
                    owner
                    ((ClaimGrind.TestSupport.Submissions.createRaw)
                        "reminder.create"
                        (id fixture number)
                        (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                            ((caseTarget fixture reference)),
                            None
                        ))
                        (ClaimGrind.TestSupport.Submissions.reminderPlan
                            ("Finite Gregorian date")
                            (due)))
                    token

            accepted planned |> ignore

        let request: ReminderListRequest =
            {
                Traversal = None
                Target = Some((caseTarget fixture "DATE-MIN"))
                State = Some(ReminderStateSelection.State ReminderState.Pending)
                Kind = None
                DeadlineOutcome = None
                Due = None
                Assignment = None
                Text = None
                AfterCursor = None
                Limit = 1
                View = None
                IncludeInactive = None
            }

        let mutable cursor = None
        let dates = ResizeArray<string>()

        for _ in 1..3 do
            let! response = Service.reminders owner { request with AfterCursor = cursor } token
            let page = read response
            Expect.equal page.Items.Length 1 "Exactly one bounded item per extreme-date page"
            dates.Add(Reminder.due page.Items.Head.Reminder |> CalendarDate.format)
            cursor <- page.NextCursor

        Expect.equal
            (List.ofSeq dates)
            [ "0001-01-01"; "9999-12-31"; "9999-12-31" ]
            "Finite dates survive both writes and continuation parameters"

        Expect.isNone cursor "All independently seeded reminders discovered"
        let mutable caseCursor = None
        let references = ResizeArray<string>()

        for _ in 1..3 do
            let! response =
                Service.list
                    owner
                    {
                        Traversal = None
                        Page = { AfterCursor = caseCursor; Limit = 1 }
                        Filter =
                            { CaseListFilter.empty with
                                Order = Some CaseListOrder.NextReminder
                            }
                    }
                    token

            let page = read response
            Expect.equal page.Items.Length 1 "Follow-up pages preserve exact finite boundaries"
            references.Add(caseAlias fixture page.Items.Head.CaseId)
            caseCursor <- page.NextCursor

        Expect.equal
            (List.ofSeq references)
            ("DATE-MIN"
             :: ([ "DATE-MAX-A"; "DATE-MAX-B" ] |> List.sortBy (issuedCaseReference fixture)))
            "No infinity conflation in derived case keysets"

        Expect.isNone caseCursor "No duplicate case at maximum date"
    }

let internal pairedPage fixture =
    task {
        let! owner = caseWorker fixture

        for operation, reference in [ 1100, "PAGE-A"; 1101, "PAGE-B"; 1102, "PAGE-C" ] do
            let! opened =
                execute
                    (fixture)
                    (owner)
                    (operation)
                    (reference)
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    ))

            accepted opened |> ignore

        let parents =
            [ "PAGE-A"; "PAGE-B"; "PAGE-C" ] |> List.sortBy (issuedCaseReference fixture)

        let featured = caseTarget fixture parents.Head

        let! updated =
            ApprovedService.executeSubmission
                owner
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "work.update"
                    (id fixture 1103)
                    (ClaimGrind.Application.Contracts.OperationBinding.Work(((featured)), (0L)))
                    (ClaimGrind.TestSupport.Submissions.work (
                        {
                            Summary = WorkValue.Set "Page-owned summary\nالعربية"
                            Responsible =
                                WorkValue.Set(ActorId.format (CaseFixtures.actorId (id fixture 1)))
                        }
                    )))
                token

        accepted updated |> ignore

        for operation in 1110..1119 do
            let action =
                if operation = 1110 then
                    "First pending action"
                else
                    "Later pending action"

            let due = if operation = 1110 then "0001-01-01" else "9999-12-31"

            let submission =
                Submissions.createRaw
                    "reminder.create"
                    (id fixture operation)
                    (OperationBinding.Reminder((featured), None))
                    (Submissions.reminderPlan action due)

            let! created = ApprovedService.executeSubmission owner submission token

            accepted created |> ignore

        for order in [ CaseListOrder.Reference; CaseListOrder.Received ] do
            let request =
                {
                    Traversal = None
                    CaseListRequest.Page = { AfterCursor = None; Limit = 2 }
                    Filter =
                        { CaseListFilter.empty with
                            Order = Some order
                        }
                }

            let! response = Service.list owner request token
            let page = read response

            Expect.equal
                (page.Items |> List.map (fun row -> caseAlias fixture row.CaseId))
                (List.take 2 parents)
                "The parent limit applies before reminder fan-out"

            Expect.isSome page.NextCursor "The third parent supplies a continuation"
            let first = page.Items.Head

            let! detail =
                Service.get
                    owner
                    {
                        Target = CaseSelector.Id first.CaseId
                    }
                    token

            let detail = read detail
            let work = detail.Work

            Expect.equal
                first.Revision
                Revision.first
                "A work page retains the independent fact revision"

            Expect.equal
                work.Revision
                Revision.first
                "The detail retains its independent work revision"

            Expect.equal
                (work.Summary |> Option.map HandlingSummary.format)
                (Some "Page-owned summary\nالعربية")
                "The selected work owner supplies exact text"

            Expect.equal
                (first.PendingReminders, work.OverdueReminders)
                (10L, 1L)
                "Reminder counts have reminder units"

            Expect.equal
                (first.NextReminder |> Option.map (fun next -> ReminderAction.format next.Action))
                (Some "First pending action")
                "The minimum pending date supplies the next reminder"

            Expect.equal
                (first.NextReminder |> Option.map (fun next -> CalendarDate.format next.Due))
                (Some "0001-01-01")
                "The derived date is preserved at the Gregorian boundary"

            Expect.equal
                (first.Responsible
                 |> Option.map (fun account ->
                     account.ActorId, (account.Availability = ActorAvailability.Available)))
                (Some(CaseFixtures.actorId (id fixture 1), true))
                "Assignment labels retain the case-scoped availability check"

            let empty = page.Items[1]

            Expect.equal
                (empty.NextReminder, empty.Responsible, empty.PendingReminders)
                (None, None, 0L)
                "The next parent has no invented work values"

            let! continued =
                Service.list
                    owner
                    { request with
                        Page =
                            { request.Page with
                                AfterCursor = page.NextCursor
                            }
                    }
                    token

            let continued = read continued

            Expect.equal
                (continued.Items |> List.map (fun row -> caseAlias fixture row.CaseId))
                [ parents[2] ]
                "Continuation visits the remaining parent exactly once"

            Expect.isNone continued.NextCursor "All three parents have been visited"
    }
