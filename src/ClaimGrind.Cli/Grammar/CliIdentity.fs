namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System.Reflection

module CliIdentity =
    let supportsRemote =
        System.OperatingSystem.IsMacOS() || System.OperatingSystem.IsLinux()

    let programName = Assembly.GetExecutingAssembly().GetName().Name |> nonNull

    let supportedExitCodes =
        [
            ExitCode.Success
            ExitCode.Rejected
            ExitCode.Failed
            ExitCode.OutcomeUnknown
            ExitCode.Usage
            ExitCode.InternalError
            ExitCode.Configuration
            ExitCode.Cancelled
        ]
