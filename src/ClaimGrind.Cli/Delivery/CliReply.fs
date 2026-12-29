namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Wire
open ClaimGrind.Presentation

[<NoEquality; NoComparison>]
type CliReply =
    {
        Frame: FrameReply
        Bytes: byte array
        ExitCode: int
        HostContractIdentity: string option
        AfterPublication: (unit -> unit) option
        /// Kept beside the reply, never in it, so no output can carry it.
        ApprovalProof: string option
    }

module CliReply =
    let private encoded frame =
        {
            Frame = frame
            Bytes = Frames.encode frame
            ExitCode = Frames.exitCode frame
            HostContractIdentity = None
            AfterPublication = None
            ApprovalProof = None
        }

    let private decode (reply: CliReply) = reply.Frame

    let admitted bytes =
        let frame =
            Frames.decode bytes
            |> Result.defaultWith (fun _ -> invalidArg "bytes" "Expected an admitted CLI reply.")

        {
            Frame = frame
            Bytes = bytes
            ExitCode = Frames.exitCode frame
            HostContractIdentity = None
            AfterPublication = None
            ApprovalProof = None
        }

    let private initial result =
        {
            Endpoint = None
            OperationId = None
            Delivery = DeliveryState.NotSent
            Result = result
        }

    let local failure =
        initial (FrameResult.LocalFailure failure) |> encoded

    let private frame invocation delivery result =
        {
            Endpoint = Some (Frames.endpoint invocation).Id
            OperationId = Frames.operationId invocation
            Delivery = delivery
            Result = result
        }

    let private replied (consequence: ChangeConsequence) =
        if consequence.MayHaveRecorded then
            DeliveryState.Uncertain
        else
            DeliveryState.Delivered

    let ofReply invocation (reply: ServiceReply) =
        let representationMatches =
            not (Api.requiresRepresentation (Frames.endpoint invocation))
            || JsonValue.tryMember "representation" reply.Wire =
                Some(JsonValue.String(Representation.token (Frames.representation invocation)))

        if
            representationMatches
            && EndpointValues.echoesOperationId (Frames.operationId invocation) reply.Typed
        then
            let delivery = ChangeConsequence.reply reply.Class |> fst |> replied
            Ok(frame invocation delivery (FrameResult.Reply reply) |> encoded)
        else
            Error CliFailure.InvalidResponse

    let result invocation wire =
        ServiceReply.read (Frames.endpoint invocation) wire
        |> Result.mapError (fun _ -> CliFailure.InvalidResponse)
        |> Result.bind (ofReply invocation)

    let serviceFailure invocation (failure: HostFailure) =
        let delivery = ChangeConsequence.hostFailure failure.Phase |> replied

        frame invocation delivery (FrameResult.HostFailure failure) |> encoded

    let withHostContractIdentity identity reply =
        { reply with
            HostContractIdentity = identity
        }

    let withApprovalProof proof (reply: CliReply) = { reply with ApprovalProof = proof }

    let forAttempt invocation delivery reply =
        let decoded = decode reply

        match decoded.Result with
        | FrameResult.Reply value when
            value.Endpoint <> (Frames.endpoint invocation).Id
            || decoded.OperationId <> Frames.operationId invocation
            ->
            invalidArg (nameof invocation) "A service reply cannot be rebound."
        | _ -> ()

        { encoded (frame invocation delivery decoded.Result) with
            HostContractIdentity = reply.HostContractIdentity
            AfterPublication = reply.AfterPublication
            ApprovalProof = reply.ApprovalProof
        }

    let transportFailure invocation dispatched reply =
        let consequence = ChangeConsequence.transportFailure (Some dispatched)

        let delivery =
            if consequence.MayHaveRecorded then
                DeliveryState.Uncertain
            else
                DeliveryState.NotSent

        forAttempt invocation delivery reply

    let preparation invocation step cause =
        FrameResult.PreparationFailure { Step = step; Cause = cause }
        |> frame invocation DeliveryState.NotSent
        |> encoded

    let preparationRefusal refusal =
        PreparationCause.CoreRefusal(DiagnosticCodecs.code refusal, Refusals.action refusal)

    let preparationCause reply =
        match reply.Frame.Result with
        | FrameResult.PreparationFailure value -> value.Cause
        | FrameResult.LocalFailure reason -> PreparationCause.LocalFailure reason
        | FrameResult.HostFailure failure -> PreparationCause.HostFailure failure
        | FrameResult.Reply _ -> PreparationCause.LocalFailure CliFailure.InvalidResponse

    let prepareFrom invocation step reply =
        preparation invocation step (preparationCause reply)
        |> withHostContractIdentity reply.HostContractIdentity

    let prepareLocal invocation step failure =
        local failure |> prepareFrom invocation step

    let unknown reply =
        { decode reply with
            Delivery = DeliveryState.Uncertain
        }
        |> encoded
        |> fun changed ->
            { changed with
                HostContractIdentity = reply.HostContractIdentity
                AfterPublication = reply.AfterPublication
            }
