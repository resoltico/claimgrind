namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain

[<RequireQualifiedAccess>]
type ReplyKind =
    | Succeeded
    | Reviewed
    | Accepted
    | AlreadyAccepted
    | NotAccepted
    | Pending
    | Rejected
    | Failed
    | ReceiptUnavailable
    | OutcomeUnknown
    /// The change was recorded but the recovery witness has not confirmed it yet.
    | CommittedUnanchored

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ReplyKind =
    let vocabulary =
        Vocabulary.ofUnion<ReplyKind> "replyKind" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary


/// What an admitted reply proves about the attempted operation.
[<RequireQualifiedAccess>]
type OperationSettlement =
    | Recorded
    | NotRecorded
    | Pending
    | Refused
    | Unresolved
    /// Recorded, but not yet confirmed by the recovery witness; sending it again confirms it.
    | Unwitnessed

module OperationSettlement =
    let vocabulary =
        Vocabulary.ofUnion<OperationSettlement>
            "operationSettlement"
            TokenCasing.ScreamingSnake
            None

    let token = Vocabulary.token vocabulary

    let isFinal =
        function
        | OperationSettlement.Recorded
        | OperationSettlement.NotRecorded -> true
        | OperationSettlement.Pending
        | OperationSettlement.Refused
        | OperationSettlement.Unresolved
        | OperationSettlement.Unwitnessed -> false

[<RequireQualifiedAccess>]
type ExecutionPhase =
    | NotStarted
    | StartedUnconfirmed

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ExecutionPhase =
    let vocabulary =
        Vocabulary.ofUnion<ExecutionPhase> "phase" TokenCasing.ScreamingSnake None

    let phases = Vocabulary.entries vocabulary
    let phase = Vocabulary.token vocabulary

[<RequireQualifiedAccess>]
type ReplyDisposition =
    | Completed
    | Refused
    | Failed
    | Unconfirmed

type ChangeConsequence =
    {
        Settlement: OperationSettlement
        MayHaveRecorded: bool
        CanResendExact: bool
        KeepFreshRecovery: bool
    }

module ChangeConsequence =
    let private consequence settlement mayHaveRecorded canResendExact keepFreshRecovery =
        {
            Settlement = settlement
            MayHaveRecorded = mayHaveRecorded
            CanResendExact = canResendExact
            KeepFreshRecovery = keepFreshRecovery
        }

    let private unknown = consequence OperationSettlement.Unresolved true true true

    // A definite failure of this dispatch does not settle any earlier dispatch.
    let private notStarted = consequence OperationSettlement.Unresolved false true false

    let reply =
        function
        | ReplyKind.Succeeded
        | ReplyKind.Reviewed ->
            consequence OperationSettlement.Unresolved false false true, ReplyDisposition.Completed
        | ReplyKind.Accepted
        | ReplyKind.AlreadyAccepted ->
            consequence OperationSettlement.Recorded false false false, ReplyDisposition.Completed
        | ReplyKind.ReceiptUnavailable ->
            consequence OperationSettlement.Recorded false false false, ReplyDisposition.Failed
        | ReplyKind.NotAccepted ->
            consequence OperationSettlement.NotRecorded false false false, ReplyDisposition.Refused
        | ReplyKind.Pending ->
            consequence OperationSettlement.Pending false false true, ReplyDisposition.Unconfirmed
        | ReplyKind.Rejected ->
            consequence OperationSettlement.Refused false false false, ReplyDisposition.Refused
        | ReplyKind.Failed ->
            consequence OperationSettlement.Unresolved false false true, ReplyDisposition.Failed
        | ReplyKind.OutcomeUnknown -> unknown, ReplyDisposition.Unconfirmed
        | ReplyKind.CommittedUnanchored ->
            consequence OperationSettlement.Unwitnessed true true true, ReplyDisposition.Unconfirmed

    let hostFailure =
        function
        | Some ExecutionPhase.NotStarted -> notStarted
        | Some ExecutionPhase.StartedUnconfirmed
        | None -> unknown

    let transportFailure =
        function
        | Some false -> notStarted
        | Some true
        | None -> unknown

    let settlesRecovery consequence =
        OperationSettlement.isFinal consequence.Settlement

    let keepRecovery previouslyDispatched consequence =
        not (settlesRecovery consequence)
        && (previouslyDispatched || consequence.KeepFreshRecovery)
