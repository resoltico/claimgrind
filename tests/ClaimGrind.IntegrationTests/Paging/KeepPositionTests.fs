module ClaimGrind.IntegrationTests.KeepPositionTests

open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.ApplicationFixtures
open ClaimGrind.IntegrationTests.PaginationScenarios

let private token = CancellationToken.None

let private caseList traversal order after limit : CaseListRequest =
    {
        Traversal = traversal
        Page = { AfterCursor = after; Limit = limit }
        Filter =
            { CaseListFilter.empty with
                Order = Some order
            }
    }

let private kept = caseList (Some ListTraversal.KeepPosition)
let private strict = caseList None

let private listed (actor: ServiceContext) request =
    task {
        let! outcome = Service.list actor request token
        return succeeded outcome
    }

let private labels =
    [ 10, "Case-c"; 11, "case-A"; 12, "CASE-B"; 13, "HIDDEN"; 31, "JOINED" ]

/// The label a fixture case was opened under. The register issues references of its own.
let private label fixture (summary: CaseSummary) =
    labels
    |> List.find (fun (number, _) -> CaseFixtures.caseId (id fixture number) = summary.CaseId)
    |> snd

let private names fixture (page: CaseSummaryPage) = page.Items |> List.map (label fixture)

/// The labels in the order of the issued references, from a first page that holds them all.
let private byReference fixture actor =
    task {
        let! page = listed actor (strict CaseListOrder.Reference None 50)
        return page |> names fixture
    }

let private following label order =
    order |> List.skipWhile ((<>) label) |> List.tail

let private openCase fixture (actor: ServiceContext) number name =
    task {
        let! result =
            ApprovedService.executeSubmission actor (openRequest fixture number name) token

        accepted result |> ignore
    }

let private amend fixture (actor: ServiceContext) number name revision =
    task {
        let! result =
            ApprovedService.executeSubmission
                actor
                (request
                    fixture
                    number
                    name
                    revision
                    "case.amendRegistration"
                    (Submissions.updates (
                        RegistrationUpdateInput.values (
                            DomainInputs.registrationUpdate (
                                DomainInputs.registrationWith
                                    [ BusinessField.PolicyNumber, "Policy " + string number ]
                                    registration
                            )
                        )
                    )))
                token

        accepted result |> ignore
    }

let private erase fixture (admin: ServiceContext) number name revision =
    task {
        let! steward =
            grant
                admin
                (id fixture (number + 1))
                owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople steward

        let! erased =
            ApprovedService.executeSubmission
                admin
                (request fixture number name revision "case.erase" Map.empty)
                token

        accepted erased |> ignore
    }

let private registered fixture (admin: ServiceContext) subject number =
    task {
        let principal =
            PrincipalKey.human "https://issuer.example/" subject
            |> Result.defaultWith (string >> failtest)

        let! submission =
            personSubmission
                fixture.Store
                (id fixture number)
                principal
                None
                "people.register"
                (Submissions.profile DomainInputs.actorProfile)

        let! result = ApprovedService.executeSubmission admin submission token
        acceptedPeople result
        return principal
    }

let private readsCase fixture (admin: ServiceContext) number principal name value =
    task {
        let! result =
            grant
                admin
                (id fixture number)
                principal
                {
                    Role = Role.CaseReader
                    Scope = caseGrant fixture name
                }
                value

        acceptedPeople result
    }

let private changes (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! actor = caseWorker fixture
        do! cases fixture actor
        let! order = byReference fixture actor
        let names = names fixture
        let! first = listed actor (kept CaseListOrder.Reference None 1)
        Expect.equal (names first) [ order[0] ] "The first page"
        Expect.isFalse first.ListChanged "A first page has nothing to compare with"

        let again limit =
            kept CaseListOrder.Reference first.NextCursor limit

        do! amend fixture actor 30 order[1] 1L
        let! written = listed actor (again 1)
        Expect.equal (names written) [ order[1] ] "The page after the first"
        Expect.isFalse written.ListChanged "A write that moves no row is no change of the list"

        do! openCase fixture actor 31 "JOINED"
        let! current = byReference fixture actor
        let expected = following order[0] current
        let! joined = listed actor (again 5)
        Expect.equal (names joined) expected "The page keeps its place"
        Expect.isTrue joined.ListChanged "A row that joined is reported"

        let! second = listed actor (again 1)
        Expect.isTrue second.ListChanged "Each read of the page reports it"
        let! last = listed actor (kept CaseListOrder.Reference second.NextCursor 5)
        Expect.equal (names second @ names last) expected "Later pages go on"
        Expect.isTrue last.ListChanged "Later pages still say that the list changed since page one"

        let! fresh = listed actor (kept CaseListOrder.Reference None 5)
        Expect.equal (names fresh, fresh.ListChanged) (current, false) "The first page is current"
    }

