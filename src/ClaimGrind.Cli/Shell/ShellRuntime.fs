namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open System
open System.IO
open System.Runtime.InteropServices
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

/// Terminal and signal ownership stay outside the injected sequential shell session.
module internal ShellRuntime =
    type private AdmissionFailure =
        | InteractiveRequired
        | ConfigurationFailure of ClientFailure

    let private configured preferences =
        if Console.IsInputRedirected then
            Error InteractiveRequired
        else
            RemoteConfiguration.loadWithPreferences preferences
            |> Result.mapError ConfigurationFailure
            |> Result.bind (fun configuration ->
                match configuration.Mode with
                | RemoteClientMode.Interactive -> Ok configuration
                | RemoteClientMode.Automation -> Error InteractiveRequired)

    let private signals (session: ShellSession) action =
        let interrupt =
            ConsoleCancelEventHandler(fun _ event ->
                event.Cancel <- true
                session.Interrupt())

        Console.CancelKeyPress.AddHandler interrupt

        let termination =
            if OperatingSystem.IsWindows() then
                None
            else
                Some(
                    PosixSignalRegistration.Create(
                        PosixSignal.SIGTERM,
                        Action<PosixSignalContext>(fun context ->
                            context.Cancel <- true
                            session.Stop())
                    )
                )

        try
            action ()
        finally
            Console.CancelKeyPress.RemoveHandler interrupt
            termination |> Option.iter _.Dispose()

    let run (output: Stream) (errors: Stream) preferences =
        let notice = System.Text.Encoding.UTF8.GetBytes ClaimGrind.Wire.LegalNotice.summary
        errors.Write(notice, 0, notice.Length)
        errors.Flush()

        match configured preferences with
        | Error InteractiveRequired ->
            CliDiscovery.writeText
                errors
                (MessageCatalogs.renderCli
                    (CliLanguage.effective ())
                    CliMessage.ShellInteractiveRequired
                 + Environment.NewLine)

            ExitCode.value ExitCode.Usage
        | Error(ConfigurationFailure failure) ->
            ReplyText.writeConfigurationFailure
                output
                errors
                false
                (preferences.Language |> Option.defaultWith CliLanguage.effective)
                None
                failure
        | Ok configuration ->
            let streams =
                {
                    Input = Stream.Null
                    Output = output
                    Errors = errors
                }

            use processor = RemoteFrameProcessor.ForShell(streams, configuration)

            use terminal =
                new ShellTerminal(
                    CliDiscovery.writeText errors,
                    ClaimGrind.Cli.FrameReader.MaximumBytes
                )

            let console =
                {
                    Read = fun history prompt -> terminal.Read(history, prompt)
                    Interrupt = terminal.Interrupt
                    CancelRead = terminal.CancelRead
                    Output = output
                    Errors = errors
                    ReviewInteractive = not Console.IsOutputRedirected
                }

            let session =
                ShellSession(
                    TimeProvider.System,
                    console,
                    processor,
                    presentation = preferences,
                    confirmationStalled =
                        (fun () -> Environment.Exit(ExitCode.value ExitCode.Cancelled))
                )

            try
                signals session (fun () -> session.Run().GetAwaiter().GetResult())
            with error ->
                processor.Failure error
