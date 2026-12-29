module ClaimGrind.Tests.OutcomeContractScenarios

open ClaimGrind.Cli

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

open System
open System.Text
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open Hedgehog
open Hedgehog.FSharp
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Tests.CaseBuilders
open ClaimGrind.Tests.ContractScenarioInputs


[<NoEquality; NoComparison>]
type internal ActionExpectation =
    {
        Refusal: Refusal
        Action: RecommendedAction
        Token: string
        Field: string option
        Revision: int64 option
    }

let internal contextCodec () =
    admitted
        Api.context.Output
        (RepresentationReply.Data(
            Outcome.Succeeded
                {
                    TerminationScope = None
                    SignInRetryAt = None
                    Requester =
                        RequesterState.Active
                            {
                                InstallationId =
                                    System.Guid.Parse "90000000-0000-7000-8000-000000000001"
                                Runtime =
                                    {
                                        ProductVersion = "0.10.0"
                                        Basis =
                                            {
                                                ObservedAt =
                                                    System.DateTimeOffset(
                                                        today.ToDateTime(System.TimeOnly.MinValue),
                                                        System.TimeSpan.Zero
                                                    )
                                                BusinessDate = today
                                                TimeZoneId = "Etc/UTC"
                                            }
                                    }
                                ActorId =
                                    ActorId.create (
                                        System.Guid.Parse "10000000-0000-7000-8000-000000000001"
                                    )
                                    |> Option.get
                                Issuer = "https://issuer.example/"
                                Roles =
                                    [
                                        {
                                            Role = Role.Owner
                                            Installation = true
                                            CaseCount = 0L
                                        }
                                    ]
                                Self =
                                    ClaimGrind.TestSupport.DomainInputs.actorReference (
                                        CaseFixtures.actorId (
                                            System.Guid.Parse "10000000-0000-7000-8000-000000000001"
                                        )
                                    )
                                HasScopedCases = false
                                AuthorityVersion = 1L
                                Maintenance = RegisterMaintenance.initial
                                Capability = []
                                View = []
                                Offers = []
                            }
                }
        ))

    |> ignore

let internal queryCodecs () =
    let snapshot = familySnapshot (opened ())

    for view in
        [
            snapshot
            { snapshot with
                State = ClaimGrind.Domain.CaseState.Erased
            }
        ] do
        admitted
            Api.caseGet.Output
            (RepresentationReply.Data(
                Outcome.Succeeded
                    {
                        Parties = []
                        PartyOffers = []
                        RelatedCases = RelatedCaseLinks.empty
                        FamilySequence = Sequence.create 1L |> Option.get
                        ErasureReviewToken = None
                        LatestPayments = []
                        PaymentPayees = []
                        Mine = false
                        Work = Inputs.workView view.State
                        Disposition = None
                        NextReminders = []
                        Notes =
                            {
                                Items = []
                                Count = 0L
                                CanAdd = false
                            }
                        ChangedAt = DomainInputs.workBasis.ObservedAt
                        RecordedBy = ClaimGrind.TestSupport.ResponseExamples.caseRead.RecordedBy
                        Stages = DomainInputs.stageDisplay view.State
                        Snapshot = view
                        Headline =
                            if view.State = ClaimGrind.Domain.CaseState.Erased then
                                CaseHeadline.Erased
                            else
                                CaseHeadline.Undecided
                        Attention = []
                        Advice = Inputs.caseAdvice view.State
                    }
            ))

        |> ignore

    admitted
        Api.caseList.Output
        (RepresentationReply.Data(
            Outcome.Succeeded
                {
                    ViewCounts = []
                    Basis = DomainInputs.workBasis
                    ListChanged = false
                    Items = []
                    NextCursor = None
                    Offers = []
                    AuthorizedScopeEmpty = false
                    ExactReference = None
                    Order = CaseListOrder.Recent
                    WrongReferenceCheckDigits = false
                }
        ))

    |> ignore

    admitted
        Api.caseTimeline.Output
        (RepresentationReply.Data(
            Outcome.Succeeded
                {
                    Disclosure = HistoryDisclosure.Full
                    AttachmentDisclosure = Sequence.zero
                    CaseId = CaseFixtures.caseId id
                    Reference = CaseFixtures.reference "CC-216H-P98S-25MQ-ABXK-91"
                    Basis = DomainInputs.workBasis
                    Items = []
                    NextCursor = None
                }
        ))

    |> ignore

    admitted
        Api.operationGet.Output
        (RepresentationReply.Data
            {
                OperationReply.OperationId = id
                Outcome = Outcome.Succeeded(OperationLookupResult.Accepted(people, false))
            })

    |> ignore

    admitted
        Api.peopleList.Output
        (RepresentationReply.Data(
            Outcome.Succeeded
                {
                    Basis = DomainInputs.workBasis
                    Items = []
                    NextCursor = None
                }
        ))

    |> ignore