/// The cursor stands on a row that is erased, or that moves to another place.
let private vanishedPosition (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! actor = caseWorker fixture
        do! cases fixture actor
        let! order = byReference fixture actor
        let names = names fixture
        let! first = listed actor (kept CaseListOrder.Reference None 1)
        let! recent = listed actor (kept CaseListOrder.Recent None 1)
        Expect.equal (names recent) [ "CASE-B" ] "The latest change comes first"
        let again = kept CaseListOrder.Recent recent.NextCursor 5

        // The oldest row moves to the front, and the row under the cursor stays where it was.
        do! amend fixture actor 30 "Case-c" 1L
        let! afterMove = listed actor again

        Expect.equal
            (names afterMove, afterMove.ListChanged)
            ([ "case-A" ], true)
            "Rows that stayed in order follow; the one that moved ahead is reported as a change"

        // Now the row under the cursor itself moves away.
        do! amend fixture actor 31 "CASE-B" 1L
        let! ownMove = listed actor again

        Expect.equal
            (names ownMove, ownMove.ListChanged)
            ([ "case-A" ], true)
            "The page goes on after the place where the row was"

        let revision = if order[0] = "case-A" then 1L else 2L
        do! erase fixture actor 32 order[0] revision

        let! afterErasure = listed actor (kept CaseListOrder.Reference first.NextCursor 5)

        Expect.equal
            (names afterErasure, afterErasure.ListChanged)
            (List.tail order, true)
            "An erased row leaves its place, and nothing after it is skipped"
    }

/// Each refusal of the default holds here too, and neither mode takes a cursor of the other.
let private refusals (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! admin = caseWorker fixture
        do! cases fixture admin
        let! principal, person = reader fixture admin
        let! first = listed person (kept CaseListOrder.Reference None 1)
        let! firstStrict = listed person (strict CaseListOrder.Reference None 1)
        let cursor = cursor first.NextCursor

        let refusedAs refusal actor request message =
            task {
                let! outcome = Service.list actor request token
                Expect.equal outcome (Outcome.Rejected refusal) message
            }

        let invalid = refusedAs Refusal.InvalidCursor

        do!
            invalid
                person
                (strict CaseListOrder.Reference first.NextCursor 1)
                "The default takes no cursor that keeps its position"

        do!
            invalid
                person
                (kept CaseListOrder.Reference firstStrict.NextCursor 1)
                "Keeping the position takes no cursor of the default"

        do!
            invalid
                admin
                (kept CaseListOrder.Reference first.NextCursor 1)
                "The cursor belongs to its requester"

        do!
            invalid
                person
                (kept CaseListOrder.Recent first.NextCursor 1)
                "The cursor belongs to its order"

        let changedFilter = kept CaseListOrder.Reference first.NextCursor 1

        do!
            invalid
                person
                { changedFilter with
                    Filter =
                        { changedFilter.Filter with
                            Lifecycles = [ Lifecycle.Active ]
                        }
                }
                "The cursor belongs to its filter"

        for malformed in [ cursor + "="; ""; "!"; String.replicate 513 "A" ] do
            do!
                invalid
                    person
                    (kept CaseListOrder.Reference (Some malformed) 1)
                    "No malformed position is trusted"

        let! revoked =
            grant
                admin
                (id fixture 40)
                principal
                {
                    Role = Role.CaseReader
                    Scope = GrantTarget.Installation
                }
                false

        acceptedPeople revoked
        let lost = Refusal.Access(AccessRefusal.RequesterNotActive RequesterKind.NoRoles)

        for request in
            [
                kept CaseListOrder.Reference first.NextCursor 1
                strict CaseListOrder.Reference firstStrict.NextCursor 1
            ] do
            do! refusedAs lost person request "Access lost between two pages is refused alike"
    }

