module ClaimGrind.IntegrationTests.DiagnosticEvidence

open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.TestSupport

open ClaimGrind.Json

open System
open System.Threading
open System.Text.Json
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.ApplicationFixtures


open ClaimGrind.IntegrationTests.DiagnosticWitnesses

let internal scalarEvidence () =
    task {
        let! _, fixture = fixture ()

        use _owned =
            { new System.IDisposable with
                member _.Dispose() = fixture.Dispose()
            }

        let! actor = caseWorker fixture
        let results = ResizeArray<_>()

        for index, request in scalarRequests fixture () |> List.indexed do
            // Distinct witnesses reserve distinct operation identities, including known business refusals.
            let pending =
                if request.OperationId = Guid.Empty then
                    request
                else
                    ClaimGrind.TestSupport.Submissions.withOperationId
                        (id fixture (100 + index))
                        (request)

            let! outcome = execute actor pending
            results.Add(refused outcome)

        let unknown =
            PrincipalKey.human "https://issuer.example/" "unknown-requester"
            |> Result.defaultWith (string >> failtest)

        let! blocked =
            execute (core fixture unknown) (openRequest fixture 479 "REACH-REQUESTER")

        results.Add(refused blocked)

        // Malformed existing-case acts now require the authoritative readable snapshot and capability.
        let! scalarCase = execute actor (openRequest fixture 480 "REACH-1")
        accepted scalarCase |> ignore

        let! scalarSteward =
            grant
                actor
                (id fixture 481)
                owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople scalarSteward

        for index, request in List.indexed (progressRequests fixture ()) do
            let! outcome =
                execute actor (Submissions.withOperationId (id fixture (482 + index)) request)

            results.Add(refused outcome)

        let! noErasureReview =
            execute
                actor
                (Submissions.createRaw
                    "case.erase"
                    (id fixture 489)
                    (OperationBinding.Case(caseTarget fixture "REACH-1", 1L, None))
                    Map.empty)

        results.Add(refused noErasureReview)

        let! workOpening = execute actor (openRequest fixture 490 "REACH-WORK")
        accepted workOpening |> ignore

        for request in workScalarRequests fixture () do
            let! outcome = ApprovedService.executeSubmission actor request ct
            results.Add(refused outcome)

        let target = caseTarget fixture "REACH-WORK"

        let work operation responsible summary =
            (ClaimGrind.TestSupport.Submissions.createRaw)
                "work.update"
                (id fixture operation)
                (ClaimGrind.Application.Contracts.OperationBinding.Work((target), (0L)))
                (ClaimGrind.TestSupport.Submissions.work (
                    {
                        Responsible = responsible
                        Summary = summary
                    }
                ))

        let reminder operation taskName selected values =
            Submissions.createRaw
                taskName
                (id fixture operation)
                (OperationBinding.Reminder((target), selected))
                values

        for request in
            [
                work 509 WorkValue.Keep WorkValue.Clear
                work
                    510
                    (WorkValue.Set(ActorId.format (CaseFixtures.actorId (id fixture 999))))
                    WorkValue.Keep
            ] do
            let! outcome = ApprovedService.executeSubmission actor request ct
            results.Add(refused outcome)

        let service =
            PrincipalKey.service "https://issuer.example/" "human-work-refusal"
            |> Result.defaultWith (string >> failtest)

        let! registration =
            personSubmission
                fixture.Store
                (id fixture 511)
                service
                None
                "people.register"
                (Submissions.profile DomainInputs.actorProfile)

        let! registered = ApprovedService.executeSubmission actor registration ct
        acceptedPeople registered

        let! assigned =
            grant
                actor
                (id fixture 512)
                service
                {
                    Role = Role.CaseHandler
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople assigned

        let! humanWork =
            ApprovedService.executeSubmission
                (core fixture service)
                (work 513 WorkValue.Keep (WorkValue.Set "Synthetic review"))
                ct

        results.Add(refused humanWork)

        let plan = Submissions.reminderPlan "Request report" "2027-01-01"

        let! planned =
            ApprovedService.executeSubmission
                actor
                (reminder (520) "reminder.create" (None) plan)
                ct

        accepted planned |> ignore

        for request in
            [
                reminder
                    (521)
                    "reminder.reopen"
                    (Some((id fixture 520), (1L)))
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.ReminderDueDate,
                            ClaimGrind.Application.Contracts.SubmissionValue.Text("2027-01-01")
                        ])
                reminder (522) "reminder.update" (Some((id fixture 520), (1L))) plan
            ] do
            let! outcome = ApprovedService.executeSubmission actor request ct
            results.Add(refused outcome)

        let! completed =
            ApprovedService.executeSubmission
                actor
                (reminder (523) "reminder.complete" (Some((id fixture 520), (1L))) (Map.empty))
                ct

        accepted completed |> ignore

        let! repeated =
            ApprovedService.executeSubmission
                actor
                (reminder (524) "reminder.complete" (Some((id fixture 520), (2L))) (Map.empty))
                ct

        results.Add(refused repeated)

        let! closed =
            execute
                actor
                (request
                    (fixture)
                    (525)
                    ("REACH-WORK")
                    (1L)
                    "case.close"
                    (CaseTransitionInputs.closed))

        accepted closed |> ignore

        let! inactive =
            ApprovedService.executeSubmission
                actor
                (reminder (526) "reminder.create" (None) plan)
                ct

        results.Add(refused inactive)

        let! voided =
            execute
                actor
                (request
                    (fixture)
                    (528)
                    ("REACH-WORK")
                    (2L)
                    "case.void"
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.Reason,
                            ClaimGrind.Application.Contracts.SubmissionValue.Text(
                                "Synthetic diagnostic state"
                            )
                        ]))

        accepted voided |> ignore

        let! blocked =
            ApprovedService.executeSubmission
                actor
                (reminder (529) "reminder.create" (None) plan)
                ct

        results.Add(refused blocked)
        return List.ofSeq results
    }


