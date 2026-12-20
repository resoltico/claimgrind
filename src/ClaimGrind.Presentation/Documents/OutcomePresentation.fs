namespace ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json

/// `Fault` is the core fault behind a `Failed` class, retained for diagnostics without rereading `Wire`.
type ClassifiedReply =
    {
        Wire: JsonValue
        Class: ReplyKind
        Fault: CoreFault option
    }

module OutcomePresentation =
    let classify outcome =
        Outcome.fold
            (fun _ -> ReplyKind.Succeeded)
            (fun _ -> ReplyKind.Rejected)
            (fun _ -> ReplyKind.Failed)
            outcome

    let fault outcome =
        Outcome.fold (fun _ -> None) (fun _ -> None) Some outcome

    let faultPreview (reply: PreviewReply) = fault reply.Outcome

    let faultExecute =
        function
        | ExecuteResult.Failed value -> Some value
        | ExecuteResult.Accepted _
        | ExecuteResult.AlreadyAccepted _
        | ExecuteResult.Rejected _
        | ExecuteResult.ReceiptUnavailable
        | ExecuteResult.OutcomeUnknown
        | ExecuteResult.CommittedUnanchored -> None

    let recommendedAction outcome =
        Outcome.fold
            (fun _ -> RecommendedAction.NoneRequired)
            Refusals.action
            FaultAdvice.action
            outcome

    let classifyPreview (reply: PreviewReply) =
        match reply.Outcome with
        | Outcome.Succeeded(Previewed.Reviewed _) -> ReplyKind.Reviewed
        | Outcome.Succeeded(Previewed.AlreadyAccepted _) -> ReplyKind.AlreadyAccepted
        | outcome -> classify outcome

    let classifyExecute =
        function
        | ExecuteResult.Accepted _ -> ReplyKind.Accepted
        | ExecuteResult.AlreadyAccepted _ -> ReplyKind.AlreadyAccepted
        | ExecuteResult.Rejected _ -> ReplyKind.Rejected
        | ExecuteResult.Failed _ -> ReplyKind.Failed
        | ExecuteResult.ReceiptUnavailable -> ReplyKind.ReceiptUnavailable
        | ExecuteResult.OutcomeUnknown -> ReplyKind.OutcomeUnknown
        | ExecuteResult.CommittedUnanchored -> ReplyKind.CommittedUnanchored

    let classifyOperationGet =
        function
        | Outcome.Succeeded(OperationLookupResult.Accepted _) -> ReplyKind.Accepted
        | Outcome.Succeeded(OperationLookupResult.Pending _) -> ReplyKind.Pending
        | Outcome.Succeeded(OperationLookupResult.NotAccepted) -> ReplyKind.NotAccepted
        | outcome -> classify outcome
