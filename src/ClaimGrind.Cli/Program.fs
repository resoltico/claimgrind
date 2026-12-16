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

let private withRemote (processor: RemoteFrameProcessor) action =
    use processor = processor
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

let private remote streams session language render preferences =
    withRemote
        (RemoteFrameProcessor.ForStructured(streams, language, render, preferences))
        (fun processor ->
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

    let processor =
        new RemoteFrameProcessor(
            System.IO.Stream.Null,
            output,
            errors,
            CliInvocations.usageLanguage arguments
        )

    withRemote processor (fun processor ->
        VerbRunner.run io processor arguments CancellationToken.None
        |> _.GetAwaiter().GetResult())

let private configure output errors action json preferences =
    let language, result =
        CliConfigure.runWith RemoteConfiguration.environment preferences action json

    match result with
    | Ok bytes ->
        if bytes.Length > 0 then
            let destination =
                match action with
                | ConfigureAction.Save _ -> errors
                | _ -> output

            writeOutputBytes destination bytes

        ExitCode.value ExitCode.Success
    | Error reason ->
        ReplyText.writeConfigurationFailure output errors json language (Some action) reason

let internal run output errors openInput prepareProfileWrite argv =
    try
        match CliInvocations.admitConfigured (Array.toList argv) with
        | Ok(CliInvocation.Call preferences) ->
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
                preferences
        | Ok(CliInvocation.Batch preferences) ->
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
                preferences
        | Ok(CliInvocation.Shell preferences) -> ShellRuntime.run output errors preferences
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
                let destination =
                    if selected.Text && result.ExitCode <> ExitCode.value ExitCode.Success then
                        errors
                    else
                        output

                destination.Write result.Bytes
                destination.Flush()
                result.ExitCode
            with _ ->
                if result.MayChange then
                    ExitCode.value ExitCode.OutcomeUnknown
                else
                    ExitCode.value ExitCode.Failed
        | Ok(CliInvocation.Configure(action, json, rendering)) ->
            match action with
            | ConfigureAction.Show -> ()
            | ConfigureAction.Save _
            | ConfigureAction.CopyWithSystemTrust _ -> prepareProfileWrite ()

            configure output errors action json rendering
        | Ok(CliInvocation.ConfigurationFailure(reason, json, language)) ->
            ReplyText.writeConfigurationFailure output errors json language None reason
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
    | OutputFailed _ -> CliFailure.exitCode CliFailure.OutputFailed |> ExitCode.value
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
        run output errors Console.OpenStandardInput CliProfile.usePrivateCreationMask argv
    with _ ->
        ExitCode.value ExitCode.InternalError