let internal stateScenarios () =
    let decided = "case.decide", Submissions.fields (DecisionInput.values decision)
    let closed = "case.close", CaseTransitionInputs.closed

    let voided =
        "case.void",
        Map.ofList
            [
                Submissions.input InputTarget.Reason, SubmissionValue.Text "Synthetic reason"
            ]

    let payment =
        "case.recordPayment",
        Submissions.fields (
            PaymentInput.values (
                DomainInputs.paymentFrom [ BusinessField.PaymentDate, "2026-08-20" ]
            )
        )

    let correct fields = "case.correct", fields

    let clearDecision =
        Map.ofList
            [
                Submissions.input (InputTarget.Group RecordGroup.Decision),
                SubmissionValue.Text "CLEAR"
            ]

    let registration =
        Submissions.updates (
            RegistrationUpdateInput.values (DomainInputs.registrationUpdate registration)
        )

    let decisionUpdate value =
        Submissions.updates (DecisionUpdateInput.values (DomainInputs.decisionUpdate value))

    [
        [], ("case.reviseDecision", decisionUpdate decision)
        [], ("case.reopen", CaseTransitionInputs.reopened)
        [ closed ], closed
        [ closed ], decided
        [ decided ], ("case.amendRegistration", registration)
        [ decided ], correct registration
        [ closed ], correct clearDecision
        [ voided ], payment
        [],
        ("case.removePayment",
         Map.ofList
             [
                 Submissions.input InputTarget.PaymentId,
                 SubmissionValue.Text "20000000-0000-7000-8000-000000000003"
             ])
        [], ("case.withdrawDecision", Map.empty)
        [ voided ], closed
        [ voided ], voided
        [],
        ("case.reinstate",
         Map.ofList
             [
                 Submissions.input InputTarget.Reason, SubmissionValue.Text "Synthetic reason"
             ])
        [ "case.erase", Map.empty ], closed
        [ decided; payment ], correct (decisionUpdate decision)
    ]

