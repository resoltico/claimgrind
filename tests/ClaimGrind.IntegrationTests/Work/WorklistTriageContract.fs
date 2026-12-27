module ClaimGrind.TestSupport.WorklistTriageContract

open System
open System.Threading
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None
let private maximum = "999999999999999999.99"

let private execute fixture owner number reference revision taskName values =
    task {
        let! reply =
            ApprovedService.executeSubmission
                owner
                (((request fixture number reference revision taskName values)))
                token

        match reply.Outcome with
        | ExecuteResult.Accepted _ -> accepted reply |> ignore
        | _ -> failtestf "Triage operation %d on %s failed: %A" number reference reply.Outcome
    }

type private CaseSeed =
    {
        Reference: string
        Notification: string
        Amount: string
        Currency: string
    }

let private openCase fixture owner number (seed: CaseSeed) =
    let values =
        DomainInputs.registrationWith
            [
                BusinessField.ReceivedDate, seed.Notification
                BusinessField.ClaimedAmount, seed.Amount
                BusinessField.ClaimedCurrency, seed.Currency
            ]
            DomainInputs.registration

    execute
        (fixture)
        (owner)
        (number)
        (seed.Reference)
        (0L)
        "case.open"
        (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values (values)))

let private setup fixture =
    task {
        let! owner = caseWorker fixture

        let! steward =
            grant
                owner
                (id fixture 10)
                fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople steward

        do!
            openCase
                fixture
                owner
                20
                {
                    Reference = "TRIAGE-A"
                    Notification = "2026-08-03"
                    Amount = maximum
                    Currency = "EUR"
                }

        do!
            openCase
                fixture
                owner
                21
                {
                    Reference = "TRIAGE-B"
                    Notification = "2026-08-02"
                    Amount = maximum
                    Currency = "EUR"
                }

        do!
            openCase
                fixture
                owner
                22
                {
                    Reference = "TRIAGE-C"
                    Notification = "2026-08-02"
                    Amount = "0.01"
                    Currency = "USD"
                }

        do!
            openCase
                fixture
                owner
                23
                {
                    Reference = "TRIAGE-D"
                    Notification = "2026-08-01"
                    Amount = "42"
                    Currency = "JPY"
                }

        // Work revision is independent of the financial revision used by later decisions.
        for number, reference in [ 40, "TRIAGE-B"; 41, "TRIAGE-C" ] do
            let! changed =
                ApprovedService.executeSubmission
                    owner
                    ((ClaimGrind.TestSupport.Submissions.createRaw)
                        "work.update"
                        (id fixture number)
                        (ClaimGrind.Application.Contracts.OperationBinding.Work(
                            ((caseTarget fixture reference)),
                            (0L)
                        ))
                        (ClaimGrind.TestSupport.Submissions.work (
                            {
                                Responsible =
                                    WorkValue.Set(
                                        ActorId.format (CaseFixtures.actorId (id fixture 1))
                                    )
                                Summary = WorkValue.Keep
                            }
                        )))
                    token

            accepted changed |> ignore

        let decision =
            DomainInputs.decisionWith [ BusinessField.PayableAmount, maximum ] DomainInputs.decision

        do!
            execute
                (fixture)
                (owner)
                (24)
                ("TRIAGE-A")
                (1L)
                "case.decide"
                (ClaimGrind.TestSupport.Submissions.fields (DecisionInput.values (decision)))

        do!
            execute
                (fixture)
                (owner)
                (25)
                ("TRIAGE-A")
                (2L)
                "case.close"
                (CaseTransitionInputs.closed)

        do!
            execute
                (fixture)
                (owner)
                (26)
                ("TRIAGE-B")
                (1L)
                "case.decide"
                (ClaimGrind.TestSupport.Submissions.fields (DecisionInput.values (decision)))

        do!
            execute
                (fixture)
                (owner)
                (27)
                ("TRIAGE-B")
                (2L)
                "case.void"
                (Map.ofList
                    [
                        TaskInputId.Target InputTarget.Reason,
                        ClaimGrind.Application.Contracts.SubmissionValue.Text(
                            "Synthetic triage review"
                        )
                    ])

        do! execute (fixture) (owner) (28) ("TRIAGE-D") (1L) "case.erase" (Map.empty)

        for number, reference in [ 30, "TRIAGE-B"; 31, "TRIAGE-C" ] do
            let! granted =
                grant
                    owner
                    (id fixture number)
                    fixture.Owner
                    {
                        Role = Role.CaseReader
                        Scope = (caseGrant fixture reference)
                    }
                    true

            acceptedPeople granted

        return owner
    }

let private summary actor filter =
    task {
        let! result = Service.caseSummary actor (CaseSummaryRequest.ungrouped filter) token

        match result with
        | Outcome.Succeeded result -> return result
        | _ -> return failtestf "Expected filtered summary: %A" result
    }

let private counts value (entries: ValueCount<_> list) =
    entries |> List.find (fun entry -> entry.Value = value) |> _.Count

