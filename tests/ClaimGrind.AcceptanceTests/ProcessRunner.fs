module ClaimGrind.AcceptanceTests.ProcessRunner

open System.Collections.Generic
open System.Diagnostics
open System.Text

[<NoEquality; NoComparison>]
type Result =
    {
        ExitCode: int
        StandardOutput: byte array
        StandardError: byte array
    }

let private maximumOutputBytes = 1_048_576


let dotnetUntilLost
    (lost: unit -> bool)
    (timeout: int)
    (dll: string)
    (arguments: string list)
    (environment: IReadOnlyDictionary<string, string>)
    (standardInput: byte array option)
    =
    let start = ProcessStartInfo("dotnet")
    start.UseShellExecute <- false
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true
    start.RedirectStandardInput <- standardInput.IsSome
    start.StandardOutputEncoding <- UTF8Encoding(false, true)
    start.StandardErrorEncoding <- UTF8Encoding(false, true)
    start.ArgumentList.Add(dll)

    ClaimGrind.TestSupport.CliProcessEnvironment.clearInherited start

    ClaimGrind.TestSupport.CliProcessEnvironment.isolateProfile
        start
        (System.IO.Path.GetDirectoryName dll |> nonNull)

    for argument in arguments do
        start.ArgumentList.Add(argument)

    for pair in environment do
        start.Environment[pair.Key] <- pair.Value

    start.Environment["DOTNET_NOLOGO"] <- "1"
    start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] <- "1"
    start.Environment["NO_COLOR"] <- "1"
    start.Environment["TERM"] <- "dumb"

    let result =
        ClaimGrind.TestSupport.BoundedProcess.runUntilLost
            lost
            start
            standardInput
            maximumOutputBytes
            timeout

    {
        ExitCode = result.ExitCode
        StandardOutput = result.StandardOutput
        StandardError = result.StandardError
    }

let dotnet timeout dll arguments environment standardInput =
    dotnetUntilLost (fun () -> false) timeout dll arguments environment standardInput
