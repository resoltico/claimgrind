namespace ClaimGrind.Domain

open System

/// Collection identity and bounded ordinals stay independent of transport and UI-local row keys.
[<RequireQualifiedAccess>]
type TaskCollectionId =
    | PeopleGrants
    | Parties

    member this.MaximumRows =
        match this with
        | TaskCollectionId.PeopleGrants -> PeopleAdmission.MaximumGrants
        | TaskCollectionId.Parties -> PartyContent.MaximumCurrent

type TaskRowTarget =
    private
        {
            Collection: TaskCollectionId
            Ordinal: int
        }

module TaskRowTarget =
    let create (collection: TaskCollectionId) ordinal =
        if ordinal < 0 || ordinal >= collection.MaximumRows then
            None
        else
            Some
                {
                    Collection = collection
                    Ordinal = ordinal
                }

    let collection target = target.Collection
    let ordinal target = target.Ordinal

type InputIssue =
    {
        Target: InputTarget
        Violation: Violation
        Row: TaskRowTarget option
    }

type InputIssues = private InputIssues of InputIssue * InputIssue list

module InputIssues =
    let singleton target violation =
        InputIssues(
            {
                Target = target
                Row = None
                Violation = violation
            },
            []
        )

    let toList (InputIssues(first, rest)) = first :: rest
    let head (InputIssues(first, _)) = first

    let ofList =
        function
        | [] -> None
        | first :: rest -> Some(InputIssues(first, rest))

    let append (InputIssues(first, rest)) last = InputIssues(first, rest @ toList last)

    let atRow row issues =
        toList issues
        |> List.map (fun issue -> { issue with Row = Some row })
        |> ofList
        |> Option.get

[<RequireQualifiedAccess>]
type CaseRequirement =
    | Active
    | NotErased
    | Voided
    | Open
    | Closed
    | WithoutDecision
    | WithDecision
    | ClosedOrDecided
    | WithPayment

module CaseRequirement =
    let vocabulary =
        Vocabulary.ofUnion<CaseRequirement> "caseRequirement" TokenCasing.ScreamingSnake None

    let messageId requirement =
        Vocabulary.messageKey vocabulary requirement "label"

[<RequireQualifiedAccess>]
type CaseRefusal =
    | AssigneeUnavailable
    | FamilyChanged
    | NotOffered of requirement: CaseRequirement
    | CorrectionRequiresExistingValue
    | PaymentNotFound
    | PartyLimit
    | SelfLink
    | DuplicateLink
    | LinkLimitReached

[<RequireQualifiedAccess>]
type PeopleRefusal =
    | LastOwner
    | DistinctOwnerRequired
    | ActorAlreadyRegistered
    | ActorUnknown
    | ActorChanged
    | HumanPrincipalRequired of ActorGrant
    | RoleScopeNotApplicable
    | IdentityReserved

[<RequireQualifiedAccess>]
type RequesterKind =
    | Active
    | NoRoles
    | Disabled
    | NotRegistered
    | AccessPending
    | FormerIdentity
    | SignInRequired
    /// The sign-in stated no method this installation accepts, so nobody was looked up.
    | SecondFactorRequired

module RequesterKind =
    let vocabulary =
        Vocabulary.ofUnion<RequesterKind> "requesterState" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

[<RequireQualifiedAccess>]
type AccessRefusal =
    | ResourceUnavailable
    | NotAuthorized of required: Capability
    | HumanAccountRequired of capability: Capability
    | RequesterNotActive of state: RequesterKind

[<RequireQualifiedAccess>]
type Refusal =
    | InvalidInput of InputIssues
    | RevisionConflict of RevisionConflictInfo
    | Case of CaseRefusal
    | Reminder of ReminderRuleRefusal
    | People of PeopleRefusal
    | Access of AccessRefusal
    | OperationIdOutOfWindow of issuedAt: DateTimeOffset * observedAt: DateTimeOffset
    | OperationClockUnavailable of expiredBefore: DateTimeOffset * observedAt: DateTimeOffset
    | IdempotencyConflict
    | AttachmentDuplicate of attachmentId: AttachmentId
    | AttachmentCapacityReached
    | AttachmentPreviewUnavailable
    | NoChanges
    | InvalidCursor
    | TraversalChanged
    | CaseDateRange of upper: CaseDateFilter
    | DisclosureDateRange
    | RegisterMaintenance
    /// The request needs an approval of its own: none came with it, or one that does not fit it.
    | ApprovalRequired

module Refusal =
    let revisionConflict revision =
        Refusal.RevisionConflict(RevisionConflictInfo.at revision)

    let invalidInput (target, violation) =
        Refusal.InvalidInput(InputIssues.singleton target violation)

    let inapplicableForOffer =
        function
        | Refusal.Case(CaseRefusal.NotOffered _)
        | Refusal.Reminder(ReminderRuleRefusal.NotOffered _) -> true
        | Refusal.Case(CaseRefusal.AssigneeUnavailable | CaseRefusal.FamilyChanged | CaseRefusal.CorrectionRequiresExistingValue | CaseRefusal.PaymentNotFound | CaseRefusal.PartyLimit | CaseRefusal.SelfLink | CaseRefusal.DuplicateLink | CaseRefusal.LinkLimitReached)
        | Refusal.People(PeopleRefusal.LastOwner | PeopleRefusal.DistinctOwnerRequired | PeopleRefusal.ActorAlreadyRegistered | PeopleRefusal.ActorUnknown | PeopleRefusal.ActorChanged | PeopleRefusal.HumanPrincipalRequired _ | PeopleRefusal.RoleScopeNotApplicable | PeopleRefusal.IdentityReserved)
        | Refusal.Access(AccessRefusal.ResourceUnavailable | AccessRefusal.NotAuthorized _ | AccessRefusal.HumanAccountRequired _ | AccessRefusal.RequesterNotActive _)
        | Refusal.InvalidInput _
        | Refusal.RevisionConflict _
        | Refusal.OperationIdOutOfWindow _
        | Refusal.OperationClockUnavailable _
        | Refusal.IdempotencyConflict
        | Refusal.AttachmentDuplicate _
        | Refusal.AttachmentCapacityReached
        | Refusal.AttachmentPreviewUnavailable
        | Refusal.NoChanges
        | Refusal.InvalidCursor
        | Refusal.TraversalChanged
        | Refusal.DisclosureDateRange
        | Refusal.CaseDateRange _
        | Refusal.RegisterMaintenance
        | Refusal.ApprovalRequired -> false
