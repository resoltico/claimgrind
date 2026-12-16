module ClaimGrind.Cli.Program

open ClaimGrind.CommandLine

open ClaimGrind.Domain
open ClaimGrind.HostSecurity
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

open System
open System.Text
open System.Threading
open System.Runtime.InteropServices

open CliDiscovery

let private withRemote (streams: RemoteStreams) language render action =
    let input = streams.Input
    let output = streams.Output
    let errors = streams.Errors
    use processor = new RemoteFrameProcessor(input, output, errors, language, render)
    let cancelled = ExitCode.value ExitCode.Cancelled

    // A cancelled confirmation gets a deadline even if its output sink stalls.
    use confirmationDeadline =
        new Timer((fun _ -> Environment.Exit cancelled), null, Timeout.Infinite, Timeout.Infinite)

    let stop () =
        match processor.TryInterruptConfirmation() with
        | Some true ->
            try
                confirmationDeadline.Change(
                    CliConfirmation.publicationTimeout,
                    Timeout.InfiniteTimeSpan
                )
                |> ignore
            with :? ObjectDisposedException ->
                ()
        | Some false -> ()
        | None -> Environment.Exit(processor.Interrupt())

    let interrupt =
        ConsoleCancelEventHandler(fun _ event ->
            event.Cancel <- true
            stop ())

    let registrations =
        if OperatingSystem.IsWindows() then
            []
        else
            [ PosixSignal.SIGINT; PosixSignal.SIGTERM ]
            |> List.map (fun signal ->
                PosixSignalRegistration.Create(
                    signal,
                    Action<PosixSignalContext>(fun context ->
                        context.Cancel <- true
                        stop ())
                ))

    Console.CancelKeyPress.AddHandler interrupt

    try
        try
            action processor
        with error ->
            processor.Failure error
    finally
        Console.CancelKeyPress.RemoveHandler interrupt
        registrations |> List.iter _.Dispose()

let private remote streams session language render =
    withRemote streams language render (fun processor ->
        if session then
            processor.Session CancellationToken.None
        else
            processor.Call CancellationToken.None)

let private verb (output: System.IO.Stream) (errors: System.IO.Stream) arguments =
    let console =
        {
            IsInteractive =
                not Console.IsInputRedirected
                && (VerbOptions.requestedFormats arguments = [ "json" ]
                    || not Console.IsOutputRedirected)
            ReadLine = fun () -> Console.ReadLine() |> Option.ofObj
            Write =
                fun bytes ->
                    withOutput (fun () ->
                        output.Write(bytes: byte array)
                        output.Flush())
        }

    let io =
        {
            Output = output
            Errors = errors
            Review = console
            ReadConfirmation = None

        }

    withRemote
        {
            Input = System.IO.Stream.Null
            Output = output
            Errors = errors
        }
        (CliInvocations.usageLanguage arguments)
        (fun reply -> reply.Bytes)
        (fun processor ->
            VerbRunner.run io processor arguments CancellationToken.None
            |> _.GetAwaiter().GetResult())

let private configurationText (report: ConfigurationReport) =
    let language, languageSource = report.EffectiveLanguage
    let display, displaySource = report.EffectiveDisplayLocale
    let message = MessageCatalogs.renderCli language
    let safe = TerminalText.data

    [
        message (CliMessage.ConfigurationProfileFile(safe report.ProfileFile))
        message (CliMessage.ConfigurationLanguage(safe language, safe languageSource))
        message (CliMessage.ConfigurationDisplayLocale(safe display, safe displaySource))

        for name, value, source in report.Settings do
            let rendered =
                match value with
                | ConfiguredValue.Public(Some value) -> safe value
                | ConfiguredValue.SecretFilePresent true -> message CliMessage.ConfigurationPresent
                | ConfiguredValue.Public None
                | ConfiguredValue.SecretFilePresent false -> message CliMessage.ConfigurationUnset

            $"{name}: {rendered} ({safe source})"
    ]
    |> String.concat "\n"
    |> fun value -> value + "\n"

let private configure output errors invocation =
    let completed =
        match invocation with
        | ConfigurationInvocation.Show true ->
            CliConfigure.show () |> Result.map (writeOutputBytes output)
        | ConfigurationInvocation.Show false ->
            CliConfigure.report () |> Result.map (configurationText >> writeText output)
        | ConfigurationInvocation.Save updates ->
            CliConfigure.save updates
            |> Result.map (fun language ->
                MessageCatalogs.renderCli language CliMessage.ConfigurationSaved + "\n"
                |> writeText output)

    match completed, invocation with
    | Ok(), _ -> ExitCode.value ExitCode.Success
    | Error reason, ConfigurationInvocation.Show true ->
        let reply = CliReply.local reason
        writeBytes output reply.Bytes
        reply.ExitCode
    | Error reason, _ ->
        MessageCatalogs.renderCli (CliLanguage.effective ()) (CliMessage.Failure reason)
        + "\n"
        |> writeText errors

        CliFailure.exitCode CliFailurePhase.Direct reason |> ExitCode.value

let internal run output errors openInput argv =
    try
        match CliInvocations.admitConfigured (Array.toList argv) with
        | Ok CliInvocation.Call ->
            use input = openInput ()

            remote
                {
                    Input = input
                    Output = output
                    Errors = errors
                }
                false
                "en"
                (fun reply -> reply.Bytes)
        | Ok CliInvocation.Batch ->
            use input = openInput ()

            remote
                {
                    Input = input
                    Output = output
                    Errors = errors
                }
                true
                "en"
                (fun reply -> reply.Bytes)
        | Ok CliInvocation.Shell -> ShellRuntime.run output errors
        | Ok(CliInvocation.Recovery selected) ->
            let result =
                let console =
                    {
                        IsInteractive =
                            not Console.IsInputRedirected && not Console.IsOutputRedirected
                        ReadLine = fun () -> Console.ReadLine() |> Option.ofObj
                        Write =
                            fun bytes ->
                                errors.Write(bytes: byte array)
                                errors.Flush()
                    }

                RecoveryCommand.run selected console CancellationToken.None
                |> _.GetAwaiter().GetResult()

            try
                output.Write result.Bytes
                output.Flush()
                result.ExitCode
            with _ ->
                if result.MayChange then
                    ExitCode.value ExitCode.OutcomeUnknown
                else
                    CliFailure.exitCode CliFailurePhase.Direct CliFailure.OutputFailed
                    |> ExitCode.value
        | Ok(CliInvocation.Configure invocation) -> configure output errors invocation
        | Ok(CliInvocation.Verb arguments) -> verb output errors arguments
        | Ok invocation ->
            discovery
                output
                errors
                (fun () -> CliInvocations.usageLanguage (Array.toList argv))
                invocation
        | Error issue ->
            unsupported
                errors
                (CliInvocations.usageLanguage (Array.toList argv))
                (Array.toList argv)
                issue
    with
    | OutputFailed _ ->
        CliFailure.exitCode CliFailurePhase.Direct CliFailure.OutputFailed
        |> ExitCode.value
    | _ ->
        try
            writeText
                errors
                (ContractDiscovery.message (CliMessages.key CliMessage.BeforeDispatchFailure)
                 + Environment.NewLine)
        with _ ->
            ()

        ExitCode.value ExitCode.InternalError

[<EntryPoint>]
let main argv =
    try
        use output = StandardSinks.output ()
        use errors = StandardSinks.errors ()
        run output errors Console.OpenStandardInput argv
    with _ ->
        ExitCode.value ExitCode.InternalError