let internal stateEvidence () =
    task {
        let! _, fixture = fixture ()

        use _owned =
            { new System.IDisposable with
                member _.Dispose() = fixture.Dispose()
            }

        let! actor = caseWorker fixture

        let! granted =
            grant
                actor
                (id fixture 3)
                owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople granted
        let evidence = ResizeArray<_>()

        // Each scenario changes one case. Separate case references and operation numbers keep
        // those histories independent; the actor and installed database are common inputs.
        for scenario, (setup, (taskName, values)) in stateScenarios () |> List.indexed do
            let reference = $"REACH-STATE-{scenario}"
            let firstOperation = 100 + scenario * 64
            let! opening = execute actor (openRequest fixture firstOperation reference)
            accepted opening |> ignore

            for index, (setupTask, fields) in setup |> List.indexed do
                let! outcome =
                    execute
                        actor
                        (request
                            fixture
                            (firstOperation + index + 1)
                            reference
                            (int64 (index + 1))
                            setupTask
                            fields)

                accepted outcome |> ignore

            let! outcome =
                execute
                    actor
                    (request
                        fixture
                        (firstOperation + setup.Length + 1)
                        reference
                        (int64 (setup.Length + 1))
                        taskName
                        values)

            if taskName = "case.reopen" then
                match outcome.Outcome with
                | ExecuteResult.Rejected(Refusal.Case(CaseRefusal.NotOffered CaseRequirement.Closed)) ->
                    ()
                | _ -> failtest "Reopening an open case requires a closed case."

            evidence.Add(refused outcome)

        return List.ofSeq evidence
    }

