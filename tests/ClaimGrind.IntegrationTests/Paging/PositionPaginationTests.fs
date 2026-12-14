module ClaimGrind.IntegrationTests.PositionPaginationTests

open ClaimGrind.TestSupport
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.ApplicationFixtures
open ClaimGrind.IntegrationTests.PaginationScenarios


let private caseLimits (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! actor = caseWorker fixture
        do! cases fixture actor

        let! first =
            (Service.list
                actor
                ((ClaimGrind.TestSupport.Inputs.caseListPage ({ AfterCursor = None; Limit = 1 })))
                (CancellationToken.None))

        let first = succeeded first

        Expect.hasLength first.Items 1 "First page uses the requested limit"

        let! rest =
            (Service.list
                actor
                ((ClaimGrind.TestSupport.Inputs.caseListPage (
                    {
                        AfterCursor = first.NextCursor
                        Limit = 2
                    }
                )))
                (CancellationToken.None))

        let rest = succeeded rest

        let rows = first.Items @ rest.Items

        Expect.equal
            (rows |> List.map _.CaseId |> List.sort)
            ([ 10; 11; 12 ] |> List.map (id fixture >> CaseFixtures.caseId) |> List.sort)
            "Limits may change without omitting any case"

        Expect.equal
            (List.map reference rows)
            (List.map reference rows |> List.sort)
            "Continuation follows the issued reference order"

        Expect.isNone rest.NextCursor "No omitted row"
    }

let private requesterBinding (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! admin = caseWorker fixture
        do! cases fixture admin

        let! first =
            (Service.list
                admin
                ((ClaimGrind.TestSupport.Inputs.caseListPage ({ AfterCursor = None; Limit = 1 })))
                (CancellationToken.None))

        let issued = (succeeded first).NextCursor
        Expect.isSome issued "The first requester receives a continuation"
        let! _, another = reader fixture admin

        let! ownPage =
            Service.list
                another
                (ClaimGrind.TestSupport.Inputs.caseListPage { AfterCursor = None; Limit = 1 })
                CancellationToken.None

        Expect.equal
            ((succeeded ownPage).Items |> List.map reference)
            ((succeeded first).Items |> List.map reference)
            "The second requester can independently read the same cases"

        let! crossed =
            (Service.list
                another
                ((ClaimGrind.TestSupport.Inputs.caseListPage ({ AfterCursor = issued; Limit = 1 })))
                (CancellationToken.None))

        Expect.equal
            crossed
            (Outcome.Rejected Refusal.InvalidCursor)
            "A different authorized requester cannot use the cursor"

        let! extra =
            grant
                admin
                (id fixture 22)
                owner
                {
                    Role = Role.CaseReader
                    Scope = (caseGrant fixture "Case-c")
                }
                true

        acceptedPeople extra

        let! changed =
            (Service.list
                admin
                ((ClaimGrind.TestSupport.Inputs.caseListPage ({ AfterCursor = issued; Limit = 1 })))
                (CancellationToken.None))

        Expect.equal
            (succeeded changed).Items.Length
            1
            "Irrelevant grant changes do not invalidate a position"
    }

let private historyBinding (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! actor = caseWorker fixture
        do! createHistory fixture actor

        let! opened =
            Service.get
                actor
                {
                    Target = caseTarget fixture "HISTORY-1"
                }
                CancellationToken.None

        let issued = (succeeded opened).Snapshot.Reference |> CaseReference.format

        let query: CaseTimelineRequest =
            {
                Target = CaseSelector.Reference issued
                AfterCursor = None
                Limit = 1
                Filter = Some TimelineFilter.Facts
            }

        let! first = (Service.timeline actor (query) (CancellationToken.None))

        let first = succeeded first

        let! rest =
            (Service.timeline
                actor
                ({ query with
                    Target = CaseSelector.Reference(issued.ToLowerInvariant())
                    AfterCursor = first.NextCursor
                    Limit = 2
                })
                (CancellationToken.None))

        match rest with
        | Outcome.Succeeded page ->
            Expect.equal
                page.Items.Length
                2
                "Reference recasing and changed limits retain query identity"
        | _ -> failtest "History continuation failed"

        let! summary =
            (Service.timeline
                actor
                ({ query with
                    AfterCursor = first.NextCursor
                    Filter = Some TimelineFilter.Facts
                })
                (CancellationToken.None))

        Expect.equal
            (succeeded summary).Items.Length
            1
            "An unchanged fact filter permits a smaller continuation page"

        do! differentHistoryResource fixture actor query first.NextCursor
    }