/// A person who may read three cases, but not the two that are hidden from them.
let private hiddenRows (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! admin = caseWorker fixture
        do! cases fixture admin
        do! openCase fixture admin 13 "HIDDEN"
        let! principal = registered fixture admin "scoped" 20
        let reads = readsCase fixture admin

        for number, name in [ 21, "case-A"; 22, "CASE-B"; 23, "Case-c" ] do
            do! reads number principal name true

        let person = core fixture principal
        let! order = byReference fixture person
        let! first = listed person (kept CaseListOrder.Reference None 1)

        let rest () =
            task {
                let! page = listed person (kept CaseListOrder.Reference first.NextCursor 5)
                return names fixture page, page.ListChanged
            }

        do! amend fixture admin 30 "HIDDEN" 1L
        do! openCase fixture admin 31 "JOINED"
        do! erase fixture admin 32 "HIDDEN" 2L
        let! hidden = rest ()

        Expect.equal
            hidden
            (List.tail order, false)
            "Hidden rows that change, join or leave are neither shown nor hinted at"

        do! reads 34 principal order[1] false
        let! lost = rest ()

        Expect.equal
            lost
            ([ order[2] ], true)
            "A row that the person may no longer see never appears"

        do! reads 35 principal "JOINED" true
        let! current = byReference fixture person
        let! gained = rest ()

        Expect.equal
            gained
            (following order[0] current, true)
            "A row that the person may see now appears at its place"
    }

let private reminders (_: PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! actor = caseWorker fixture
        do! openCase fixture actor 10 "WITH-REMINDERS"
        do! openCase fixture actor 11 "OTHER"

        let plan number name due =
            task {
                let! result =
                    ApprovedService.executeSubmission
                        actor
                        (Submissions.create
                            "reminder.create"
                            (id fixture number)
                            (Binding.ReminderNew(caseTarget fixture name))
                            (Submissions.reminderPlan (string number) due))
                        token

                accepted result |> ignore
            }

        for number, due in [ 101, "2026-01-01"; 102, "2026-01-03"; 103, "2026-01-05" ] do
            do! plan number "WITH-REMINDERS" due

        let page traversal after limit : ReminderListRequest =
            { ReminderListRequest.empty with
                Traversal = traversal
                AfterCursor = after
                Limit = limit
            }

        let keep = page (Some ListTraversal.KeepPosition)

        let read request =
            task {
                let! outcome = Service.reminders actor request token
                let page = succeeded outcome

                return
                    page.Items |> List.map (_.Reminder >> Reminder.id >> ReminderId.value),
                    page.ListChanged,
                    page.NextCursor
            }

        let expected numbers changed =
            numbers |> List.map (id fixture), changed

        let! items, changed, cursor = read (keep None 1)
        Expect.equal (items, changed) (expected [ 101 ] false) "The first page"
        do! amend fixture actor 30 "OTHER" 1L
        let! items, changed, _ = read (keep cursor 5)

        Expect.equal
            (items, changed)
            (expected [ 102; 103 ] false)
            "A write to another case is no change of the list"

        do! plan 104 "OTHER" "2026-01-04"
        do! plan 105 "OTHER" "2025-12-01"
        let! items, changed, _ = read (keep cursor 5)

        Expect.equal
            (items, changed)
            (expected [ 102; 104; 103 ] true)
            "Reminders that joined are shown at their place, and the change is reported"

        let! completed =
            ApprovedService.executeSubmission
                actor
                (Submissions.create
                    "reminder.complete"
                    (id fixture 40)
                    (Binding.Reminder(
                        caseTarget fixture "WITH-REMINDERS",
                        ReminderId.create (id fixture 101) |> Option.get,
                        Revision.first
                    ))
                    Map.empty)
                token

        accepted completed |> ignore
        let! items, changed, _ = read (keep cursor 5)

        Expect.equal
            (items, changed)
            (expected [ 102; 104; 103 ] true)
            "The page goes on after the place of a reminder that left the list"

        let! crossed = Service.reminders actor (page None cursor 5) token

        Expect.equal
            crossed
            (Outcome.Rejected Refusal.InvalidCursor)
            "The default takes no cursor that keeps its position"
    }

[<Tests>]
let tests =
    testList
        "continued lists that keep their position"
        [
            testCaseAsync "a page keeps its place and says once that the list changed" (run changes)
            testCaseAsync
                "a page goes on after the place of a row that moved or was erased"
                (run vanishedPosition)
            testCaseAsync "every refusal of the default also holds" (run refusals)
            testCaseAsync
                "rows hidden from the person are never shown or hinted at"
                (run hiddenRows)
            testCaseAsync "reminders keep their place" (run reminders)
        ]