let internal queryEvidence fixture actor =
    task {
        let! limit =
            (Service.list
                (actor: ServiceContext)
                ((ClaimGrind.TestSupport.Inputs.caseListPage ({ AfterCursor = None; Limit = 0 })))
                (ct))

        let! cursor =
            (Service.list
                actor
                ((ClaimGrind.TestSupport.Inputs.caseListPage (
                    { AfterCursor = Some "bad"; Limit = 1 }
                )))
                (ct))

        for number, reference in [ 1700, "TRAVERSAL-A"; 1701, "TRAVERSAL-B" ] do
            let! opened = execute actor (openRequest fixture number reference)
            accepted opened |> ignore

        let traversal: CaseListRequest =
            {
                Traversal = None
                Page = { AfterCursor = None; Limit = 1 }
                Filter = CaseListFilter.create [] [] [] (Some "CC-") (Some CaseListOrder.Reference)
            }

        let! first = Service.list actor traversal ct

        let continuation =
            match first with
            | Outcome.Succeeded page when page.NextCursor.IsSome -> page.NextCursor
            | other -> failtestf "Expected an authorized continuation: %A" other

        let! additional = execute actor (openRequest fixture 1702 "TRAVERSAL-C")
        accepted additional |> ignore

        let! stale =
            Service.list
                actor
                { traversal with
                    Page =
                        { traversal.Page with
                            AfterCursor = continuation
                        }
                }
                ct

        Expect.equal
            stale
            (Outcome.Rejected Refusal.TraversalChanged)
            "An accepted case changes the authorized traversal"

        let! missing =
            (Service.get
                actor
                ({
                    Target = caseTarget fixture "MISSING"
                })
                (ct))

        let range =
            { CaseListFilter.empty<string> with
                Dates =
                    Map.ofList
                        [
                            CaseDateFilter.ReceivedFrom, CalendarDate.ofDate (DateOnly(2026, 2, 2))
                            CaseDateFilter.ReceivedThrough,
                            CalendarDate.ofDate (DateOnly(2026, 2, 1))
                        ]
            }

        let! reversed =
            Service.list
                actor
                {
                    Traversal = None
                    Filter = range
                    Page = { AfterCursor = None; Limit = 1 }
                }
                ct

        Expect.equal
            reversed
            (Outcome.Rejected(Refusal.CaseDateRange CaseDateFilter.ReceivedThrough))
            "A Cases read reports the upper field on a reversed range"

        let! auditor =
            grant
                actor
                (id fixture 1703)
                owner
                {
                    Role = Role.Auditor
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople auditor

        let! reversedDisclosure =
            ApprovedService.disclosureTrail
                actor
                {
                    ActorId = None
                    CaseId = None
                    CaseReference = None
                    Kind = None
                    From = None
                    Until = None
                    FromDate = Some(CalendarDate.ofDate (DateOnly(2026, 2, 2)))
                    ThroughDate = Some(CalendarDate.ofDate (DateOnly(2026, 2, 1)))
                    AfterCursor = None
                    Limit = 1
                }
                ct

        Expect.equal
            reversedDisclosure
            (Outcome.Rejected Refusal.DisclosureDateRange)
            "The trail refuses an inverted business-date range"

        let evidence = ResizeArray<_>()

        for raw in [ ""; "x\u0000y"; " x"; "x\u0001y"; "x\u200by"; String('x', 101) ] do
            let request =
                {
                    Traversal = None
                    Page = { AfterCursor = None; Limit = 1 }
                    Filter =
                        CaseListFilter.create [] [] [] (Some raw) (Some CaseListOrder.Reference)
                }

            let! reply = Service.list actor request ct
            evidence.Add(queryRefused reply)

        return
            [
                queryRefused limit
                queryRefused cursor
                queryRefused stale
                queryRefused missing
                queryRefused reversed
                queryRefused reversedDisclosure
            ]
            @ List.ofSeq evidence
    }

let internal peopleEvidence fixture actor =
    task {
        let service =
            PrincipalKey.service "https://issuer.example/" "synthetic"
            |> Result.defaultWith (string >> failtest)

        let send n target taskName values =
            task {
                let! submission =
                    personSubmission fixture.Store (id fixture n) target None taskName values

                return! ApprovedService.executeSubmission (actor: ServiceContext) submission ct
            }

        let! registered =
            send 30 owner "people.register" (Submissions.profile DomainInputs.actorProfile)

        let! unapproved =
            task {
                let! submission =
                    personSubmission
                        fixture.Store
                        (id fixture 29)
                        service
                        None
                        "people.register"
                        (Submissions.profile DomainInputs.actorProfile)

                return! Service.executeSubmission actor submission ct
            }

        let! unknown = send 31 service "people.disable" Map.empty
        let! last = send 32 owner "people.disable" Map.empty

        let! admitted =
            send 33 service "people.register" (Submissions.profile DomainInputs.actorProfile)

        acceptedPeople admitted

        let! human =
            grant
                actor
                (id fixture 34)
                service
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        match human.Outcome with
        | ExecuteResult.Rejected(Refusal.People(PeopleRefusal.HumanPrincipalRequired grant)) ->
            Expect.equal grant.Role Role.DataSteward "Refusal names the restricted role"
            Expect.equal grant.Scope Scope.Installation "Refusal names the requested scope"
        | _ -> failtest "The service-account grant must refuse with its typed role and scope."

        let! scope =
            grant
                actor
                (id fixture 39)
                owner
                {
                    Role = Role.Owner
                    Scope = GrantTarget.caseId (CaseFixtures.caseId (id fixture 10))
                }
                true

        return
            [
                refused registered
                refused unapproved
                refused unknown
                refused last
                refused human
                refused scope
            ]
    }

let internal identityEvidence fixture actor =
    task {
        let pending = openRequest fixture 10 "REACH-1"
        let! opening = execute actor pending
        accepted opening |> ignore

        let! conflict =
            execute
                actor
                (request
                    fixture
                    10
                    "REACH-1"
                    0L
                    "case.open"
                    (Submissions.fields (
                        RegistrationInput.values (
                            DomainInputs.registrationWith
                                [ BusinessField.PolicyNumber, "Different claimant" ]
                                registration
                        )
                    )))

        let! revision =
            execute
                actor
                (request (fixture) (11) ("REACH-1") (2L) "case.close" (CaseTransitionInputs.closed))

        let reader =
            PrincipalKey.human "https://issuer.example/" "reader"
            |> Result.defaultWith (string >> failtest)

        let! registered =
            ((task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 35))
                        (reader)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            ClaimGrind.TestSupport.DomainInputs.actorProfile
                        ))

                return! ApprovedService.executeSubmission (actor) submission ((ct))
            }))

        acceptedPeople registered

        let! granted =
            grant
                actor
                (id fixture 36)
                reader
                {
                    Role = Role.CaseReader
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople granted

        let! stalePerson =
            personSubmission fixture.Store (id fixture 900101) reader None "people.enable" Map.empty

        let! changedProfile =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 900102))
                        (reader)
                        (None)
                        "people.setProfile"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            { DomainInputs.actorProfile with
                                DisplayName = "Revised witness name"
                            }
                        ))

                return! ApprovedService.executeSubmission (actor) submission (ct)
            })

        acceptedPeople changedProfile

        let! actorChanged = ApprovedService.executeSubmission actor ((stalePerson)) ct

        let! steward =
            grant
                actor
                (id fixture 900103)
                owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople steward
        let erase = request (fixture) (900104) ("REACH-1") (1L) "case.erase" (Map.empty)

        let! child =
            ApprovedService.executeSubmission
                actor
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "note.add"
                    (id fixture 900105)
                    (ClaimGrind.Application.Contracts.OperationBinding.Note(
                        (caseTarget fixture "REACH-1"),
                        None
                    ))
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.NoteText,
                            ClaimGrind.Application.Contracts.SubmissionValue.Text(
                                "Family review witness"
                            )
                        ]))
                ct

        accepted child |> ignore
        let! familyChanged = execute actor erase

        return
            [
                refused conflict
                refused revision
                refused actorChanged
                refused familyChanged
            ],
            reader
    }

