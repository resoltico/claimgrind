namespace ClaimGrind.Wire

open ClaimGrind.ValueFormat
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Json


module HostFailureCodecs =
    let ofReason reason =
        {
            Code = HostFailureReason.codeKind reason
            Phase = HostFailureReason.phase reason
        }

    let private shape reason =
        Schema.Object(
            [
                "code", Schema.Const(HostFailureReason.code reason)
                "phase",
                (match HostFailureReason.phase reason with
                 | None -> Schema.Null
                 | Some phase -> Schema.Const(ExecutionPhase.phase phase))
            ],
            []
        )

    let private allowed failure =
        HostFailureReason.all |> List.exists (fun reason -> ofReason reason = failure)

    let matchesStatus status failure =
        HostFailureReason.all
        |> List.exists (fun reason ->
            HostFailureReason.status reason = status && ofReason reason = failure)

    let failure =
        let fields =
            (Codec.record (fun code phase -> { Code = code; Phase = phase }): Fields<HostFailure, _>)
            |> Codec.field "code" _.Code (VocabularyCodec.create HostFailureCode.vocabulary)
            |> Codec.field
                "phase"
                _.Phase
                (Codec.nullable (VocabularyCodec.create ExecutionPhase.vocabulary))
            |> Codec.build

        fields
        |> Codec.restrict
            (Schema.OneOf(HostFailureReason.all |> List.map shape, None))
            (fun path value ->
                fields.Read path value
                |> Result.bind (fun failure ->
                    if allowed failure then
                        Ok()
                    else
                        Error
                            {
                                Path = path
                                Reason = "Invalid host failure code and phase."
                            }))
        |> Codec.named "HostFailure"

    let reply = Codec.record id |> Codec.field "hostFailure" id failure |> Codec.build

    let responseSchema status =
        let alternatives =
            HostFailureReason.all
            |> List.filter (fun reason -> HostFailureReason.status reason = status)
            |> List.map shape

        if List.isEmpty alternatives then
            invalidArg (nameof status) "No host failure uses this HTTP status."

        Schema.Object([ "hostFailure", Schema.OneOf(alternatives, None) ], [])

    let encode reason = ofReason reason |> Codec.encode reply

    let decode bytes =
        Codec.decode Limits.MaximumResponseBytes reply bytes

/// Status is delivery metadata. The admitted endpoint body still determines settlement.
module ApplicationReplyHttp =
    let temporaryStatus = 503
    let temporaryFault = CoreFault.token CoreFault.StoreUnavailable
    let failed = ReplyKind.token ReplyKind.Failed

    let statusFor (value: JsonValue) =
        let outcome = JsonValue.tryMember "outcome" value |> Option.defaultValue value

        let temporary =
            JsonValue.tryMember "kind" outcome = Some(JsonValue.String failed)
            && (JsonValue.tryMember "fault" outcome |> Option.bind (JsonValue.tryMember "code")) =
                Some(JsonValue.String temporaryFault)

        if temporary then temporaryStatus else 200

    let matchesStatus status value = statusFor value = status
