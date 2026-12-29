namespace ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

type RecommendedAction =
    | CorrectInput
    | ReadCurrent
    | RetrySafe
    | StopAndInvestigate
    | AskForAccess
    | ReviewLatest
    | RefreshPrecondition
    /// Sign in again for this one request.
    | Approve
    | NoneRequired

[<RequireQualifiedAccess>]
type RequesterAction =
    | SignIn
    | RequestAccess
    | WaitForAccess
    | AskForAccess
    | NoneRequired

module RequesterGuidance =
    let meaningId state =
        Vocabulary.messageKey RequesterKind.vocabulary state "meaning"

module RequesterAction =
    let vocabulary =
        Vocabulary.ofUnion<RequesterAction> "requesterAction" TokenCasing.ScreamingSnake None

    let forState =
        function
        | RequesterKind.SignInRequired
        | RequesterKind.SecondFactorRequired
        | RequesterKind.FormerIdentity -> RequesterAction.SignIn
        | RequesterKind.NotRegistered -> RequesterAction.RequestAccess
        | RequesterKind.AccessPending -> RequesterAction.WaitForAccess
        | RequesterKind.NoRoles
        | RequesterKind.Disabled -> RequesterAction.AskForAccess
        | RequesterKind.Active -> RequesterAction.NoneRequired

module Refusals =
    let private caseAction =
        function
        | CaseRefusal.SelfLink
        | CaseRefusal.DuplicateLink
        | CaseRefusal.LinkLimitReached
        | CaseRefusal.CorrectionRequiresExistingValue -> RecommendedAction.CorrectInput
        | CaseRefusal.FamilyChanged -> RecommendedAction.RefreshPrecondition
        | CaseRefusal.PaymentNotFound
        | CaseRefusal.PartyLimit -> RecommendedAction.ReviewLatest
        | CaseRefusal.AssigneeUnavailable
        | CaseRefusal.NotOffered _ -> RecommendedAction.ReviewLatest

    let action =
        function
        | Refusal.InvalidInput _
        | Refusal.DisclosureDateRange
        | Refusal.CaseDateRange _
        | Refusal.OperationIdOutOfWindow _ -> RecommendedAction.CorrectInput
        | Refusal.Access(AccessRefusal.ResourceUnavailable | AccessRefusal.NotAuthorized _ | AccessRefusal.RequesterNotActive _) ->
            RecommendedAction.AskForAccess
        | Refusal.Access(AccessRefusal.HumanAccountRequired _) -> RecommendedAction.NoneRequired
        | Refusal.Case value -> caseAction value
        | Refusal.AttachmentDuplicate _
        | Refusal.AttachmentCapacityReached
        | Refusal.RegisterMaintenance
        | Refusal.InvalidCursor
        | Refusal.TraversalChanged -> RecommendedAction.ReadCurrent
        | Refusal.ApprovalRequired -> RecommendedAction.Approve
        | Refusal.OperationClockUnavailable _
        | Refusal.IdempotencyConflict -> RecommendedAction.StopAndInvestigate
        | Refusal.AttachmentPreviewUnavailable
        | Refusal.NoChanges -> RecommendedAction.NoneRequired
        | Refusal.People(PeopleRefusal.HumanPrincipalRequired _ | PeopleRefusal.RoleScopeNotApplicable | PeopleRefusal.IdentityReserved) ->
            RecommendedAction.CorrectInput
        | Refusal.People PeopleRefusal.ActorChanged -> RecommendedAction.RefreshPrecondition
        | Refusal.RevisionConflict _
        | Refusal.Reminder(ReminderRuleRefusal.NotOffered _)
        | Refusal.People(PeopleRefusal.LastOwner | PeopleRefusal.DistinctOwnerRequired | PeopleRefusal.ActorAlreadyRegistered | PeopleRefusal.ActorUnknown) ->
            RecommendedAction.ReviewLatest

    let actualRevision =
        function
        | Refusal.RevisionConflict conflict -> Some conflict.ActualRevision
        | _ -> None

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module RecommendedAction =
    let vocabulary =
        Vocabulary.ofUnion<RecommendedAction> "action" TokenCasing.ScreamingSnake None

    let all = Vocabulary.entries vocabulary
    let token = Vocabulary.token vocabulary

    let guidanceKey =
        function
        | CorrectInput -> Some "notice.next.correctInput"
        | ReadCurrent -> Some "notice.next.readCurrent"
        | RetrySafe -> Some "notice.next.retrySafe"
        | StopAndInvestigate -> Some "notice.next.investigate"
        | AskForAccess -> Some "notice.next.askAccess"
        | ReviewLatest -> Some "notice.next.reviewLatest"
        | RefreshPrecondition -> Some "notice.next.refreshPrecondition"
        // The refusal itself says what to do.
        | Approve
        | NoneRequired -> None

    let properties action =
        let offersReread =
            match action with
            | RetrySafe
            | ReadCurrent
            | ReviewLatest -> true
            | CorrectInput
            | StopAndInvestigate
            | AskForAccess
            | RefreshPrecondition
            | Approve
            | NoneRequired -> false

        {|
            OffersReread = offersReread
            PreconditionMoved = action = RefreshPrecondition
            ReadsCurrent =
                action = ReadCurrent || action = ReviewLatest || action = RefreshPrecondition
            CorrectsInput = action = CorrectInput
            RequestsAccess = action = AskForAccess
            RequestsApproval = action = Approve
        |}

[<AutoOpen>]
module RefusalProperties =
    type Refusal with
        member this.ActualRevision = Refusals.actualRevision this
        member this.Action = Refusals.action this

module FaultAdvice =
    let internal action =
        function
        | CoreFault.StoreUnavailable -> RecommendedAction.RetrySafe
        | CoreFault.InternalError
        | CoreFault.StoreIntegrityError
        | CoreFault.SchemaMismatch
        | CoreFault.OperationContentConflict -> RecommendedAction.StopAndInvestigate


[<AutoOpen>]
module CoreFaultProperties =
    type CoreFault with
        member this.Action = FaultAdvice.action this
