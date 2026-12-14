module internal ClaimGrind.Cli.CliDiscovery

open ClaimGrind.CommandLine

open System
open System.Text
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

let writeBytes (output: System.IO.Stream) (bytes: byte array) =
    output.Write bytes

    if bytes.Length = 0 || bytes[bytes.Length - 1] <> byte '\n' then
        output.WriteByte(byte '\n')

    output.Flush()

let writeText (output: System.IO.Stream) (value: string) =
    output.Write(Encoding.UTF8.GetBytes value)
    output.Flush()

exception OutputFailed of exn

/// Tag only stdout failures; stderr and unrelated I/O remain failures.
let withOutput action =
    try
        action ()
    with
    | :? System.IO.IOException as error -> raise (OutputFailed error)
    | error when ClaimGrind.HostSecurity.StandardSinks.isBrokenPipe error ->
        raise (OutputFailed error)

let writeOutputBytes output bytes =
    withOutput (fun () -> writeBytes output bytes)

let writeOutputText output value =
    withOutput (fun () -> writeText output value)

let unsupported errors language arguments issue =
    writeText errors (UsageText.renderHost language arguments issue)

    ExitCode.value ExitCode.Usage

let writeDiscovery output errors language command missing response =
    match response with
    | Some bytes ->
        writeOutputBytes output bytes
        ExitCode.value ExitCode.Success
    | None -> unsupported errors (language ()) [ command ] missing

let discovery output errors fallbackLanguage =
    function
    | CliInvocation.Help(topic, language, json) ->
        let text = ContractDiscovery.helpTopic language topic

        if json then
            let operations =
                if
                    topic = CliTopic.Help HelpTopic.Overview
                    || topic = CliTopic.Help HelpTopic.Verbs
                then
                    CommandGrammar.verbs
                else
                    []

            Discovery.helpJson language (CliTopic.token topic) text operations
            |> writeOutputBytes output
        else
            writeOutputText output text

        ExitCode.value ExitCode.Success
    | CliInvocation.CommandHelp(words, language, json) ->
        if json then
            Discovery.commandHelpJson language words
            |> writeDiscovery
                output
                errors
                (fun () -> language.Language)
                "help"
                (UsageError.UnknownCommand(String.concat " " words, []))
        else
            match Discovery.commandHelp language words with
            | Some text ->
                writeOutputText output text
                ExitCode.value ExitCode.Success
            | None ->
                unsupported
                    errors
                    language.Language
                    words
                    (UsageError.UnknownCommand(String.concat " " words, []))
    | CliInvocation.Version false ->
        writeOutputText output (BuildIdentity.current.Version + Environment.NewLine)
        ExitCode.value ExitCode.Success
    | CliInvocation.Version true ->
        Discovery.versionJson () |> writeOutputBytes output
        ExitCode.value ExitCode.Success
    | CliInvocation.Schema selection ->
        let selector =
            match selection with
            | CliSchema.Named name -> name
            | CliSchema.Request endpoint -> endpoint + " request"
            | CliSchema.Response endpoint -> endpoint + " response"

        Discovery.schema selection
        |> writeDiscovery
            output
            errors
            fallbackLanguage
            "schema"
            (UsageError.UnknownSchema selector)
    | _ -> unsupported errors "en" [] (UsageError.NotApplicable("arguments", "command"))