let internal principalEvidence fixture (actor: ServiceContext) =
    task {
        let evidence = ResizeArray<_>()

        for index, (issuer, subject) in
            List.indexed
                [
                    "", "valid"
                    "https://issuer.example/", ""
                    "invalid", "valid"
                    "https://issuer.example/", String('x', 513)
                ] do
            let request =
                Submissions.createRaw
                    "people.register"
                    (id fixture (60 + index))
                    (OperationBinding.People(None, 0L))
                    (Submissions.profile DomainInputs.actorProfile
                     |> Map.add
                         (Submissions.input InputTarget.PrincipalKind)
                         (SubmissionValue.Text "HUMAN")
                     |> Map.add
                         (Submissions.input InputTarget.PrincipalIssuer)
                         (SubmissionValue.Text issuer)
                     |> Map.add
                         (Submissions.input InputTarget.PrincipalSubject)
                         (SubmissionValue.Text subject))

            let! outcome = (ApprovedService.executeSubmission actor ((request)) (ct))

            evidence.Add(refused outcome)

        return List.ofSeq evidence
    }

let private invalidTextSamples =
    [
        ""
        String(char 0xD800, 1)
        " padded"
        String('x', 201)
        "x\u0001y"
        "x\u200by"
    ]

let private profileAndDirectoryEvidence fixture actor =
    task {
        let results = ResizeArray<_>()

        let target =
            PrincipalKey.human "https://issuer.example/" "profile-diagnostics"
            |> Result.defaultWith (string >> failtest)

        for index, raw in List.indexed invalidTextSamples do
            for contact in [ false; true ] do
                let profile =
                    if contact then
                        {
                            ActorProfileInput.DisplayName = "Valid name"
                            DigestEmail = None
                            Contact = Some raw
                        }
                    else
                        {
                            ActorProfileInput.DisplayName = raw
                            DigestEmail = None
                            Contact = None
                        }

                let! reply =
                    (task {
                        let! submission =
                            ClaimGrind.TestSupport.StoreFixtures.personSubmission
                                (fixture.Store)
                                ((id fixture (600 + index * 2 + (if contact then 1 else 0))))
                                (target)
                                (None)
                                "people.register"
                                (ClaimGrind.TestSupport.Submissions.profile (profile))

                        return! ApprovedService.executeSubmission (actor) submission (ct)
                    })

                results.Add(refused reply)

            let! reply =
                Service.actors
                    actor
                    {
                        ActorListRequest.Text = Some raw
                        Role = None
                        AfterCursor = None
                        Limit = 10
                    }
                    ct

            results.Add(queryRefused reply)

        let assignment =
            {
                Role = Role.CaseReader
                Scope = GrantTarget.Installation
            }

        for index, grants in
            List.indexed [ []; List.replicate 49 assignment; [ assignment; assignment ] ] do
            let! reply =
                (task {
                    let! submission =
                        ClaimGrind.TestSupport.StoreFixtures.personSubmission
                            (fixture.Store)
                            ((id fixture (650 + index)))
                            (target)
                            (None)
                            "people.admit"
                            (ClaimGrind.TestSupport.Submissions.profile (DomainInputs.actorProfile)
                             |> Map.add
                                 (TaskInputId.Target InputTarget.Grants)
                                 (ClaimGrind.Application.Contracts.SubmissionValue.Rows(
                                     (grants) |> List.map ClaimGrind.TestSupport.Submissions.grant
                                 )))

                    return! ApprovedService.executeSubmission (actor) submission (ct)
                })

            results.Add(refused reply)

        return List.ofSeq results
    }

