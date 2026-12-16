module ClaimGrind.Tests.PeopleInteractiveReviewTests

open System
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Cli
open ClaimGrind.TestSupport

let private operation = Guid.Parse "6f91c638-a33f-793d-9a32-000000000001"

let private actor = Guid.Parse "10000000-0000-7000-8000-000000000001"
let private baseWords verb = [ "people"; verb; actor.ToString("D") ]

let private command (submission: OperationSubmission) = submission

let private targetActor =
    let actor = CliReplyFixtures.receipt.RecordedBy |> AuthorityRef.actor |> Option.get

    { actor with
        DisplayName = DisplayName.Named(DomainInputs.name "Current person")
    }

let private profile =
    ActorProfile.parse
        {
            DisplayName = "Current person"
            DigestEmail = None
            Contact = None
        }
    |> CaseBuilders.accepted

let private run words (answer: string option) =
    let calls = ResizeArray<Invocation>()
    let output = StringBuilder()
    let mutable ids = 0

    let console: InteractiveConsole =
        {
            IsInteractive = true
            ReadLine = fun () -> answer
            Write = fun bytes -> output.Append(Encoding.UTF8.GetString(bytes: byte array)) |> ignore
        }

    let response frame (endpoint: Endpoint<'input, 'output>) (value: 'output) =
        CliReply.result frame (endpoint.Output.Write value) |> CaseBuilders.accepted

    let transport: InteractiveTransport =
        {
            Exchange =
                fun frame _ ->
                    calls.Add frame

                    let reply =
                        if (Frames.endpoint frame).Id = Api.context.Id then
                            response frame Api.context (ResponseExamples.defaultHuman Api.context)
                        elif (Frames.endpoint frame).Id = Api.peopleGrants.Id then
                            let person =
                                {
                                    ActorReviewItem.Actor = targetActor
                                    Principal =
                                        PrincipalKey.human "https://intent.example/" "person"
                                        |> CaseBuilders.accepted
                                    Contact = None
                                    State = AccountState.Active
                                    Roles = []
                                    ResponsibleCases = None
                                }

                            response
                                frame
                                Api.peopleGrants
                                (RepresentationReply.Human(
                                    HumanReplies.read
                                        PersonScreen.document
                                        (Outcome.Succeeded
                                            {
                                                Revision = Revision.first
                                                Controls =
                                                    [
                                                        "people.setProfile"
                                                        "people.disable"
                                                        "people.eraseProfile"
                                                    ]
                                                    |> List.map (fun task ->
                                                        let seeds =
                                                            if task = "people.setProfile" then
                                                                Map.ofList
                                                                    [
                                                                        TaskInputId.Target
                                                                            InputTarget
                                                                                .ProfileDisplayName,
                                                                        InputValue.Text
                                                                            "Current person"
                                                                    ]
                                                            else
                                                                Map.empty

                                                        Inputs.offeredTask
                                                            task
                                                            (Binding.People(
                                                                ActorId.create actor |> Option.get,
                                                                Revision.first
                                                            ))
                                                            seeds)
                                                Basis = DomainInputs.workBasis
                                                Actor = person
                                                Offers =
                                                    [
                                                        (TaskId.ofLiteral "people.setProfile")
                                                        (TaskId.ofLiteral "people.disable")
                                                        (TaskId.ofLiteral "people.eraseProfile")
                                                    ]
                                                CanTerminateSessions = false
                                                ProfileSeed =
                                                    Some
                                                        {
                                                            DisplayName = "Current person"
                                                            DigestEmail = None
                                                            Contact = None
                                                        }
                                                Items = []
                                                NextCursor = None
                                            })
                                ))
                        elif (Frames.endpoint frame).Id = Api.operationPreview.Id then
                            let request =
                                (Frames.value Api.operationPreview >> Option.map command) frame
                                |> Option.get

                            let people = request

                            let afterProfile, enabled =
                                match TaskId.token people.Task with
                                | "people.setProfile" ->
                                    let text target =
                                        people.Envelope.Inputs[TaskInputId.Target target]
                                        |> function
                                            | SubmissionValue.Text text -> text
                                            | _ -> failtest "Text expected"

                                    Some(
                                        ActorProfile.parse
                                            {
                                                DisplayName = text InputTarget.ProfileDisplayName
                                                DigestEmail = None
                                                Contact = None
                                            }
                                        |> CaseBuilders.accepted
                                    ),
                                    true
                                | "people.disable" -> Some profile, false
                                | "people.eraseProfile" -> None, true
                                | _ -> failtest "Unexpected person task"

                            let change before after =
                                if before = after then
                                    None
                                else
                                    Some
                                        {
                                            ValueChange.Before = before
                                            After = after
                                        }

                            let description =
                                {
                                    PersonPartDescription.Profiles =
                                        {
                                            Before = Some profile
                                            After = afterProfile
                                        }
                                    Principal = None
                                    Enabled = change (Some true) (Some enabled)
                                    ProfilePresent = change (Some true) (Some afterProfile.IsSome)
                                    DisplayName =
                                        change
                                            (Some profile.DisplayName)
                                            (afterProfile |> Option.map _.DisplayName)
                                    DigestEmail = None
                                    Contact = None
                                    Grants = []
                                }

                            let review =
                                {
                                    OperationReview.ChangesOwnSignInIdentity = false
                                    PaymentPayees = []
                                    ReviewFacts = []
                                    PaymentCurrencyMismatch = None
                                    AttachmentNameChange = None
                                    PeopleAccess = None
                                    Task = people.Task
                                    Binding = (Submissions.command people).Binding
                                    Opening = None
                                    Target = ReviewTarget.Person(Some targetActor)
                                    References = { Actors = [ targetActor ]; Cases = [] }
                                    Context =
                                        {
                                            ProductVersion = "fixture"
                                            Basis = DomainInputs.workBasis
                                        }
                                    Changes =
                                        [
                                            {
                                                PartId = actor
                                                Revision = Revision.create 2L |> Option.get
                                                Description = PartDescription.Person description
                                            }
                                        ]
                                }

                            response
                                frame
                                Api.operationPreview
                                (RepresentationReply.Human(
                                    HumanReplies.previewSubmission
                                        (Frames.value Api.operationPreview frame |> Option.get)
                                        {
                                            PreviewReply.OperationId = people.OperationId
                                            Outcome = Outcome.Succeeded(Previewed.Reviewed(review))
                                        }
                                ))
                        elif (Frames.endpoint frame).Id = Api.operationExecute.Id then
                            let request =
                                (Frames.value Api.operationExecute >> Option.map command) frame
                                |> Option.get

                            let people = request
                            let kind = people.Task

                            let receipt =
                                { CliReplyFixtures.receipt with
                                    OperationId = CaseFixtures.operationId people.OperationId
                                    Subject =
                                        ReceiptSubject.People
                                            {
                                                RestrictedGrants = []
                                                Act = kind
                                                Grants = []
                                                TargetActor =
                                                    PeopleTargetDisclosure.Disclosed targetActor
                                                Effects =
                                                    [
                                                        {
                                                            AssignmentChanged = None
                                                            Act = kind
                                                            Id =
                                                                EffectId.create
                                                                    (CaseFixtures.operationId
                                                                        people.OperationId)
                                                                    0
                                                                |> Option.get
                                                            Position =
                                                                EffectPosition.create
                                                                    CliReplyFixtures.receipt
                                                                        .Position.Sequence
                                                                    0
                                                                |> Option.get
                                                        }
                                                    ]
                                            }
                                }

                            response
                                frame
                                Api.operationExecute
                                (RepresentationReply.Human(
                                    HumanReplies.execute
                                        {
                                            ExecuteReply.OperationId = people.OperationId
                                            Outcome = ExecuteResult.Accepted(receipt)
                                        }
                                ))
                        else
                            failtest "Unexpected exchange"

                    Task.FromResult reply
            Deliver =
                fun frame reply ->
                    output.Append(
                        ReplyText.bytesFor
                            (RenderingContext.forLanguage "en")
                            (Some frame)
                            reply.Frame
                        |> Encoding.UTF8.GetString
                    )
                    |> ignore
        }

    let draft =
        InteractiveReview.prepare console words
        |> CaseBuilders.accepted
        |> Option.defaultWith (fun () -> failtest "Expected interactive draft")

    let code =
        InteractiveReview.run
            (fun () ->
                ids <- ids + 1
                operation)
            console
            transport
            draft
            CancellationToken.None
        |> _.GetAwaiter().GetResult()

    code, List.ofSeq calls, output.ToString(), ids

[<Tests>]
let tests =
    testList
        "interactive people and offline intent"
        [
            testCase "explicit automation preconditions bypass interactive acquisition" (fun () ->
                let console =
                    {
                        IsInteractive = true
                        ReadLine = (fun () -> None)
                        Write = ignore
                    }

                for words in
                    [
                        baseWords "disable" @ [ "--expected-revision"; "2" ]
                        [
                            "case"
                            "erase"
                            "CC-55KW-SSJ4-8HMS-G1BH-73"
                            "--expected-revision"
                            "1"
                            "--erasure-review-token"
                            "synthetic-review"
                            "--confirm"
                            "CC-55KW-SSJ4-8HMS-G1BH-73"
                        ]
                    ] do
                    Expect.isNone
                        (InteractiveReview.prepare console words |> CaseBuilders.accepted)
                        "Explicit preconditions use the ordinary automation grammar"

                let prepared =
                    Grammar.prepare
                        (fun () -> operation.ToString("D"))
                        (baseWords "disable" @ [ "--expected-revision"; "2" ])
                    |> CaseBuilders.accepted

                let input = Frames.value Api.operationExecute prepared.Invocation |> Option.get

                Expect.equal
                    input.Envelope.Binding
                    (OperationBinding.People(Some actor, 2L))
                    "An explicit revision remains unchanged")
            testCase "ordinary people previews then executes identical ID and bytes" (fun () ->
                let code, calls, text, ids =
                    run (baseWords "set-profile" @ [ "--name"; "Changed person" ]) (Some "yes")

                Expect.equal code 0 "Accepted"

                Expect.equal
                    (calls |> List.map (Frames.endpoint >> _.Token))
                    [ "context"; "people.grants"; "operation.preview"; "operation.execute" ]
                    "The person read supplies the ready binding before preview"

                Expect.equal ids 1 "Allocate only one ID after valid syntax"

                Expect.equal
                    (calls
                     |> List.find (fun frame ->
                         (Frames.endpoint frame).Token = "operation.preview")
                     |> Frames.inputBytes)
                    (calls
                     |> List.find (fun frame ->
                         (Frames.endpoint frame).Token = "operation.execute")
                     |> Frames.inputBytes)
                    "The exact reviewed request is executed"

                Expect.stringContains text "Current person" "The target has its core current name")
            testCase "stewardship statement is shown and decline never writes" (fun () ->
                let code, calls, text, _ = run (baseWords "disable") (Some "no")
                Expect.equal code 130 "Decline has the cancellation exit status"

                Expect.equal
                    (calls |> List.map (Frames.endpoint >> _.Token))
                    [ "context"; "people.grants"; "operation.preview" ]
                    "No mutation"

                let key = PresentationKeys.consequence ((TaskId.ofLiteral "people.disable"))

                Expect.stringContains
                    text
                    (MessageCatalogs.render "en" key Map.empty)
                    "Core consequence statement is retained"

                Expect.stringContains text "Not recorded." "Clear decline output")
            testCase "profile erasure requires exact operation target rather than yes" (fun () ->
                for answer, expectedWrites in
                    [
                        Some "yes", 0
                        None, 0
                        Some(operation.ToString("D") + " "), 0
                        Some(operation.ToString("D")), 1
                    ] do
                    let code, calls, text, _ = run (baseWords "erase-profile") answer

                    Expect.equal
                        code
                        (if expectedWrites = 1 then 0 else 130)
                        "Exit identifies execution or decline"

                    Expect.equal
                        (calls
                         |> List.filter (fun frame ->
                             (Frames.endpoint frame).Id = Api.operationExecute.Id)
                         |> List.length)
                        expectedWrites
                        "Only exact typed ID permits execution"

                    Expect.stringContains
                        text
                        ("Type " + operation.ToString("D") + " to confirm:")
                        "Exact target prompt")
            testCase
                "offline case work reminder and people drafts refuse malformed values"
                (fun () ->
                    let invalid =
                        [
                            [
                                "case"
                                "amend-registration"
                                "CC-NVJN-9VCD-PZVY-CKAX-07"
                                "--policy-number"
                                ""
                            ]
                            [
                                "work"
                                "update"
                                "CC-NVJN-9VCD-PZVY-CKAX-07"
                                "--handling-summary"
                                ""
                            ]
                            [
                                "reminder"
                                "add"
                                "CC-NVJN-9VCD-PZVY-CKAX-07"
                                "--action"
                                ""
                                "--due"
                                "2026-11-04"
                            ]
                            baseWords "set-profile" @ [ "--name"; "" ]
                        ]

                    for words in invalid do
                        let draft =
                            Grammar.prepareOffline (words @ [ "--dry-run" ])
                            |> Result.defaultWith (fun error ->
                                failtestf "Offline grammar: %A" error)
                            |> Option.defaultWith (fun () -> failtest "Expected an offline draft")

                        Expect.isSome draft.Issues "Authored input fails field admission"
                        Expect.isEmpty draft.Bytes "No request is emitted for a field refusal")
            testCase
                "supplied invalid intent metadata still fails without fabricating missing metadata"
                (fun () ->
                    let valid: SubmissionEnvelope<int64 option, Guid option> =
                        {
                            OperationId = None
                            Task = TaskId.ofLiteral "case.close"
                            Binding =
                                OperationBinding.Case(
                                    CaseSelector.Reference "CC-NVJN-9VCD-PZVY-CKAX-07",
                                    None,
                                    None
                                )
                            Inputs =
                                Map.ofList
                                    [
                                        Submissions.field BusinessField.Outcome,
                                        SubmissionValue.Text "OTHER"
                                    ]
                        }

                    Expect.equal
                        (OperationSubmission.syntaxDraft valid)
                        (Ok None)
                        "Absent identity and revision remain absent"

                    let invalid =
                        { valid with
                            OperationId = Some Guid.Empty
                            Binding =
                                OperationBinding.Case(
                                    CaseSelector.Reference "CC-NVJN-9VCD-PZVY-CKAX-07",
                                    Some -1L,
                                    None
                                )
                        }

                    let issues =
                        OperationSubmission.syntaxDraft invalid
                        |> CaseBuilders.accepted
                        |> Option.get
                        |> InputIssues.toList

                    Expect.equal
                        (issues |> List.map _.Target)
                        [ InputTarget.OperationId; InputTarget.ExpectedRevision ]
                        "Supplied metadata checks accumulate in canonical order")
        ]
