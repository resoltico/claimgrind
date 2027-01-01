namespace ClaimGrind.Wire

open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Presentation

/// The HTTP status of an application reply. Status is delivery metadata: the admitted endpoint body
/// still determines settlement.
module ApplicationReplyHttp =
    let private faultStatus =
        function
        | CoreFault.StoreUnavailable -> 503
        | CoreFault.InternalError
        | CoreFault.StoreIntegrityError
        | CoreFault.SchemaMismatch
        | CoreFault.OperationContentConflict -> 200

    let status kind fault =
        match kind with
        | ReplyKind.CommittedUnanchored -> 202
        | ReplyKind.Failed -> fault |> Option.map faultStatus |> Option.defaultValue 200
        | ReplyKind.Succeeded
        | ReplyKind.Reviewed
        | ReplyKind.Accepted
        | ReplyKind.AlreadyAccepted
        | ReplyKind.NotAccepted
        | ReplyKind.Pending
        | ReplyKind.Rejected
        | ReplyKind.ReceiptUnavailable
        | ReplyKind.OutcomeUnknown -> 200

    let ofReply (reply: ClassifiedReply) = status reply.Class reply.Fault

    // The published schema and the web client each describe one temporary fault and one unwitnessed
    // reply; a second of either has to be described there first.
    let private temporary =
        Vocabulary.all CoreFault.vocabulary
        |> List.filter (fun fault -> faultStatus fault <> 200)
        |> List.exactlyOne

    let private unanchored =
        Vocabulary.all ReplyKind.vocabulary
        |> List.filter (fun kind -> status kind None <> 200)
        |> List.exactlyOne

    let temporaryStatus = faultStatus temporary
    let temporaryFault = CoreFault.token temporary
    let failed = ReplyKind.token ReplyKind.Failed

    /// A recorded change the recovery witness has not anchored is not final: the client sends the
    /// same request again after Retry-After seconds.
    let unwitnessedStatus = status unanchored None
    let unwitnessed = ReplyKind.token unanchored
    let unwitnessedRetryAfterSeconds = 1