let internal boundaryEvidence () =
    task {
        let! database, fixture = fixture ()

        use _owned =
            { new System.IDisposable with
                member _.Dispose() = fixture.Dispose()
            }

        let! actor = caseWorker fixture
        let! identity, reader = identityEvidence fixture actor

        let! denied =
            execute
                (core fixture reader)
                (request (fixture) (37) ("REACH-1") (1L) "case.close" (CaseTransitionInputs.closed))

        let! queries = queryEvidence fixture actor
        let! people = peopleEvidence fixture actor
        let! principals = principalEvidence fixture actor
        let! profiles = profileAndDirectoryEvidence fixture actor

        let expired = Guid.CreateVersion7(DateTimeOffset.UtcNow.AddMinutes(-11.))

        let pending =
            ClaimGrind.TestSupport.Submissions.withOperationId
                (expired)
                (request (fixture) (42) ("REACH-1") (1L) "case.close" (CaseTransitionInputs.closed))

        let! outOfWindow = execute actor pending
        let! confirmed = Service.operationGet actor { OperationId = expired } ct

        Expect.equal
            confirmed.Outcome
            (Outcome.Succeeded OperationLookupResult.NotAccepted)
            "Real lookup commits final absence"

        let! behindFrontier = execute actor pending

        let! maintenance =
            MaintenanceChanges.change
                database.AdminSource
                database.MasterKey
                (MaintenanceChange.Acquire(
                    0L,
                    System.Guid.Parse "10000000-0000-4000-8000-000000000099"
                ))
                ct

        Expect.isTrue maintenance.State.Active "The owner explicitly pauses actual register writes"

        let! paused =
            execute
                actor
                (request (fixture) (80) ("REACH-1") (1L) "case.close" (CaseTransitionInputs.closed))

        return
            identity
            @ [ refused denied; refused outOfWindow; refused behindFrontier; refused paused ]
            @ queries
            @ people
            @ principals
            @ profiles
    }
