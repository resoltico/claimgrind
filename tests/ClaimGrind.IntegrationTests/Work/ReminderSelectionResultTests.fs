module ClaimGrind.IntegrationTests.ReminderSelectionResultTests

open System
open System.IO
open System.Text
open Microsoft.VisualBasic.FileIO
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.Json
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let private token = Threading.CancellationToken.None

let private read =
    function
    | Outcome.Succeeded value -> value
    | other -> failtestf "Expected authorized reminder results: %A" other

let private required result =
    Result.defaultWith (string >> failtest) result

let private wire text =
    Codec.decode
        Limits.MaximumRequestBytes
        Api.reminders.Input
        (Encoding.UTF8.GetBytes(text: string))
    |> required

let private rows (page: ReminderPage) =
    page.Items
    |> List.map (fun row ->
        ReminderId.value (Reminder.id row.Reminder),
        ReminderState.token (Reminder.state row.Reminder))

let private csvRows bytes =
    use text = new StringReader(Encoding.UTF8.GetString(bytes: byte array))
    use parser = new TextFieldParser(text)
    parser.SetDelimiters [| "," |]
    parser.HasFieldsEnclosedInQuotes <- true
    let headers = parser.ReadFields() |> nonNull |> Array.toList
    let result = ResizeArray<_>()

    while not parser.EndOfData do
        result.Add(List.zip headers (parser.ReadFields() |> nonNull |> Array.toList) |> Map.ofList)

    List.ofSeq result

let private run action =
    async {
        let principal =
            PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri "synthetic-human"
            |> required

        let! database = PostgresFixture.createFor principal |> Async.AwaitTask

        try
            let fixture = database.Fixture
            let! service = caseWorker fixture |> Async.AwaitTask

            let! steward =
                grant
                    service
                    (id fixture 3)
                    fixture.Owner
                    {
                        Role = Role.DataSteward
                        Scope = GrantTarget.Installation
                    }
                    true
                |> Async.AwaitTask

            acceptedPeople steward

            let execute number taskName binding values =
                task {
                    let! result =
                        Service.executeSubmission
                            service
                            (Submissions.create taskName (id fixture number) binding values)
                            token

                    accepted result |> ignore
                }

            for number, reference in [ 10, "STATE-OPEN"; 11, "STATE-CLOSED"; 12, "STATE-VOID" ] do
                let! reply =
                    Service.executeSubmission
                        service
                        (request
                            fixture
                            number
                            reference
                            0L
                            "case.open"
                            (Submissions.fields (RegistrationInput.values registration)))
                        token
                    |> Async.AwaitTask

                accepted reply |> ignore

            for number, reference, due in
                [
                    101, "STATE-OPEN", "2026-01-01"
                    102, "STATE-OPEN", "2026-01-02"
                    103, "STATE-OPEN", "2026-01-03"
                    104, "STATE-CLOSED", "2026-01-04"
                    105, "STATE-VOID", "2026-01-05"
                ] do
                do!
                    execute
                        number
                        "reminder.create"
                        (Binding.ReminderNew((caseTarget fixture reference)))
                        (Submissions.reminderPlan (sprintf "Literal reminder %d" number) due)
                    |> Async.AwaitTask

            for number, target, reminder, taskName in
                [
                    202, "STATE-OPEN", 102, "reminder.complete"
                    203, "STATE-OPEN", 103, "reminder.cancel"
                    204, "STATE-CLOSED", 104, "reminder.complete"
                    205, "STATE-VOID", 105, "reminder.complete"
                ] do
                do!
                    execute
                        number
                        taskName
                        (Binding.Reminder(
                            (caseTarget fixture target),
                            ReminderId.create (id fixture reminder) |> Option.get,
                            Revision.first
                        ))
                        Map.empty
                    |> Async.AwaitTask

            do!
                execute
                    301
                    "case.close"
                    (Binding.Case((caseTarget fixture "STATE-CLOSED"), Revision.first))
                    CaseTransitionInputs.closed
                |> Async.AwaitTask

            do!
                execute
                    302
                    "case.void"
                    (Binding.Case((caseTarget fixture "STATE-VOID"), Revision.first))
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.Reason,
                            SubmissionValue.Text "Synthetic duplicate"
                        ])
                |> Async.AwaitTask

            do! action database service |> Async.AwaitTask
        finally
            database.Fixture.Dispose()
    }