let internal executeOutcomes () =
    for receiptValue in [ receipt; people ] do
        for outcome, exit in
            [
                ExecuteResult.Accepted(receiptValue), 0
                ExecuteResult.AlreadyAccepted(receiptValue), 0
                ExecuteResult.Rejected(
                    Refusal.Access(AccessRefusal.NotAuthorized Capability.Steward)
                ),
                2
                ExecuteResult.Failed CoreFault.StoreUnavailable, 3
                ExecuteResult.OutcomeUnknown, 4
            ] do
            let reply: ExecuteReply =
                {

                    OperationId = id
                    Outcome = outcome
                }

            admitted Api.operationExecute.Output (RepresentationReply.Data reply) |> ignore

            let frame: ClaimGrind.Cli.FrameReply =
                {
                    Endpoint =
                        Some(EndpointId.Actor(ActorEndpoint.Operation OperationEndpoint.Execute))
                    OperationId = Some id
                    Delivery =
                        if exit = 4 then
                            DeliveryState.Uncertain
                        else
                            DeliveryState.Delivered
                    Result =
                        FrameResult.Reply(
                            ClaimGrind.Tests.CliReplies.ofData Api.operationExecute reply
                        )
                }

            Expect.equal
                (ClaimGrind.Cli.Frames.decode (ClaimGrind.Cli.Frames.encode frame)
                 |> Result.map CliReplies.frameFacts)
                (Ok(CliReplies.frameFacts frame))
                "CLI frames share mutation outcomes"

            Expect.equal
                (ClaimGrind.Cli.Frames.exitCode frame)
                exit
                "Mutation scope preserves exit semantics"

let internal disclosures () =
    for snapshot, tag in
        [ SnapshotDisclosure.Withheld, "WITHHELD"; SnapshotDisclosure.Erased, "ERASED" ] do
        let value =
            { receipt with
                Subject =
                    ClaimGrind.Application.Contracts.ReceiptSubject.Case
                        {
                            CaseId =
                                CaseFixtures.caseId (
                                    System.Guid.Parse "20000000-0000-7000-8000-000000000001"
                                )
                            Reference = CaseFixtures.reference "CC-ZQ16-FT6R-54T8-E39K-67"
                            Revision = CaseFixtures.revision 1L
                            Act = (TaskId.ofLiteral "case.open")
                            Snapshot = snapshot
                        }
            }

        let result =
            admitted
                Api.operationGet.Output
                (RepresentationReply.Data
                    {
                        OperationReply.OperationId = id
                        Outcome = Outcome.Succeeded(OperationLookupResult.Accepted(value, true))
                    })

        Expect.equal
            (result
                .GetProperty("outcome")
                .GetProperty("data")
                .GetProperty("receipt")
                .GetProperty("subject")
                .GetProperty("snapshot")
                .GetProperty("kind")
                .GetString())
            tag
            "Disclosure remains explicit"

let internal previewCodecs () =
    let review =
        match ResponseExamples.preview.Outcome with
        | Outcome.Succeeded(Previewed.Reviewed review) -> review
        | other -> failtestf "Expected review fixture, got %A" other

    for value in
        [
            (Previewed.Reviewed >> Outcome.Succeeded) review
            (Previewed.AlreadyAccepted >> Outcome.Succeeded) receipt
            Outcome.Rejected(
                ClaimGrind.Domain.Refusal.Access(AccessRefusal.NotAuthorized Capability.Steward)
            )
            Outcome.Failed CoreFault.StoreIntegrityError
        ] do
        admitted
            Api.operationPreview.Output
            (RepresentationReply.Data
                {
                    PreviewReply.OperationId = id
                    Outcome = value
                })
        |> ignore

let internal diagnostics () =
    for fault, _ in CoreFault.all do
        admitted Api.caseGet.Output (RepresentationReply.Data(Outcome.Failed fault))
        |> ignore

    for value, expectedCode in
        [
            ClaimGrind.Domain.Refusal.InvalidCursor, "INVALID_CURSOR"
            (ClaimGrind.Domain.Refusal.People PeopleRefusal.LastOwner), "LAST_OWNER"
            (ClaimGrind.Domain.Refusal.Access(AccessRefusal.NotAuthorized Capability.Steward)),
            "NOT_AUTHORIZED"
            (ClaimGrind.Domain.Refusal.Access AccessRefusal.ResourceUnavailable),
            "RESOURCE_UNAVAILABLE"
        ] do
        let result =
            admitted Api.caseGet.Output (RepresentationReply.Data(Outcome.Rejected value))

        Expect.equal
            (result.GetProperty("outcome").GetProperty("rejection").GetProperty("code").GetString())
            expectedCode
            "The refusal carries its stable code"

    let requiresClosure = Refusal.Case(CaseRefusal.NotOffered CaseRequirement.Closed)

    let result =
        admitted Api.caseGet.Output (RepresentationReply.Data(Outcome.Rejected requiresClosure))

    let refusal = result.GetProperty("outcome").GetProperty("rejection")
    Expect.equal (refusal.GetProperty("code").GetString()) "NOT_OFFERED" "Stable refusal code"
    Expect.equal (refusal.GetProperty("requirement").GetString()) "CLOSED" "The case must be closed"
    Expect.isFalse (refusal.TryGetProperty("state") |> fst) "The wire omits the payment headline"