let private malformedAndRestart (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! actor = caseWorker fixture
        do! cases fixture actor

        let! first =
            (Service.list
                actor
                ((ClaimGrind.TestSupport.Inputs.caseListPage ({ AfterCursor = None; Limit = 1 })))
                (CancellationToken.None))

        let original = (succeeded first).NextCursor |> cursor

        for malformed in [ original + "="; ""; "!"; String.replicate 513 "A" ] do
            let! outcome =
                (Service.list
                    actor
                    ((ClaimGrind.TestSupport.Inputs.caseListPage (
                        {
                            AfterCursor = Some malformed
                            Limit = 1
                        }
                    )))
                    (CancellationToken.None))

            Expect.equal
                outcome
                (Outcome.Rejected Refusal.InvalidCursor)
                "No malformed position is trusted"

        let restarted =
            Service.create
                BuildIdentity.current.Version
                fixture.InstallationId
                fixture.Store
                fixture.Calendar
                owner

        let! old =
            (Service.list
                restarted
                ((ClaimGrind.TestSupport.Inputs.caseListPage (
                    {
                        AfterCursor = Some original
                        Limit = 1
                    }
                )))
                (CancellationToken.None))

        Expect.equal
            (succeeded old).Items.Length
            1
            "A continuation survives restart for the same requester"
    }

let private singleSnapshot (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! admin = caseWorker fixture
        do! cases fixture admin
        let proxy = AfterCaseWriteStore(fixture.Store, fun () -> Task.FromResult(()))

        let actor =
            Service.create
                BuildIdentity.current.Version
                fixture.InstallationId
                (proxy :> IStore)
                fixture.Calendar
                owner

        let! first =
            (Service.list
                actor
                ((ClaimGrind.TestSupport.Inputs.caseListPage ({ AfterCursor = None; Limit = 1 })))
                (CancellationToken.None))

        succeeded first |> ignore
        Expect.equal proxy.ReadCalls 1 "List authorizes and fetches in one read"

        let! history =
            (Service.timeline
                actor
                ({
                    Target = caseTarget fixture "case-A"
                    AfterCursor = None
                    Limit = 1
                    Filter = Some TimelineFilter.Facts
                })
                (CancellationToken.None))

        match history with
        | Outcome.Succeeded _ -> ()
        | _ -> failtest "History unavailable"

        Expect.equal proxy.ReadCalls 2 "History performs no separate actor read"

        let! people =
            (Service.actors
                actor
                ({
                    Role = None
                    Text = None
                    AfterCursor = None
                    Limit = 1
                })
                (CancellationToken.None))

        match people with
        | Outcome.Succeeded _ -> ()
        | _ -> failtest "People review unavailable"

        Expect.equal proxy.ReadCalls 3 "People review performs no separate actor read"

        let! grants =
            (Service.grants
                actor
                ({
                    ActorId = id fixture 1
                    AfterCursor = None
                    Limit = 1
                })
                (CancellationToken.None))

        succeeded grants |> ignore
        Expect.equal proxy.ReadCalls 4 "Target grant review performs no separate actor read"
    }

