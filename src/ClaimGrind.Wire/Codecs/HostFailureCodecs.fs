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
            Problem = None
        }

    let private problem =
        let headerReason =
            Vocabulary.ofUnion<HeaderProblemReason>
                "headerProblemReason"
                TokenCasing.ScreamingSnake
                None
            |> VocabularyCodec.create

        let bodyReason =
            Vocabulary.ofUnion<BodyProblemReason>
                "bodyProblemReason"
                TokenCasing.ScreamingSnake
                None
            |> VocabularyCodec.create

        Codec.taggedOn
            "location"
            "HostInputProblem"
            [
                Codec.variant
                    "HEADER"
                    HostInputProblem.Header
                    (function
                    | HostInputProblem.Header(header, reason) -> Some(header, reason)
                    | _ -> None)
                    (Codec.record (fun name reason -> name, reason)
                     |> Codec.field "name" fst (VocabularyCodec.create HostInputHeader.vocabulary)
                     |> Codec.field "reason" snd headerReason)
                Codec.variant
                    "BODY"
                    HostInputProblem.Body
                    (function
                    | HostInputProblem.Body(pointer, reason) -> Some(pointer, reason)
                    | _ -> None)
                    (Codec.record (fun pointer reason -> pointer, reason)
                     |> Codec.field
                         "pointer"
                         fst
                         (Codec.patternedText 0 256 "^(?:/(?:[^/~]|~[01])*)*$" None)
                     |> Codec.field "reason" snd bodyReason)
            ]

    let private shape reason =
        let specific = HostFailureReason.codeKind reason = HostFailureCode.InputInvalid

        Schema.Object(
            [
                "code", Schema.Const(HostFailureReason.code reason)
                "phase",
                (match HostFailureReason.phase reason with
                 | None -> Schema.Null
                 | Some phase -> Schema.Const(ExecutionPhase.phase phase))
                if specific then
                    "problem", problem.Schema
            ],
            if specific then [ "problem" ] else []
        )

    let private matches reason (failure: HostFailure) =
        (failure.Problem.IsNone || failure.Code = HostFailureCode.InputInvalid)
        && ofReason reason = { failure with Problem = None }

    let private allowed failure =
        HostFailureReason.all |> List.exists (fun reason -> matches reason failure)

    let matchesStatus status failure =
        HostFailureReason.all
        |> List.exists (fun reason ->
            HostFailureReason.status reason = status && matches reason failure)

    let failure =
        let fields =
            (Codec.record (fun code phase problem ->
                {
                    Code = code
                    Phase = phase
                    Problem = problem
                })
            : Fields<HostFailure, _>)
            |> Codec.field "code" _.Code (VocabularyCodec.create HostFailureCode.vocabulary)
            |> Codec.field
                "phase"
                _.Phase
                (Codec.nullable (VocabularyCodec.create ExecutionPhase.vocabulary))
            |> Codec.optionalField "problem" _.Problem problem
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

    /// A recorded change the recovery witness has not anchored is not final: the client sends the
    /// same request again after Retry-After seconds.
    let unwitnessedStatus = 202
    let unwitnessed = ReplyKind.token ReplyKind.CommittedUnanchored
    let unwitnessedRetryAfterSeconds = 1

    let statusFor (value: JsonValue) =
        let outcome = JsonValue.tryMember "outcome" value |> Option.defaultValue value
        let kind = JsonValue.tryMember "kind" outcome

        let temporary =
            kind = Some(JsonValue.String failed)
            && (JsonValue.tryMember "fault" outcome |> Option.bind (JsonValue.tryMember "code")) =
                Some(JsonValue.String temporaryFault)

        if kind = Some(JsonValue.String unwitnessed) then
            unwitnessedStatus
        elif temporary then
            temporaryStatus
        else
            200

    let matchesStatus status value = statusFor value = status