let internal actionExpectations =
    [
        {
            Refusal = (Refusal.invalidInput (InputTarget.Reason, Violation.TextRequired))
            Action = RecommendedAction.CorrectInput
            Token = "CORRECT_INPUT"
            Field = Some "reason"
            Revision = None
        }
        {
            Refusal = Refusal.invalidInput (InputTarget.Limit, Violation.PageLimitRange 50)
            Action = RecommendedAction.CorrectInput
            Token = "CORRECT_INPUT"
            Field = Some "limit"
            Revision = None
        }
        {
            Refusal = ClaimGrind.Domain.Refusal.InvalidCursor
            Action = RecommendedAction.ReadCurrent
            Token = "READ_CURRENT"
            Field = Some "cursor"
            Revision = None
        }
        {
            Refusal =
                Refusal.RevisionConflict(
                    RevisionConflictInfo.at (CaseFixtures.revision 7L)
                    |> RevisionConflictInfo.explain ConflictChanges.Withheld
                )
            Action = RecommendedAction.ReviewLatest
            Token = "REVIEW_LATEST"
            Field = None
            Revision = Some 7L
        }

    ]

let internal actionEnums () =
    for expectation in actionExpectations do
        let refusal = expectation.Refusal
        let expected = expectation.Action

        Expect.equal
            refusal.Action
            expected
            "Input correction and current-state recovery are distinct"

let internal diagnosticRevisions () =
    let reason =
        Refusal.RevisionConflict(
            RevisionConflictInfo.at (CaseFixtures.revision 0L)
            |> RevisionConflictInfo.explain ConflictChanges.Withheld
        )

    let codec = DiagnosticCodecs.diagnostic

    Expect.equal
        (Codec.encode codec reason |> Codec.decode 10000 codec)
        (Ok reason)
        "An absent record can report actual revision zero"

    Expect.throws
        (fun () ->
            Codec.encode codec (Refusal.revisionConflict (CaseFixtures.revision (-1L)))
            |> ignore)
        "Negative actual revisions remain invalid"

    let snapshot =
        { familySnapshot (opened ()) with
            Revision = CaseFixtures.revision 0L
        }

    Expect.throws
        (fun () -> Codec.encode ResponseCodecs.caseSnapshot snapshot |> ignore)
        "An accepted snapshot revision stays positive"

    let invalidReceipt =
        match receipt.Subject with
        | ReceiptSubject.Case target ->
            { receipt with
                Subject =
                    ReceiptSubject.Case
                        { target with
                            Revision = CaseFixtures.revision 0L
                        }
            }
        | _ -> failtest "Case receipt fixture"

    Expect.throws
        (fun () -> Codec.encode ReceiptCodecs.receipt invalidReceipt |> ignore)
        "An accepted receipt revision stays positive"

let internal actionTokens () =
    diagnosticRevisions ()

    for expectation in actionExpectations do
        let refusal = expectation.Refusal
        let expected = expectation.Token
        let field = expectation.Field
        let revision = expectation.Revision

        let result =
            admitted Api.caseGet.Output (RepresentationReply.Data(Outcome.Rejected refusal))

        let data = result.GetProperty("outcome").GetProperty("rejection")

        Expect.equal (data.GetProperty("action").GetString()) expected "Literal wire guidance"

        match refusal with
        | Refusal.InvalidInput issues ->
            Expect.isFalse
                (data.TryGetProperty("target") |> fst)
                "An aggregate never guesses a top-level target"

            let encodedIssues = data.GetProperty("issues").EnumerateArray() |> Seq.toList

            Expect.equal
                encodedIssues.Length
                (InputIssues.toList issues |> List.length)
                "Every issue survives"

            field
            |> Option.iter (fun target ->
                Expect.equal
                    (encodedIssues.Head.GetProperty("input").GetString())
                    ("input:" + target)
                    "The issue retains its declared input token")
        | _ ->
            let mutable encodedTarget = Unchecked.defaultof<JsonElement>
            let hasTarget = data.TryGetProperty("target", &encodedTarget)

            Expect.equal
                hasTarget
                field.IsSome
                "Only applicable non-input target metadata is serialized"

            field
            |> Option.iter (fun target ->
                Expect.equal (encodedTarget.GetString()) target "Literal target")

        let mutable encodedRevision = Unchecked.defaultof<JsonElement>
        let hasRevision = data.TryGetProperty("actualRevision", &encodedRevision)
        Expect.equal hasRevision revision.IsSome "Only revision conflicts carry revision metadata"

        revision
        |> Option.iter (fun revision ->
            Expect.equal (encodedRevision.GetInt64()) revision "Literal revision")

        Expect.equal
            (refusal.ActualRevision |> Option.map Revision.value)
            revision
            "Revision metadata is retained"