let private pageAdvice (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! admin = caseWorker fixture
        do! cases fixture admin
        let! principal, actor = reader fixture admin

        let! scoped =
            grant
                admin
                (id fixture 22)
                principal
                {
                    Role = Role.CaseRegistrar
                    Scope = (caseGrant fixture "case-A")
                }
                true

        acceptedPeople scoped

        let! readers =
            (Service.list
                actor
                ((ClaimGrind.TestSupport.Inputs.caseListPage ({ AfterCursor = None; Limit = 50 })))
                (CancellationToken.None))

        Expect.isFalse
            ((succeeded readers).Offers
             |> List.exists (function
                 | InstallationOffer.Open _ -> true
                 | _ -> false))
            "Case-scoped registrar has no installation registration advice"

        let! owners =
            (Service.list
                admin
                ((ClaimGrind.TestSupport.Inputs.caseListPage ({ AfterCursor = None; Limit = 50 })))
                (CancellationToken.None))

        let offers = (succeeded owners).Offers

        Expect.contains
            offers
            (InstallationOffer.Open(ClaimGrind.Domain.Tasks.Case.Open.editableInputs))
            "Same-page people supplies registration advice"

        Expect.contains
            offers
            (InstallationOffer.PeopleAct(TaskId.ofLiteral "people.register"))
            "Installation advice offers registration without a selected actor"
    }

let private fullHistoryLimit (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! actor = caseWorker fixture

        let! opened =
            (Service.executeSubmission
                actor
                (((openRequest fixture 10 "LONG-HISTORY")))
                (CancellationToken.None))

        accepted opened |> ignore

        do! appendHistory fixture actor

        let query: CaseTimelineRequest =
            {
                Target = caseTarget fixture "LONG-HISTORY"
                AfterCursor = None
                Limit = 50
                Filter = Some TimelineFilter.Facts
            }

        let! first = (Service.timeline actor (query) (CancellationToken.None))
        let first = succeeded first

        Expect.equal
            first.Items.Length
            10
            "Full-detail timeline pages preserve the response envelope"

        Expect.isSome first.NextCursor "Older accepted revisions remain traversable."
        let rest = ResizeArray<CaseTimelineEntry>()
        let mutable cursor = first.NextCursor

        while cursor.IsSome do
            let! result =
                Service.timeline actor { query with AfterCursor = cursor } CancellationToken.None

            let page = succeeded result

            Expect.isLessThanOrEqual
                page.Items.Length
                10
                "Every full-detail continuation respects its bound."

            rest.AddRange page.Items
            cursor <- page.NextCursor

        let revision (entry: CaseTimelineEntry) =
            Expect.equal
                (entry.Subject |> Option.get).PartKind
                ClaimGrind.Domain.Changes.PartKind.Case
                "Fact timeline entry"

            Revision.value (entry.Subject |> Option.get).Revision

        Expect.equal
            (first.Items |> List.map revision)
            (List.rev [ 44L .. 53L ])
            "The first full-detail page contains the newest ten accepted revisions"

        Expect.equal
            (List.ofSeq rest |> List.map revision)
            (List.rev [ 1L .. 43L ])
            "Newest-first continuation follows the last included revision"

        let! repeated =
            (Service.timeline
                actor
                ({ query with
                    Filter = Some TimelineFilter.Facts
                })
                (CancellationToken.None))

        Expect.equal
            (succeeded repeated).Items.Length
            10
            "A repeated request retains the full-detail page bound"
    }

[<Tests>]
let tests =
    testList
        "authorized continuation pages"
        [
            testCaseAsync "case pages carry same-snapshot owned advice" (run pageAdvice)
            testCaseAsync
                "FULL history traverses ten-entry pages after the last included revision"
                (run fullHistoryLimit)
            testCaseAsync
                "case continuation preserves key order and permits changed page sizes"
                (run caseLimits)
            testCaseAsync
                "case continuations bind the requester and survive irrelevant grant changes"
                (run requesterBinding)
            testCaseAsync
                "timeline positions bind the normalized resource and permit changed limits"
                (run historyBinding)
            testCaseAsync
                "malformed tokens refuse and requester-bound continuations survive restart"
                (run malformedAndRestart)
            testCaseAsync
                "all pagination endpoints authorize and fetch within one read operation"
                (run singleSnapshot)
        ]
