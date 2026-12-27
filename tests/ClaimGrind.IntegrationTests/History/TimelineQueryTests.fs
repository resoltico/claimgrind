module ClaimGrind.IntegrationTests.TimelineQueryTests

open System.Threading
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.ApplicationFixtures

let private token = CancellationToken.None

let private read =
    function
    | Outcome.Succeeded value -> value
    | other -> failtestf "Expected a readable timeline: %A" other

let private execute owner input =
    task {
        let! reply = ApprovedService.executeSubmission owner input token in return accepted reply
    }

[<Tests>]
let tests =
    testCaseAsync
        "timeline rechecks disclosure, scopes cursors and resolves prior assignees"
        (run (fun _ fixture ->
            task {
                let! owner = caseWorker fixture
                let target = CaseSelector.Id(CaseFixtures.caseId (id fixture 99200))

                let request =
                    {
                        CaseTimelineRequest.Target = target
                        Filter = None
                        AfterCursor = None
                        Limit = 1
                    }

                let facts =
                    DomainInputs.registrationWith
                        [
                            BusinessField.ClaimedAmount, "1000"
                            BusinessField.ClaimedCurrency, "EUR"
                        ]
                        registration

                let! _ =
                    execute
                        owner
                        (((StoreFixtures.request
                            (fixture)
                            (99200)
                            ("TIMELINE-API")
                            (0L)
                            "case.open"
                            (ClaimGrind.TestSupport.Submissions.fields (
                                RegistrationInput.values (facts)
                            )))))

                let! empty =
                    Service.timeline
                        owner
                        { request with
                            Filter = Some TimelineFilter.Work
                        }
                        token

                Expect.isEmpty (read empty).Items "The new case has no work entries."

                Expect.equal
                    (read empty).Disclosure
                    HistoryDisclosure.Full
                    "An empty page retains an authoritative disclosure signal."

                for number, taskName, selected, values in
                    [
                        99201,
                        "reminder.create",
                        None,
                        Submissions.reminderPlan "First action" "2027-12-30"
                        99202,
                        "reminder.completeAndPlanNext",
                        Some(id fixture 99201, 1L),
                        Submissions.reminderPlan "Next reminder" "2027-12-31"
                        99203,
                        "reminder.update",
                        Some(id fixture 99202, 1L),
                        Submissions.reminderPlan "Updated next reminder" "2027-12-31"
                    ] do
                    let! _ =
                        execute
                            owner
                            (Submissions.createRaw
                                taskName
                                (id fixture number)
                                (OperationBinding.Reminder(target, selected))
                                values)

                    ()

                let! first = Service.timeline owner request token
                let first = read first

                Expect.equal
                    first.Disclosure
                    HistoryDisclosure.Full
                    "The page states its authoritative full disclosure."

                let cursor =
                    first.NextCursor
                    |> Option.defaultWith (fun () ->
                        failtest "The mixed history crosses a page boundary")

                let mutable collected = first.Items
                let mutable next = first.NextCursor

                while next.IsSome do
                    let! page = Service.timeline owner { request with AfterCursor = next } token
                    let page = read page
                    Expect.equal page.Items.Length 1 "Every page obeys the admitted limit"
                    collected <- collected @ page.Items
                    next <- page.NextCursor

                Expect.equal
                    (collected |> List.map (fun entry -> OperationId.value entry.OperationId))
                    ([ 99203; 99202; 99202; 99201; 99200 ] |> List.map (id fixture))
                    "Timeline orders both paired effects across independent case and reminder revisions"

                Expect.isTrue
                    (collected
                     |> List.pairwise
                     |> List.forall (fun (newer, older) -> newer.Position > older.Position))
                    "Composite effect positions are strictly descending"

                Expect.isTrue
                    (collected
                     |> List.forall (fun entry ->
                         match entry.Changes with
                         | TimelineChanges.Disclosed _ -> true
                         | _ -> false))
                    "Full-history access receives core differences"

                let! changedFilter =
                    Service.timeline
                        owner
                        { request with
                            Filter = Some TimelineFilter.Facts
                            AfterCursor = Some cursor
                        }
                        token

                Expect.equal
                    changedFilter
                    (Outcome.Rejected Refusal.InvalidCursor)
                    "A cursor cannot move to another timeline filter"

                let! missing =
                    Service.timeline
                        owner
                        { request with
                            Target = caseTarget fixture "NOT-THERE"
                            AfterCursor = Some cursor
                        }
                        token

                Expect.equal
                    missing
                    (Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable))
                    "Target disclosure precedes cursor validation"

                let principal =
                    PrincipalKey.human "https://issuer.example/" "timeline-reader"
                    |> Result.defaultWith (fun _ -> failtest "Principal fixture")

                let! registration =
                    personSubmission
                        fixture.Store
                        (id fixture 99210)
                        principal
                        None
                        "people.register"
                        (Submissions.profile DomainInputs.actorProfile)

                let! _ = execute owner registration

                let grantValue =
                    {
                        Role = Role.CaseReader
                        Scope = caseGrant fixture "TIMELINE-API"
                    }

                let! granted = grant owner (id fixture 99211) principal grantValue true
                acceptedPeople granted
                let reader = { owner with Principal = principal }
                let! withheld = Service.timeline reader { request with Limit = 50 } token

                Expect.equal
                    (read withheld).Disclosure
                    HistoryDisclosure.Summary
                    "Successful restricted pages explicitly disclose SUMMARY."

                Expect.isTrue
                    ((read withheld).Items
                     |> List.forall (fun entry -> entry.Changes = TimelineChanges.Withheld))
                    "Summary-history access never receives earlier payload values"

                let! foreign =
                    Service.timeline
                        reader
                        { request with
                            AfterCursor = Some cursor
                        }
                        token

                Expect.equal
                    foreign
                    (Outcome.Rejected Refusal.InvalidCursor)
                    "A cursor is bound to its requesting actor"

                let! eligible =
                    grant
                        owner
                        (id fixture 99212)
                        principal
                        { grantValue with
                            Role = Role.CaseHandler
                        }
                        true

                acceptedPeople eligible

                for number, revision, responsibility in
                    [
                        99213,
                        0L,
                        WorkValue.Set(ActorId.format (CaseFixtures.actorId (id fixture 99210)))
                        99214, 1L, WorkValue.Clear
                    ] do
                    let! _ =
                        execute
                            owner
                            ((ClaimGrind.TestSupport.Submissions.createRaw)
                                "work.update"
                                (id fixture number)
                                (ClaimGrind.Application.Contracts.OperationBinding.Work(
                                    (target),
                                    (revision)
                                ))
                                (ClaimGrind.TestSupport.Submissions.work (
                                    {
                                        Responsible = responsibility
                                        Summary = WorkValue.Keep
                                    }
                                )))

                    ()

                let! cleared = Service.timeline owner request token

                match (read cleared).Items.Head.Changes with
                | TimelineChanges.Disclosed {
                                                Items = [ TimelineChange.Responsibility difference ]
                                            } ->
                    Expect.equal
                        (difference.Before |> Option.map (fun actor -> ActorId.value actor.ActorId))
                        (Some(id fixture 99210))
                        "A page resolves an assignee present only in its predecessor snapshot"

                    Expect.isNone difference.After "The latest work value is actually cleared"
                | other -> failtestf "Unexpected responsibility difference: %A" other

                let! disable =
                    personSubmission
                        fixture.Store
                        (id fixture 99215)
                        principal
                        None
                        "people.disable"
                        Map.empty

                let! disabled = execute owner disable

                disabled |> ignore
                let! denied = Service.timeline reader request token

                Expect.equal
                    denied
                    (Outcome.Rejected(
                        Refusal.Access(AccessRefusal.RequesterNotActive RequesterKind.Disabled)
                    ))
                    "Disabling the actor revokes timeline access"

                let update: RegistrationUpdateInput =
                    (RegistrationUpdateInput.create
                        [
                            BusinessField.ClaimedAmount, Some "2000"
                            BusinessField.ClaimedCurrency, Some "EUR"
                        ]
                     |> Result.defaultWith failtest)

                let! _ =
                    execute
                        owner
                        (((StoreFixtures.request
                            (fixture)
                            (99216)
                            ("TIMELINE-API")
                            (1L)
                            "case.amendRegistration"
                            (ClaimGrind.TestSupport.Submissions.updates (
                                RegistrationUpdateInput.values (update)
                            )))))

                let! money = Service.timeline owner request token

                match (read money).Items.Head.Changes with
                | TimelineChanges.Disclosed {
                                                Items = [ TimelineChange.CaseMoney difference ]
                                            } ->
                    Expect.equal
                        (difference.Change.Before |> Option.map Money.currency)
                        (Some "EUR")
                        "The old amount retains its unchanged currency"

                    Expect.equal
                        (difference.Change.After |> Option.map Money.currency)
                        (Some "EUR")
                        "The new amount retains its unchanged currency"

                    Expect.equal
                        (difference.Change.Before |> Option.map Money.format)
                        (Some "1000")
                        "Amounts stay exact"

                    Expect.equal
                        (difference.Change.After |> Option.map Money.format)
                        (Some "2000")
                        "Amounts stay exact"
                | other -> failtestf "Unexpected money difference: %A" other

                let! steward =
                    grant
                        owner
                        (id fixture 99217)
                        fixture.Owner
                        {
                            Role = Role.DataSteward
                            Scope = GrantTarget.Installation
                        }
                        true

                acceptedPeople steward

                let! revoked =
                    grant
                        owner
                        (id fixture 99218)
                        fixture.Owner
                        {
                            Role = Role.CaseHandler
                            Scope = GrantTarget.Installation
                        }
                        false

                acceptedPeople revoked

                let! downgraded =
                    Service.timeline
                        owner
                        { request with
                            AfterCursor = Some cursor
                        }
                        token

                Expect.isTrue
                    ((read downgraded).Items
                     |> List.forall (fun entry -> entry.Changes = TimelineChanges.Withheld))
                    "A retained cursor cannot retain revoked full-history disclosure"

                let! _ =
                    execute
                        owner
                        (((StoreFixtures.request
                            (fixture)
                            (99219)
                            ("TIMELINE-API")
                            (2L)
                            "case.erase"
                            (Map.empty))))

                let! erased = Service.timeline owner { request with Limit = 50 } token

                Expect.equal
                    (read erased).Disclosure
                    HistoryDisclosure.Erased
                    "Erasure takes precedence in the page envelope."

                Expect.equal
                    (read erased).Items.Length
                    9
                    "Erasure retains every accepted metadata entry"

                Expect.isTrue
                    ((read erased).Items
                     |> List.forall (fun entry -> entry.Changes = TimelineChanges.Erased))
                    "Erasure takes precedence over full or summary disclosure"
            }))