let private totals
    (select: CaseCurrencyTotals -> CurrencyTotal option)
    (report: CaseWorklistSummary)
    =
    report.Groups
    |> List.collect _.Currencies
    |> List.choose (fun row ->
        select row
        |> Option.map (fun value -> Currency.format row.Currency, DecimalTotal.format value.Amount))

let internal exactTotals fixture =
    task {
        let! owner = setup fixture
        let! all = summary owner CaseListFilter.empty<string>
        Expect.equal all.Counts.Total 4L "Every visible lifecycle is counted"
        Expect.equal (counts Lifecycle.Active all.Counts.Lifecycles) 2L "Active within filter"
        Expect.equal (counts Lifecycle.Voided all.Counts.Lifecycles) 1L "Voided within filter"
        Expect.equal (counts Lifecycle.Erased all.Counts.Lifecycles) 1L "Erased within filter"
        Expect.equal (counts CaseStatus.Closed all.Counts.Statuses) 1L "Erased rows have no status"

        Expect.equal
            (counts CaseProgress.Decided all.Counts.Progress)
            2L
            "Both retained decisions count"

        Expect.equal
            (totals _.Claimed all)
            [ "EUR", "1999999999999999999.98"; "USD", "0.01" ]
            "Exact per-currency sums retain voided amounts and exclude erased amounts"

        Expect.equal
            (totals _.Payable all)
            [ "EUR", "1999999999999999999.98" ]
            "No decimal overflow or currency conversion"

        let! active =
            summary
                owner
                { CaseListFilter.empty<string> with
                    Lifecycles = [ Lifecycle.Active ]
                }

        Expect.equal active.Counts.Total 2L "Counts apply the current filter"

        Expect.equal
            (totals _.Claimed active)
            [ "EUR", maximum; "USD", "0.01" ]
            "Facets are not self-excluding"

        let mine =
            { CaseListFilter.empty<string> with
                Assignment = Some CaseAssignment.AssignedToMe
            }

        let! assigned = summary owner mine

        Expect.equal
            assigned.Counts.Total
            2L
            "Assigned to me filters the two explicitly assigned cases"

        Expect.equal
            (totals _.Payable assigned)
            [ "EUR", maximum ]
            "Factual responsibility filters payable totals"

        let! context = Service.context owner () token

        match context with
        | Outcome.Succeeded {
                                Requester = RequesterState.Active value
                            } ->
            Expect.isTrue value.HasScopedCases "Scoped read visibility remains independent"
        | _ -> failtest "Expected context"

        let! case =
            Service.get
                owner
                {
                    Target = (caseTarget fixture "TRIAGE-B")
                }
                token

        match case with
        | Outcome.Succeeded value ->
            Expect.isFalse value.Mine "Voided work is outside actionable Mine"

            Expect.equal
                (value.Work.Responsible |> Option.map _.ActorId)
                (Some(CaseFixtures.actorId (id fixture 1)))
                "Case detail preserves the recorded responsible person"
        | _ -> failtest "Expected assigned case"
    }

let private list actor filter cursor =
    task {
        let! result =
            Service.list
                actor
                {
                    Traversal = None
                    Page = { Limit = 1; AfterCursor = cursor }
                    Filter = filter
                }
                token

        match result with
        | Outcome.Succeeded value -> return value
        | _ -> return failtestf "Expected ordered worklist: %A" result
    }

let internal oldestPaging fixture =
    task {
        let! owner = setup fixture

        do! execute fixture owner 50 "TRIAGE-0" 0L "case.open" Map.empty
        do! execute fixture owner 51 "TRIAGE-E" 0L "case.open" Map.empty

        let filter =
            { CaseListFilter.empty<string> with
                Order = Some CaseListOrder.Received
            }

        let! first = list owner filter None
        let! second = list owner filter first.NextCursor
        let! third = list owner filter second.NextCursor
        let! fourth = list owner filter third.NextCursor
        let! fifth = list owner filter fourth.NextCursor
        let! sixth = list owner filter fifth.NextCursor
        let rows = [ first; second; third; fourth; fifth; sixth ] |> List.collect _.Items

        Expect.equal
            (rows |> List.map (fun row -> caseAlias fixture row.CaseId))
            (([ "TRIAGE-B"; "TRIAGE-C" ] |> List.sortBy (issuedCaseReference fixture))
             @ [ "TRIAGE-A" ]
             @ ([ "TRIAGE-0"; "TRIAGE-D"; "TRIAGE-E" ]
                |> List.sortBy (issuedCaseReference fixture)))
            "Dated rows precede active undated and erased rows across page boundaries"

        Expect.isNone sixth.NextCursor "The final active undated case completes the keyset"

        let! changed =
            Service.list
                owner
                {
                    Traversal = None
                    Page =
                        {
                            Limit = 1
                            AfterCursor = first.NextCursor
                        }
                    Filter =
                        { filter with
                            Assignment = Some CaseAssignment.AssignedToMe
                        }
                }
                token

        Expect.equal changed (Outcome.Rejected Refusal.InvalidCursor) "Assignment binds cursors"
    }

