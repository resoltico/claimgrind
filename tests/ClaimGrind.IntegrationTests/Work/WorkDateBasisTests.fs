module ClaimGrind.IntegrationTests.WorkDateBasisTests

open System
open System.Globalization
open System.Threading
open Expecto
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None

let private read =
    function
    | Outcome.Succeeded value -> value
    | other -> failtestf "Expected an actual successful read: %A" other

let private dates (database: PostgresFixture.Database) (basis: WorkDateBasis) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT to_char($1::timestamptz AT TIME ZONE $2,'YYYY-MM-DD'),to_char($1::timestamptz AT TIME ZONE 'UTC','YYYY-MM-DD')"
                [| box basis.ObservedAt; box basis.TimeZoneId |]
                token

        return
            DateOnly.ParseExact(
                DatabaseSession.value<string> 0 rows.Head,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture
            ),
            DateOnly.ParseExact(
                DatabaseSession.value<string> 1 rows.Head,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture
            )
    }

let private qualify () =
    task {
        let mutable crossedUtcDay = false
        // This order covers the UTC date boundary even if the two fresh installations straddle midnight.
        for zone in [ "Pacific/Kiritimati"; "Pacific/Pago_Pago"; "Europe/Riga" ] do
            let! database = PostgresFixture.createWithZone zone

            try
                let! actor = caseWorker database.Fixture

                let! opened =
                    ApprovedService.executeSubmission
                        actor
                        (((request
                            (database.Fixture)
                            (50)
                            ("ZONE-WORK")
                            (0L)
                            "case.open"
                            (ClaimGrind.TestSupport.Submissions.fields (
                                RegistrationInput.values (registration)
                            )))))
                        token

                let opened = accepted opened |> caseReceipt
                let caseId = opened.CaseId
                let! initial = Service.get actor { Target = CaseSelector.Id caseId } token
                let initial = read initial
                let! expected, utc = dates database initial.Work.Basis

                Expect.equal
                    initial.Work.Basis.TimeZoneId
                    zone
                    "The admitted installation zone reaches the actual case read"

                Expect.equal
                    initial.Work.Basis.BusinessDate
                    expected
                    "PostgreSQL independently establishes the date at the database observation instant"

                crossedUtcDay <- crossedUtcDay || expected <> utc

                let! changed =
                    ApprovedService.executeSubmission
                        actor
                        ((ClaimGrind.TestSupport.Submissions.createRaw)
                            "reminder.create"
                            (id database.Fixture 51)
                            (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                                (CaseSelector.Id caseId),
                                None
                            ))
                            (ClaimGrind.TestSupport.Submissions.reminderPlan
                                ("Inspect business-date classification")
                                (utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))
                        token

                accepted changed |> ignore
                let! current = Service.get actor { Target = CaseSelector.Id caseId } token
                let current = read current
                let! expected, _ = dates database current.Work.Basis

                let due =
                    if utc < expected then NextReminderTiming.Overdue
                    elif utc > expected then NextReminderTiming.Upcoming
                    else NextReminderTiming.Today

                Expect.equal
                    current.Work.Basis.BusinessDate
                    expected
                    "The work observation uses its own database instant"

                Expect.equal
                    current.Work.NextReminderTiming
                    due
                    "Due status follows the installation date rather than the UTC or presentation calendar"

                let! page =
                    Service.list
                        actor
                        {
                            Traversal = None
                            Page = { AfterCursor = None; Limit = 50 }
                            Filter = CaseListFilter.empty
                        }
                        token

                let page = read page
                let! pageDate, _ = dates database page.Basis

                Expect.equal
                    page.Basis.BusinessDate
                    pageDate
                    "List basis is independently valid for its separate observation"

                let! summary =
                    Service.caseSummary
                        actor
                        (CaseSummaryRequest.ungrouped CaseListFilter.empty)
                        token

                let summary = read summary
                let! summaryDate, _ = dates database summary.Basis

                Expect.equal
                    summary.Basis.BusinessDate
                    summaryDate
                    "Summary basis is independently valid for its separate observation"
            finally
                database.Fixture.Dispose()

        Expect.isTrue
            crossedUtcDay
            "At least one actual installation date differs from the UTC calendar day"
    }

[<Tests>]
let tests =
    testCaseAsync
        "database-observed work dates follow non-UTC installation zones across UTC calendar boundaries"
        (async { do! qualify () |> Async.AwaitTask })
