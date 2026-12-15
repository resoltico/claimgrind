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
    }

module CliReply =
    let private encoded frame =
        {
            Frame = frame
            Bytes = Frames.encode frame
            ExitCode = Frames.exitCode frame
            HostContractIdentity = None
            AfterPublication = None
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
        }

    let private initial result =
        {
            Endpoint = None
            OperationId = None
            Delivery = DeliveryState.NotSent
            Result = result
        }

    let protocol code =
        initial (FrameResult.LocalFailure code) |> encoded

    let local failure =
        let code =
            match failure with
            | ClientFailure.InstallationMismatch -> CliFailure.InstallationMismatch
            | ClientFailure.RecoveryUnavailable -> CliFailure.RecoveryUnavailable
            | ClientFailure.RecoveryRootNotAbsolute setting ->
                CliFailure.RecoveryRootNotAbsolute setting
            | ClientFailure.Configuration -> CliFailure.ConfigurationInvalid
            | ClientFailure.ConfigurationIssue(setting, issue) ->
                CliFailure.ConfigurationIssue(setting, issue)
            | ClientFailure.AuthenticationTimeout -> CliFailure.AuthenticationTimeout
            | ClientFailure.IdentityProviderUnavailable -> CliFailure.IdentityProviderUnavailable
            | ClientFailure.Authentication -> CliFailure.AuthenticationFailed
            | ClientFailure.Unavailable -> CliFailure.ServiceUnavailable
            | ClientFailure.Cancelled -> CliFailure.Cancelled
            | ClientFailure.Unexpected -> CliFailure.Internal
            | ClientFailure.InvalidFrame -> CliFailure.InvalidFrame InvalidFrameReason.Schema
            | ClientFailure.InvalidResponse -> CliFailure.InvalidResponse
            | ClientFailure.ContractMismatch -> CliFailure.ContractMismatch

        initial (FrameResult.LocalFailure code) |> encoded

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

    let result invocation reply =
        ServiceReply.read (Frames.endpoint invocation) reply
        |> Result.mapError (fun _ -> CliFailure.InvalidResponse)
        |> Result.bind (fun typed ->
            let representationMatches =
                if not (Api.requiresRepresentation (Frames.endpoint invocation)) then
                    true
                else
                    JsonValue.tryMember "representation" reply =
                        Some(
                            JsonValue.String(
                                Representation.token (Frames.representation invocation)
                            )
                        )

            if not representationMatches then
                Error CliFailure.InvalidResponse
            elif
                not (EndpointValues.echoesOperationId (Frames.operationId invocation) typed.Typed)
            then
                Error CliFailure.InvalidResponse
            else
                Ok typed)
        |> Result.map (fun typed ->
            let delivery = ChangeConsequence.reply typed.Class |> fst |> replied

            frame invocation delivery (FrameResult.Reply typed) |> encoded)

    let serviceFailure invocation (failure: HostFailure) =
        let delivery = ChangeConsequence.hostFailure failure.Phase |> replied

        frame invocation delivery (FrameResult.HostFailure failure) |> encoded

    let withHostContractIdentity identity reply =
        { reply with
            HostContractIdentity = identity
        }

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