let private expectRows (database: PostgresFixture.Database) expected page =
    Expect.equal
        (rows page)
        (expected |> List.map (fun (number, state) -> id database.Fixture number, state))
        "Literal accepted reminder identities and stored states"

let private coreLink (database: PostgresFixture.Database) service =
    task {
        let query =
            match Link.remindersForCase (caseTarget database.Fixture "STATE-OPEN") with
            | Link.ReminderList request -> request
            | _ -> failtest "Reminder list link required"

        let! actual = Service.reminders service query token
        expectRows database [ 101, "PENDING"; 102, "COMPLETED"; 103, "CANCELLED" ] (read actual)

        let! omitted =
            Service.reminders
                service
                { query with
                    State = None
                    View = None
                    IncludeInactive = None
                }
                token

        expectRows database [ 101, "PENDING" ] (read omitted)
    }

let private pagingAndRights (database: PostgresFixture.Database) service =
    task {
        let query =
            wire (
                """{"target":{"kind":"ID","caseId":"<case>"},"state":"ANY","includeInactive":true,"limit":1}"""
                    .Replace("<case>", (id database.Fixture 10).ToString("D"))
            )

        let! first = Service.reminders service query token
        let first = read first
        expectRows database [ 101, "PENDING" ] first
        Expect.isSome first.NextCursor "Other states remain on later pages"

        let! second =
            Service.reminders
                service
                { query with
                    AfterCursor = first.NextCursor
                }
                token

        let second = read second
        expectRows database [ 102, "COMPLETED" ] second
        Expect.isSome second.NextCursor "Cancelled row remains"

        let! third =
            Service.reminders
                service
                { query with
                    AfterCursor = second.NextCursor
                }
                token

        let third = read third
        expectRows database [ 103, "CANCELLED" ] third
        Expect.isNone third.NextCursor "Exactly three selected rows"

        let! invalid =
            Service.reminders
                service
                { query with
                    AfterCursor = first.NextCursor
                    IncludeInactive = Some false
                }
                token

        Expect.equal
            invalid
            (Outcome.Rejected Refusal.InvalidCursor)
            "Explicit false cannot reuse a true-bound cursor"

        let! counts = Service.workViews service WorkViewsRequest.overview token

        let counts =
            (read counts).ReminderViews
            |> List.map (fun value -> value.View, value.Count)
            |> Map.ofList

        Expect.equal
            counts[ReminderView.Pending]
            1L
            "Default pending view counts only the pending row"

        Expect.equal
            counts[ReminderView.Completed]
            3L
            "Completed view includes independently inactive parents by default"

        Expect.equal counts[ReminderView.Cancelled] 1L "Cancelled view remains independent of ANY"

        let scoped =
            PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri "scoped-reminder-reader"
            |> required

        let values =
            Map.fold
                (fun result key value -> Map.add key value result)
                (Submissions.principal scoped)
                (Submissions.profile
                    {
                        DisplayName = "Scoped reader"
                        DigestEmail = None
                        Contact = None
                    })

        let! registered =
            Service.executeSubmission
                service
                (Submissions.create
                    "people.register"
                    (id database.Fixture 401)
                    (Binding.PeopleNew Revision.zero)
                    values)
                token

        acceptedPeople registered

        let! granted =
            grant
                service
                (id database.Fixture 402)
                scoped
                {
                    Role = Role.CaseReader
                    Scope =
                        GrantTarget.caseId (CaseId.create (id database.Fixture 10) |> Option.get)
                }
                true

        acceptedPeople granted

        let! scopedRows =
            Service.reminders
                (core database.Fixture scoped)
                (wire """{"state":"ANY","includeInactive":true,"limit":50}""")
                token

        expectRows database [ 101, "PENDING"; 102, "COMPLETED"; 103, "CANCELLED" ] (read scopedRows)

        let reminderCounts request author =
            Service.workViews
                author
                { WorkViewsRequest.overview with
                    Reminders = Some request
                }
                token

        let scopedService = core database.Fixture scoped
        let target = caseTarget database.Fixture "STATE-OPEN"

        let selected =
            { ReminderListRequest.empty with
                Target = Some target
                View = Some ReminderView.Completed
                State = Some ReminderStateSelection.Any
                Text = Some "Literal reminder 101"
            }

        let! filtered = reminderCounts selected scopedService
        let filtered = read filtered
        Expect.isEmpty filtered.CaseViews "A reminder-only request omits case totals"

        let! unsearched = reminderCounts { selected with Text = None } scopedService
        let unsearched = read unsearched

        Expect.equal
            filtered.ReminderViews
            unsearched.ReminderViews
            "Counts are the view's own, the same with and without the search text"

        let counts =
            filtered.ReminderViews
            |> List.map (fun item -> item.View, item.Count)
            |> Map.ofList

        Expect.equal counts[ReminderView.Pending] 1L "A different tab retains the target"

        Expect.equal
            counts[ReminderView.Completed]
            1L
            "The selected tab counts the completed reminder the search text would exclude"

        let caseFilter =
            { CaseListFilter.empty with
                Text = Some "no case holds this search text"
            }

        let! searchedCases =
            Service.workViews
                scopedService
                { WorkViewsRequest.overview with
                    Cases = Some caseFilter
                }
                token

        let! allCases =
            Service.workViews
                scopedService
                { WorkViewsRequest.overview with
                    Cases = Some { caseFilter with Text = None }
                }
                token

        let searchedCases = (read searchedCases).CaseViews
        Expect.equal searchedCases (read allCases).CaseViews "Case counts ignore the search text"

        Expect.isTrue
            (searchedCases |> List.exists (fun item -> item.Count > 0L))
            "A case view counts cases the search text matches none of"

        let hidden =
            { selected with
                Target = Some(caseTarget database.Fixture "STATE-CLOSED")
            }

        let! hiddenCounts = reminderCounts hidden scopedService
        let! hiddenList = Service.reminders scopedService hidden token
        let unavailable = Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable)
        Expect.equal hiddenCounts unavailable "Scoped counts do not disclose an unreadable target"
        Expect.equal hiddenList unavailable "The list refuses the same target"
    }

