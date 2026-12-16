namespace ClaimGrind.Cli

open ClaimGrind.Domain
open ClaimGrind.CommandLine

[<RequireQualifiedAccess>]
type InvalidFrameReason =
    | NotJson
    | DuplicateKey
    | UnknownEndpoint
    | TooLarge
    | Schema

module InvalidFrameReason =
    let vocabulary =
        Vocabulary.ofUnion<InvalidFrameReason>
            "invalid-frame-reason"
            TokenCasing.ScreamingSnake
            None


[<RequireQualifiedAccess>]
type RecoveryRootSetting =
    | XdgStateHome
    | Home

module RecoveryRootSetting =
    let tokens =
        [
            RecoveryRootSetting.XdgStateHome, "XDG_STATE_HOME"
            RecoveryRootSetting.Home, "HOME"
        ]

    let token setting =
        tokens |> List.find (fst >> (=) setting) |> snd

[<RequireQualifiedAccess>]
type CliFailure =
    | InstallationMismatch
    | RecoveryUnavailable
    | RecoveryRootNotAbsolute of RecoveryRootSetting
    | ConfigurationInvalid
    | ConfigurationIssue of CliSetting * ConfigurationIssue
    | AuthenticationFailed
    | AuthenticationTimeout
    | IdentityProviderUnavailable
    | ServiceUnavailable
    | Cancelled
    | Internal
    | InvalidFrame of InvalidFrameReason
    | InvalidResponse
    | ContractMismatch
    | InvalidOutput
    | OutputFailed

[<RequireQualifiedAccess>]
type internal CliFailurePhase =
    | Direct
    | Preparation

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module CliFailure =
    let code =
        function
        | CliFailure.InstallationMismatch -> "INSTALLATION_MISMATCH"
        | CliFailure.RecoveryUnavailable -> "RECOVERY_UNAVAILABLE"
        | CliFailure.RecoveryRootNotAbsolute _ -> "RECOVERY_ROOT_NOT_ABSOLUTE"
        | CliFailure.ConfigurationInvalid
        | CliFailure.ConfigurationIssue _ -> "CONFIGURATION_INVALID"
        | CliFailure.AuthenticationFailed -> "AUTHENTICATION_FAILED"
        | CliFailure.AuthenticationTimeout -> "AUTHENTICATION_TIMEOUT"
        | CliFailure.IdentityProviderUnavailable -> "IDENTITY_PROVIDER_UNAVAILABLE"
        | CliFailure.ServiceUnavailable -> "SERVICE_UNAVAILABLE"
        | CliFailure.Cancelled -> "CANCELLED"
        | CliFailure.Internal -> "INTERNAL"
        | CliFailure.InvalidFrame _ -> "INVALID_FRAME"
        | CliFailure.InvalidResponse -> "INVALID_RESPONSE"
        | CliFailure.ContractMismatch -> "CONTRACT_MISMATCH"
        | CliFailure.InvalidOutput -> "INVALID_OUTPUT"
        | CliFailure.OutputFailed -> "OUTPUT_FAILED"

    let private cases =
        [
            CliFailure.InstallationMismatch
            CliFailure.RecoveryUnavailable
            CliFailure.RecoveryRootNotAbsolute RecoveryRootSetting.Home
            CliFailure.ConfigurationInvalid
            CliFailure.AuthenticationFailed
            CliFailure.AuthenticationTimeout
            CliFailure.IdentityProviderUnavailable
            CliFailure.ServiceUnavailable
            CliFailure.Cancelled
            CliFailure.Internal
            CliFailure.InvalidFrame InvalidFrameReason.Schema
            CliFailure.InvalidResponse
            CliFailure.ContractMismatch
            CliFailure.InvalidOutput
            CliFailure.OutputFailed
        ]

    let simple =
        cases
        |> List.choose (function
            | CliFailure.RecoveryRootNotAbsolute _
            | CliFailure.InvalidFrame _ -> None
            | failure -> Some(failure, code failure))

    let codes = cases |> List.map code

    let internal exitCode phase =
        function
        | CliFailure.InstallationMismatch
        | CliFailure.RecoveryUnavailable
        | CliFailure.RecoveryRootNotAbsolute _
        | CliFailure.ConfigurationInvalid
        | CliFailure.ConfigurationIssue _
        | CliFailure.InvalidFrame _
        | CliFailure.InvalidOutput -> ExitCode.Usage
        | CliFailure.AuthenticationFailed
        | CliFailure.AuthenticationTimeout
        | CliFailure.IdentityProviderUnavailable
        | CliFailure.ServiceUnavailable
        | CliFailure.OutputFailed -> ExitCode.Failed
        | CliFailure.InvalidResponse
        | CliFailure.ContractMismatch ->
            match phase with
            | CliFailurePhase.Direct -> ExitCode.Rejected
            | CliFailurePhase.Preparation -> ExitCode.Failed
        | CliFailure.Cancelled -> ExitCode.Cancelled
        | CliFailure.Internal -> ExitCode.InternalError
