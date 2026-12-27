module ClaimGrind.TestSupport.RequesterAdmissionContract

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None
let private missing = CaseSelector.Reference "ADMISSION-MISSING"
let private malformed = CaseSelector.Reference "bad reference"

let private principal subject =
    PrincipalKey.human "https://issuer.example/" subject
    |> Result.defaultWith (string >> failtest)

let private code (pending: Task<Outcome<'value>>) =
    task {
        let! reply = pending

        return
            match reply with
            | Outcome.Rejected reason -> DiagnosticCodecs.code reason
            | other -> failtestf "Expected a refusal, got %A" other
    }

let private reads fixture core =
    [
        "case selector", (fun () -> code (Service.get core { Target = malformed } token))
        "case limit",
        (fun () ->
            code (Service.list core (Inputs.caseListPage { Limit = 0; AfterCursor = None }) token))
        "history selector",
        (fun () ->
            code (
                Service.timeline
                    core
                    {
                        Target = malformed
                        Limit = 10
                        AfterCursor = None
                        Filter = None
                    }
                    token
            ))
        "history limit",
        (fun () ->
            code (
                Service.timeline
                    core
                    {
                        Target = missing
                        Limit = 0
                        AfterCursor = None
                        Filter = None
                    }
                    token
            ))
        "assignee limit",
        (fun () ->
            code (
                Service.assignees
                    core
                    {
                        Target = missing
                        Limit = 0
                        AfterCursor = None
                    }
                    token
            ))
        "assignee selector",
        (fun () ->
            code (
                Service.assignees
                    core
                    {
                        Target = malformed
                        Limit = 10
                        AfterCursor = None
                    }
                    token
            ))
        "people limit",
        (fun () ->
            code (
                Service.actors
                    core
                    {
                        Text = None
                        Role = None
                        Limit = 0
                        AfterCursor = None
                    }
                    token
            ))
        "grants limit",
        (fun () ->
            code (
                Service.grants
                    core
                    {
                        ActorId = id fixture 80001
                        Limit = 0
                        AfterCursor = None
                    }
                    token
            ))
        "people history limit",
        (fun () ->
            code (
                Service.peopleHistory
                    core
                    {
                        TargetActorId = None
                        Limit = 0
                        AfterCursor = None
                    }
                    token
            ))
        "timeline selector",
        (fun () ->
            code (
                Service.timeline
                    core
                    {
                        Target = malformed
                        Filter = None
                        Limit = 10
                        AfterCursor = None
                    }
                    token
            ))
        "timeline limit",
        (fun () ->
            code (
                Service.timeline
                    core
                    {
                        Target = missing
                        Filter = None
                        Limit = 0
                        AfterCursor = None
                    }
                    token
            ))
        "reminder id",
        (fun () ->
            code (
                Service.reminder
                    core
                    {
                        Target = missing
                        ReminderId = Guid.Empty
                    }
                    token
            ))
        "reminder selector",
        (fun () ->
            code (
                Service.reminder
                    core
                    {
                        Target = malformed
                        ReminderId = id fixture 80002
                    }
                    token
            ))
        "reminder limit",
        (fun () ->
            code (
                Service.reminders
                    core
                    {
                        Traversal = None
                        Target = None
                        View = None
                        State = None
                        Kind = None
                        DeadlineOutcome = None
                        Due = None
                        Assignment = None
                        Text = None
                        Limit = 0
                        AfterCursor = None
                        IncludeInactive = None
                    }
                    token
            ))
        "reminder text",
        (fun () ->
            code (
                Service.reminders
                    core
                    {
                        Traversal = None
                        Target = None
                        View = None
                        State = None
                        Kind = None
                        DeadlineOutcome = None
                        Due = None
                        Assignment = None
                        Text = Some(String('x', 201))
                        Limit = 10
                        AfterCursor = None
                        IncludeInactive = None
                    }
                    token
            ))
        "timeline limit",
        (fun () ->
            code (
                Service.timeline
                    core
                    {
                        Target = missing
                        Limit = 0
                        AfterCursor = None
                        Filter = None
                    }
                    token
            ))
        "operation lookup id",
        (fun () ->
            task {
                let! reply = Service.operationGet core { OperationId = Guid.Empty } token
                return! code (Task.FromResult reply.Outcome)
            })
    ]

let internal malformedWrites fixture =
    [
        (personSubmission
            fixture.Store
            Guid.Empty
            (principal "new-person")
            None
            "people.register"
            (Submissions.profile DomainInputs.actorProfile))
            .GetAwaiter()
            .GetResult()
        (personSubmission
            fixture.Store
            (id fixture 80100)
            (principal "new-person")
            None
            "people.register"
            (Submissions.profile
                {
                    DisplayName = ""
                    Contact = None
                    DigestEmail = None
                }))
            .GetAwaiter()
            .GetResult()
        (ClaimGrind.TestSupport.Submissions.createRaw)
            "work.update"
            (id fixture 80101)
            (ClaimGrind.Application.Contracts.OperationBinding.Work((missing), (0L)))
            (ClaimGrind.TestSupport.Submissions.work (
                {
                    Responsible = WorkValue.Keep
                    Summary = WorkValue.Set ""
                }
            ))
        (ClaimGrind.TestSupport.Submissions.createRaw)
            "reminder.create"
            (id fixture 80102)
            (ClaimGrind.Application.Contracts.OperationBinding.Reminder((missing), None))
            (ClaimGrind.TestSupport.Submissions.reminderPlan ("") ("invalid"))
        (ClaimGrind.TestSupport.Submissions.createRaw)
            "reminder.complete"
            (id fixture 80103)
            (ClaimGrind.Application.Contracts.OperationBinding.Reminder(
                (missing),
                Some((Guid.Empty), (-1L))
            ))
            (Map.empty)
    ]

let private mutationCode core input =
    task {
        let! reply = ApprovedService.executeSubmission core input token

        return
            match reply.Outcome with
            | ExecuteResult.Rejected reason -> DiagnosticCodecs.code reason
            | other -> failtestf "Expected refused write, got %A" other
    }

let internal lifecycle fixture =
    task {
        let! owner = caseWorker fixture
        let authored = List.item 1 (malformedWrites fixture)
        let submission = (authored)
        let wire = Codec.encode Api.operationExecute.Input submission

        Expect.equal
            (Codec.decode Limits.MaximumRequestBytes Api.operationExecute.Input wire)
            (Ok submission)
            "The malformed profile is valid transport syntax and reaches Application admission"

        let disabled = principal "disabled-input-caller"
        let roleless = principal "roleless-input-caller"

        for index, target in List.indexed [ disabled; roleless ] do
            let! registered =
                (task {
                    let! submission =
                        ClaimGrind.TestSupport.StoreFixtures.personSubmission
                            (fixture.Store)
                            ((id fixture (80010 + index)))
                            (target)
                            (None)
                            "people.register"
                            (ClaimGrind.TestSupport.Submissions.profile (DomainInputs.actorProfile))

                    return! ApprovedService.executeSubmission (owner) submission (token)
                })

            acceptedPeople registered

        let! turnedOff =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 80012))
                        (disabled)
                        (None)
                        "people.disable"
                        (Map.empty)

                return! ApprovedService.executeSubmission (owner) submission (token)
            })

        acceptedPeople turnedOff

        for caller in [ principal "unknown-input-caller"; disabled; roleless ] do
            let current = core fixture caller

            for label, query in reads fixture current do
                let! actual = query ()

                Expect.equal
                    actual
                    "REQUESTER_NOT_ACTIVE"
                    (label + " must hide business validation from unavailable callers")

            for input in malformedWrites fixture do
                let! actual = mutationCode current input

                Expect.equal
                    actual
                    "REQUESTER_NOT_ACTIVE"
                    "Unavailable execute caller receives no business input detail"

                let! reply = Service.previewSubmission current input token
                let! actual = code (Task.FromResult reply.Outcome)

                Expect.equal
                    actual
                    "REQUESTER_NOT_ACTIVE"
                    "Unavailable preview caller receives no business input detail"

            for operation in [ id fixture 80200; Guid.Empty ] do
                let! reply = Service.operationGet current { OperationId = operation } token
                let! actual = code (Task.FromResult reply.Outcome)

                Expect.equal
                    actual
                    "REQUESTER_NOT_ACTIVE"
                    "Both absent valid and empty IDs retain requester privacy"

        for label, query in reads fixture owner do
            let! actual = query ()

            Expect.isTrue
                (actual <> "RESOURCE_UNAVAILABLE")
                (label + " retains authorized input diagnostics")

        for input in malformedWrites fixture do
            let! actual = mutationCode owner input

            Expect.equal
                actual
                "INVALID_INPUT"
                "Enabled authorized caller retains accumulated input issues"

            let! preview = Service.previewSubmission owner input token
            let! actual = code (Task.FromResult preview.Outcome)
            Expect.equal actual "INVALID_INPUT" "Enabled preview retains the same input diagnostics"


    }