let private inactiveAndExport (database: PostgresFixture.Database) service =
    task {
        let completed inactive =
            wire ("{\"view\":\"COMPLETED\",\"limit\":50" + inactive + "}")

        let! restricted =
            Service.reminders service (completed ",\"includeInactive\":false") token

        expectRows database [ 102, "COMPLETED" ] (read restricted)
        let! omitted = Service.reminders service (completed "") token
        expectRows database [ 102, "COMPLETED"; 104, "COMPLETED"; 105, "COMPLETED" ] (read omitted)

        let! contradictory =
            Service.reminders
                service
                (wire """{"view":"COMPLETED","state":"PENDING","includeInactive":true,"limit":50}""")
                token

        expectRows database [] (read contradictory)

        let principal =
            PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri "synthetic-human"
            |> required

        do! TestServerFixture.waitForFreshBrowserProof database principal

        use host =
            new TestServerFixture.Host(
                true,
                installationId = database.Fixture.InstallationId,
                forActor = (fun principal -> core database.Fixture principal),
                sessions = TestServerFixture.sessionStore database
            )

        let! _ = host.LoginProtected()
        let! credential = host.Token()

        let export query expected =
            task {
                use! response =
                    host.CallResponse(
                        ExportTransport.token,
                        Codec.encode ExportTransport.request (ExportSelection.Reminders query),
                        credential
                    )

                Expect.equal
                    (int response.StatusCode)
                    200
                    "Real server materializes the selected CSV"

                Expect.equal
                    (nonNull response.Content.Headers.ContentType).MediaType
                    "text/csv"
                    "CSV success writer"

                let! bytes = response.Content.ReadAsByteArrayAsync()

                Expect.equal
                    response.Content.Headers.ContentLength
                    (Nullable(int64 bytes.Length))
                    "Exact complete CSV length"

                let actual =
                    csvRows bytes
                    |> List.map (fun row -> Guid.Parse row["reminderId"], row["state"])

                Expect.equal
                    actual
                    (expected |> List.map (fun (number, state) -> id database.Fixture number, state))
                    "CSV contains exact literal selected identities and states"
            }

        do!
            export
                (wire (
                    """{"target":{"kind":"ID","caseId":"<case>"},"state":"ANY","limit":50}"""
                        .Replace("<case>", (id database.Fixture 10).ToString("D"))
                ))
                [ 101, "PENDING"; 102, "COMPLETED"; 103, "CANCELLED" ]

        do! export (completed ",\"includeInactive\":false") [ 102, "COMPLETED" ]
        do! export (completed "") [ 102, "COMPLETED"; 104, "COMPLETED"; 105, "COMPLETED" ]
    }