let internal contradictedGrantsFailClosed fixture =
    task {
        let! owner = setup fixture

        let service =
            PrincipalKey.service "https://issuer.example/" "triage-service"
            |> Result.defaultWith (string >> failtest)

        let! registered =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 100))
                        (service)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            ClaimGrind.TestSupport.DomainInputs.actorProfile
                        ))

                return! ApprovedService.executeSubmission (owner) submission (token)
            })

        let actorId =
            match (accepted registered).Subject with
            | ReceiptSubject.People value -> PeopleTargetDisclosure.actorId value.TargetActor
            | _ -> failtest "Expected people receipt"

        for number, scope in
            [
                101, GrantTarget.Installation
                102, (caseGrant fixture "TRIAGE-B")
                103, (caseGrant fixture "TRIAGE-C")
            ] do
            let! granted =
                grant
                    owner
                    (id fixture number)
                    service
                    {
                        Role = Role.CaseReader
                        Scope = scope
                    }
                    true

            acceptedPeople granted

        let viewer = core fixture service

        let mine =
            { CaseListFilter.empty<string> with
                Assignment = Some CaseAssignment.AssignedToMe
            }

        let! mineResult = summary viewer mine
        Expect.equal mineResult.Counts.Total 0L "A service read grant is never an assignment"

        let opened =
            { CaseListFilter.empty<string> with
                Statuses = [ CaseStatus.Opened ]
            }

        let! first = summary viewer opened
        Expect.equal first.Counts.Total 2L "The two opened cases are visible"
        // An inconsistent projection is injected through the real store port, without changing
        // any SQL constraint or authorization rule. The visibility safeguards must exclude it.
        let caseId = CaseFixtures.caseId (id fixture 21)

        let! altered =
            fixture.Store.Write
                {
                    WriteOperation.RequiresEncryption = false
                    Work =
                        fun tx ->
                            task {
                                let! actor = PeopleReads.findActor tx actorId
                                let! state = PersonAcquisition.principal tx actor.Value.Principal

                                let rows =
                                    state
                                    |> Option.get
                                    |> ProjectionRows.person
                                    |> Result.defaultWith (fun error -> failtestf "%A" error)

                                let grant =
                                    {
                                        ActorGrant.Role = Role.DataSteward
                                        Scope = Scope.Case caseId
                                    }

                                let! origin =
                                    LedgerReads.findOperation
                                        tx
                                        (CaseFixtures.operationId (ActorId.value actorId))

                                let acceptingPosition =
                                    origin |> Option.get |> _.Changes.Head.Stamp.Position

                                do!
                                    tx.ProjectPerson
                                        { rows with
                                            Grants = Map.add grant acceptingPosition rows.Grants
                                        }

                                return Verdict.Proceed()
                            }
                    Requester = ignore
                    CancellationToken = token
                }

        // Storage refuses the row: the change it cites grants no such role.
        Expect.equal
            altered
            (Error StoreFailure.Integrity)
            "Storage refuses a grant row its cited change does not record"

        // The row is planted with storage's own checks off, as an owner-level attacker could.
        let! planted =
            fixture.Forced
                "INSERT INTO claimgrind.grants(actor_id,role,case_id,granted_sequence,granted_effect_index) SELECT $1,'DATA_STEWARD',$2,operation_sequence,effect_index FROM claimgrind.ledger_effects WHERE part_kind='PERSON' AND part_id=$1 AND revision=1"
                [| (ActorId.value actorId :> obj); (CaseId.value caseId :> obj) |]

        Expect.equal planted 1 "The negative control plants one contradicting grant row"

        // The service's rows now contradict its accepted history. Its reads fail as integrity
        // faults rather than filtering around the injected role, and no write may name it.
        let integrity outcome message =
            match outcome with
            | Outcome.Failed CoreFault.StoreIntegrityError -> ()
            | other -> failtestf "%s: %A" message other

        let! filtered =
            Service.caseSummary viewer (CaseSummaryRequest.ungrouped opened) token

        integrity filtered "A triage summary refuses rows that contradict accepted history"

        let! denied =
            Service.get
                viewer
                {
                    Target = (caseTarget fixture "TRIAGE-B")
                }
                token

        integrity denied "A case read refuses rows that contradict accepted history"

        let! installationRevoked =
            ApprovedService.executeSubmission
                owner
                (ClaimGrind.TestSupport.Submissions.create
                    "people.revoke"
                    (id fixture 105)
                    (Binding.People(actorId, Revision.create 4L |> Option.get))
                    (ClaimGrind.TestSupport.Submissions.grant
                        {
                            Role = Role.CaseReader
                            Scope = GrantTarget.Installation
                        }))
                token

        match installationRevoked.Outcome with
        | ExecuteResult.Failed CoreFault.StoreIntegrityError -> ()
        | other -> failtestf "No write may name a person whose rows contradict history: %A" other
    }