let internal targetPrivacy fixture =
    task {
        let! owner = caseWorker fixture
        let reader = principal "scope-reader"

        let! registered =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 80300))
                        (reader)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (DomainInputs.actorProfile))

                return! ApprovedService.executeSubmission (owner) submission (token)
            })

        acceptedPeople registered

        let! opened =
            ApprovedService.executeSubmission
                owner
                (((request
                    (fixture)
                    (80301)
                    ("ADMISSION-READABLE")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))))
                token

        let parent = accepted opened |> caseReceipt

        let! other =
            ApprovedService.executeSubmission
                owner
                (((request
                    (fixture)
                    (80302)
                    ("ADMISSION-PRIVATE")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))))
                token

        accepted other |> ignore

        let! granted =
            grant
                owner
                (id fixture 80303)
                reader
                {
                    Role = Role.CaseReader
                    Scope = GrantTarget.caseId parent.CaseId
                }
                true

        acceptedPeople granted
        let core = core fixture reader

        for number, target, expected in
            [
                80304, "ADMISSION-READABLE", "NOT_AUTHORIZED"
                80305, "ADMISSION-PRIVATE", "RESOURCE_UNAVAILABLE"
                80306, "ADMISSION-MISSING", "RESOURCE_UNAVAILABLE"
            ] do
            let! actual =
                mutationCode
                    core
                    (((request
                        (fixture)
                        (number)
                        (target)
                        (1L)
                        "case.close"
                        (CaseTransitionInputs.closed))))

            Expect.equal
                actual
                expected
                "Registered caller's existing target/capability distinctions remain unchanged"
    }