let private queueSnapshots (database: PostgresFixture.Database) service =
    task {
        let cases =
            {
                Filter =
                    { CaseListFilter.empty with
                        View = Some CaseView.All
                        Order = Some CaseListOrder.Reference
                    }
                Page = { AfterCursor = None; Limit = 1 }
                ConsistentSnapshot = Some true
            }

        let reminders =
            { ReminderListRequest.empty with
                Target = Some(caseTarget database.Fixture "STATE-OPEN")
                State = Some ReminderStateSelection.Any
                Limit = 1
                ConsistentSnapshot = Some true
            }

        let! pinnedCases = Service.list service cases token
        let! pinnedReminders = Service.reminders service reminders token
        let! liveCases = Service.list service { cases with ConsistentSnapshot = None } token

        let! liveReminders =
            Service.reminders
                service
                { reminders with
                    ConsistentSnapshot = None
                }
                token

        let pinnedCases = read pinnedCases
        let pinnedReminders = read pinnedReminders
        Expect.hasLength pinnedCases.Items 1 "The snapshot holds the first case page"
        Expect.hasLength pinnedReminders.Items 1 "The snapshot holds the first reminder page"
        let all = pinnedCases.ViewCounts |> List.find (fun item -> item.View = CaseView.All)
        Expect.equal all.Count 3L "Case tab count covers unpaged membership"

        let completed =
            pinnedReminders.ViewCounts
            |> List.find (fun item -> item.View = ReminderView.Completed)

        Expect.equal
            completed.Count
            1L
            "Reminder tab count covers its targeted selection beyond the first page"

        let! opened =
            Service.executeSubmission
                service
                (Submissions.create
                    "case.reopen"
                    (id database.Fixture 403)
                    (Binding.Case(
                        caseTarget database.Fixture "STATE-CLOSED",
                        Revision.create 2L |> Option.get
                    ))
                    CaseTransitionInputs.reopened)
                token

        accepted opened |> ignore

        let! changedCases =
            Service.list
                service
                { cases with
                    Page =
                        { cases.Page with
                            AfterCursor = pinnedCases.NextCursor
                        }
                }
                token

        let! changedReminders =
            Service.reminders
                service
                { reminders with
                    AfterCursor = pinnedReminders.NextCursor
                }
                token

        Expect.equal
            changedCases
            (Outcome.Rejected Refusal.TraversalChanged)
            "A Web case continuation cannot append across a register write"

        Expect.equal
            changedReminders
            (Outcome.Rejected Refusal.TraversalChanged)
            "A Web reminder continuation cannot append across a register write"

        let! continuedCases =
            Service.list
                service
                { cases with
                    ConsistentSnapshot = None
                    Page =
                        { cases.Page with
                            AfterCursor = (read liveCases).NextCursor
                        }
                }
                token

        let! continuedReminders =
            Service.reminders
                service
                { reminders with
                    ConsistentSnapshot = None
                    AfterCursor = (read liveReminders).NextCursor
                }
                token

        Expect.hasLength
            (read continuedCases).Items
            1
            "Live case consumers retain their membership-bound continuation"

        Expect.hasLength
            (read continuedReminders).Items
            1
            "Live reminder consumers retain their membership-bound continuation"
    }

[<Tests>]
let tests =
    testList
        "reminder selection result boundaries"
        [
            testCaseAsync
                "queue counts share the row snapshot and bound continuations refuse a changed observation"
                (run queueSnapshots)
            testCaseAsync
                "case Core link returns all three actual states while omitted no-view selection stays pending"
                (run coreLink)
            testCaseAsync
                "Wire ANY traverses literal pages counts and scoped rights without broadening"
                (run pagingAndRights)
            testCaseAsync
                "explicit false excludes closed and voided completed rows in queries and real CSV"
                (run inactiveAndExport)
        ]
