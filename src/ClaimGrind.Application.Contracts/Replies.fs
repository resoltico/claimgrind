namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain


open System

type ReviewedPeopleAccess =
    {
        AssignmentChanged: bool option
        Capabilities: ReviewedCapability list
        RestrictedGrants: GrantRestriction list
    }

/// Reviews describe accepted part changes, independently of task-specific command representations.
type OperationReview =
    {
        Task: TaskId
        Target: ReviewTarget
        References: ChangeReferences
        Binding: Binding
        Changes: ClaimGrind.Domain.Changes.DescribedPart list
        Opening: ClaimGrind.Domain.Changes.OpeningReview option
        ReviewFacts: ClaimGrind.Domain.Changes.ReviewFact list
        Context: RuntimeContext
        ChangesOwnSignInIdentity: bool
        PaymentPayees: PaymentPayee list
        PaymentCurrencyMismatch: PaymentCurrencyMismatch option
        AttachmentNameChange: AttachmentNameChange option
        PeopleAccess: ReviewedPeopleAccess option
    }

    member this.RequiresApproval =
        ClaimGrind.Domain.Tasks.Registry.findDeclaration this.Task
        |> Option.exists _.RequiresApproval

[<RequireQualifiedAccess>]
type Previewed =
    | Reviewed of OperationReview
    | AlreadyAccepted of OperationReceipt

type PreviewReply =
    {
        // Correlation echoes authored input even when admission refuses its identity.
        OperationId: Guid
        Outcome: Outcome<Previewed>
    }

[<RequireQualifiedAccess>]
type ExecuteResult =
    | Accepted of OperationReceipt
    | AlreadyAccepted of OperationReceipt
    | Rejected of Refusal
    | Failed of CoreFault
    | ReceiptUnavailable
    | OutcomeUnknown
    /// The change was recorded but the recovery witness has not confirmed it yet.
    | CommittedUnanchored

type ExecuteReply =
    {
        // Correlation echoes authored input even when admission refuses its identity.
        OperationId: Guid
        Outcome: ExecuteResult
    }

type OperationReply<'success> =
    {
        OperationId: Guid
        Outcome: Outcome<'success>
    }
