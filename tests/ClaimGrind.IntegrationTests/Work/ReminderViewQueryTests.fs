module ClaimGrind.IntegrationTests.ReminderViewQueryTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.WorklistFixtures

let private read =
    function
    | Outcome.Succeeded value -> value
    | other -> failtestf "Reminder view read failed: %A" other

let private execute fixture input =
    task {
        let! pg = Service.executeSubmission fixture.Service input token
        accepted pg |> ignore
    }

let private request view : ReminderListRequest =
    {
        ConsistentSnapshot = None
        View = view
        Target = None
        State = None
        Kind = None
        DeadlineOutcome = None
        Due = None
        Assignment = None
        Text = None
        AfterCursor = None
        Limit = 1
        IncludeInactive = None
    }

let private page fixture request =
    task {
        let! pg = Service.reminders fixture.Service request token
        let pg = read pg
        return pg
    }

let private walk fixture request expected =
    task {
        let mutable cursor = None
        let mutable remaining = expected
        let mutable finished = false

        while not finished do
            let! result = page fixture { request with AfterCursor = cursor }
            let visible = remaining |> List.truncate request.Limit

            Expect.equal
                (result.Items
                 |> List.map (fun item -> Reminder.id item.Reminder |> ReminderId.value))
                visible
                "Independent reminder identities and order survive paging"

            remaining <- remaining |> List.skip visible.Length

            Expect.equal
                result.NextCursor.IsSome
                (not remaining.IsEmpty)
                "Continuation exists only for remaining matching work"

            cursor <- result.NextCursor
            finished <- cursor.IsNone
    }

let private qualify fixture =
    task {
        let! context = Service.context fixture.Service () token

        let context =
            match (read context).Requester with
            | RequesterState.Active active -> active
            | state -> failtestf "Fixture requires an active requester: %A" state

        for number, reference, offset, action in
            [
                6601, "work-01", -1, "Past action"
                6602, "work-01", 0, "Today action"
                6603, "work-01", 1, "Future action"
                6604, "mix-04", 0, "Completed action"
                6605, "Work-11", 0, "Cancelled action"
                6606, "mix-04", 0, "Retained pending"
            ] do
            do!
                execute
                    fixture
                    ((ClaimGrind.TestSupport.Submissions.createRaw)
                        "reminder.create"
                        (id fixture.Database.Fixture number)
                        (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                            ((caseTarget fixture.Database.Fixture reference)),
                            None
                        ))
                        (ClaimGrind.TestSupport.Submissions.reminderPlan
                            (action)
                            (context.Runtime.Basis.BusinessDate.AddDays(offset)
                             |> CalendarDate.ofDate
                             |> CalendarDate.format)))

        do!
            execute
                fixture
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "work.update"
                    (id fixture.Database.Fixture 6607)
                    (ClaimGrind.Application.Contracts.OperationBinding.Work(
                        ((caseTarget fixture.Database.Fixture "work-01")),
                        (0L)
                    ))
                    (ClaimGrind.TestSupport.Submissions.work (
                        {
                            Responsible = WorkValue.Set(ActorId.format context.ActorId)
                            Summary = WorkValue.Keep
                        }
                    )))

        do!
            execute
                fixture
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.complete"
                    (id fixture.Database.Fixture 6608)
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                        ((caseTarget fixture.Database.Fixture "mix-04")),
                        Some((id fixture.Database.Fixture 6604), (1L))
                    ))
                    (Map.empty))

        do!
            execute
                fixture
                (((StoreFixtures.request
                    (fixture.Database.Fixture)
                    (6609)
                    ("mix-04")
                    (3L)
                    "case.close"
                    (CaseTransitionInputs.closed))))

        do!
            execute
                fixture
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "reminder.cancel"
                    (id fixture.Database.Fixture 6610)
                    (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                        ((caseTarget fixture.Database.Fixture "Work-11")),
                        Some((id fixture.Database.Fixture 6605), (1L))
                    ))
                    (Map.empty))

        do!
            execute
                fixture
                (((StoreFixtures.request
                    (fixture.Database.Fixture)
                    (6611)
                    ("Work-11")
                    (2L)
                    "case.void"
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.Reason,
                            ClaimGrind.Application.Contracts.SubmissionValue.Text(
                                "Incorrect duplicate"
                            )
                        ]))))

        for view, expected in
            [
                ReminderView.Pending,
                [
                    id fixture.Database.Fixture 6601
                    id fixture.Database.Fixture 6602
                    id fixture.Database.Fixture 6603
                ]
                ReminderView.Mine,
                [
                    id fixture.Database.Fixture 6601
                    id fixture.Database.Fixture 6602
                    id fixture.Database.Fixture 6603
                ]
                ReminderView.Overdue, [ id fixture.Database.Fixture 6601 ]
                ReminderView.Today, [ id fixture.Database.Fixture 6602 ]
                ReminderView.Upcoming, [ id fixture.Database.Fixture 6603 ]
                ReminderView.Completed, [ id fixture.Database.Fixture 6604 ]
                ReminderView.Cancelled, [ id fixture.Database.Fixture 6605 ]
            ] do
            do! walk fixture (request (Some view)) expected

        do!
            walk
                fixture
                (request None)
                [
                    id fixture.Database.Fixture 6601
                    id fixture.Database.Fixture 6602
                    id fixture.Database.Fixture 6603
                ]

        do!
            walk
                fixture
                { request None with
                    IncludeInactive = Some true
                }
                [
                    id fixture.Database.Fixture 6601
                    id fixture.Database.Fixture 6602
                    id fixture.Database.Fixture 6606
                    id fixture.Database.Fixture 6603
                ]

        do!
            walk
                fixture
                { request (Some ReminderView.Pending) with
                    IncludeInactive = Some true
                }
                [
                    id fixture.Database.Fixture 6601
                    id fixture.Database.Fixture 6602
                    id fixture.Database.Fixture 6603
                ]

        do!
            walk
                fixture
                { request (Some ReminderView.Completed) with
                    IncludeInactive = Some false
                }
                []

        do!
            walk
                fixture
                { request (Some ReminderView.Completed) with
                    State = Some(ReminderStateSelection.State ReminderState.Pending)
                }
                []

        do!
            walk
                fixture
                { request (Some ReminderView.Mine) with
                    Assignment = Some CaseAssignment.Unassigned
                }
                []

        do!
            walk
                fixture
                { request (Some ReminderView.Upcoming) with
                    Due = Some ReminderDue.Today
                }
                []

        do!
            walk
                fixture
                { request (Some ReminderView.Upcoming) with
                    Text = Some "Future"
                }
                [ id fixture.Database.Fixture 6603 ]

        let! first = page fixture (request (Some ReminderView.Pending))
        Expect.isSome first.NextCursor "The view continuation test has a real cursor"

        for changed in
            [
                request (Some ReminderView.Today)
                { request (Some ReminderView.Pending) with
                    State = Some(ReminderStateSelection.State ReminderState.Pending)
                }
                { request (Some ReminderView.Pending) with
                    IncludeInactive = Some false
                }
            ] do
            let service = fixture.Service

            let! result =
                Service.reminders
                    service
                    { changed with
                        AfterCursor = first.NextCursor
                    }
                    token

            Expect.equal
                result
                (Outcome.Rejected Refusal.InvalidCursor)
                "A continuation is bound to view and every explicit filter"
    }

[<Tests>]
let tests =
    testCaseAsync
        "reminder views preserve defaults, explicit intersections and cursor binding in the PostgreSQL adapter"
        (run qualify)
