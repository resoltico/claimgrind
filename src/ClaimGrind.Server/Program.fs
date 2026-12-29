module ClaimGrind.Server.Program

open System
open System.Text
open System.Text.Json
open ClaimGrind.CommandLine
open ClaimGrind.HostSecurity
open ClaimGrind.Server
open ClaimGrind.Server.Administration

[<RequireQualifiedAccess>]
type CommandTarget =
    | Serve
    | ServeWriter
    | Probe
    | Administration of CommandName
    | Help
    | Version
    | ValidateBrowserAssets

type CommandDeclaration =
    {
        Name: string
        Synopsis: string
        Description: string
        ExitCodes: ExitCode list
        Internal: bool
        Target: CommandTarget
    }

let private exitDescriptions =
    function
    | ExitCode.Success -> "The command completed."
    | ExitCode.Rejected -> "The command was refused."
    | ExitCode.Failed -> "The command failed."
    | ExitCode.OutcomeUnknown -> "The outcome is unknown. Inspect the installation before retrying."
    | ExitCode.Diverged ->
        "Verification detected divergence, or the recovery witness disagrees with the register."
    | ExitCode.Usage -> "Correct the command invocation."
    | ExitCode.InternalError -> "An unexpected host error occurred."
    | ExitCode.Configuration -> "Correct the configuration before retrying."
    | ExitCode.Cancelled -> "The command was cancelled."

let private administrationDescription =
    function
    | CommandName.Initialize -> "Initialize the installation and its first owner."
    | CommandName.RecoverOwner -> "Recover ownership of the installation."
    | CommandName.EndAccess ->
        "End the access a person has obtained so far. End their sessions at the sign-in provider first."
    | CommandName.RotateMasterKey -> "Rotate the master key."
    | CommandName.RotateEncryptionGeneration -> "Rotate the installation encryption generation."
    | CommandName.Verify -> "Verify the installation and its stored records."
    | CommandName.Rebuild -> "Rebuild projections from a checkpoint."
    | CommandName.RepairAttachment -> "Repair the stored payload for an attachment."
    | CommandName.AdmitRestoredInstallation -> "Admit a restored installation for use."
    | CommandName.Head -> "Read the current installation head."
    | CommandName.Status -> "Read the installation status."
    | CommandName.Maintenance -> "Acquire, resume, or take over maintenance."

let private declared name arguments description codes internalCommand target =
    {
        Name = name
        Synopsis = String.concat " " (Command.ProgramName :: name :: arguments)
        Description = description
        ExitCodes = codes
        Internal = internalCommand
        Target = target
    }

let commands =
    let hostCodes =
        [
            ExitCode.Success
            ExitCode.Failed
            ExitCode.Usage
            ExitCode.InternalError
            ExitCode.Configuration
        ]

    let probeChoices = HostPaths.health |> List.map _.Name |> String.concat "|"

    [
        yield
            declared
                "serve"
                [ "[--help]" ]
                "Start the HTTPS front, which relays to the writer."
                hostCodes
                false
                CommandTarget.Serve
        yield
            declared
                "serve-writer"
                [ "[--help]" ]
                "Start the writer, which alone holds storage, keys and sign-in."
                hostCodes
                false
                CommandTarget.ServeWriter
        yield
            declared
                "probe"
                [ $"<{probeChoices}>" ]
                "Probe the configured HTTPS host."
                hostCodes
                false
                CommandTarget.Probe
        for name in CommandName.all do
            let token = CommandName.token name

            yield
                {
                    Name = token
                    Synopsis = CommandName.synopsis name
                    Description = administrationDescription name
                    ExitCodes =
                        [
                            ExitCode.Success
                            ExitCode.Rejected
                            ExitCode.Failed
                            ExitCode.OutcomeUnknown
                            ExitCode.Diverged
                            ExitCode.Usage
                            ExitCode.Configuration
                        ]
                    Internal = false
                    Target = CommandTarget.Administration name
                }
        yield
            declared
                "help"
                [ "[exit-codes]"; "[--json]" ]
                "Show commands, settings, and exit codes."
                [ ExitCode.Success; ExitCode.Usage; ExitCode.Failed ]
                false
                CommandTarget.Help
        yield
            declared
                "version"
                [ "[--json]" ]
                "Show the compiled release identity as JSON."
                [ ExitCode.Success; ExitCode.Usage; ExitCode.Failed ]
                false
                CommandTarget.Version
        yield
            declared
                "validate-browser-assets"
                [ "DIRECTORY" ]
                "Validate the packaged browser assets."
                hostCodes
                true
                CommandTarget.ValidateBrowserAssets
    ]

let private publicCommands =
    commands |> List.filter (fun command -> not command.Internal)

let tryCommand token =
    commands |> List.tryFind (fun command -> command.Name = token)

let private usage declarations issue =
    {
        Issue = issue
        Usage = declarations |> List.map _.Synopsis
    }

let admitAdministration arguments =
    match arguments with
    | token :: rest ->
        match tryCommand token with
        | Some {
                   Target = CommandTarget.Administration name
                   Synopsis = synopsis
               } -> Inputs.command name synopsis rest
        | _ ->
            Error(
                CommandInputFailure.Usage(
                    usage publicCommands (UsageError.UnknownCommand(token, []))
                )
            )
    | [] ->
        Error(CommandInputFailure.Usage(usage publicCommands (UsageError.MissingOperand "COMMAND")))

let private write (bytes, code) =
    try
        use output = StandardSinks.output ()
        Replies.write output (bytes, code, false)
    with _ ->
        ExitCode.value ExitCode.Failed

let private exitCodes =
    publicCommands
    |> List.collect _.ExitCodes
    |> List.distinct
    |> List.sortBy ExitCode.value

let private serveSettings () =
    [
        for command, required, optional in
            [
                "serve", WebSettings.frontRequired, WebSettings.frontOptional
                "serve-writer", WebSettings.writerRequired, WebSettings.writerOptional
            ] do
            for setting in required do
                yield command, WebSettings.token setting, true, WebSettings.guidance setting

            for setting in optional do
                yield command, WebSettings.token setting, false, WebSettings.guidance setting
    ]

let private help json exitsOnly =
    let settings = serveSettings ()

    let exitLines =
        exitCodes
        |> List.map (fun code -> $"  {ExitCode.value code}  {exitDescriptions code}")

    let bytes =
        if json then
            JsonSerializer.SerializeToUtf8Bytes(
                {|
                    kind = "HELP"
                    commands =
                        [|
                            for command in publicCommands do
                                if not exitsOnly then
                                    yield
                                        {|
                                            name = command.Name
                                            synopsis = command.Synopsis
                                            description = command.Description
                                            exitCodes =
                                                command.ExitCodes
                                                |> List.map ExitCode.value
                                                |> List.toArray
                                        |}
                        |]
                    probes =
                        [|
                            if not exitsOnly then
                                for probe in HostPaths.health do
                                    yield
                                        {|
                                            name = probe.Name
                                            path = probe.Route.Path
                                            description = probe.Description
                                        |}
                        |]
                    settings =
                        [|
                            if not exitsOnly then
                                for command, name, required, description in settings do
                                    yield
                                        {|
                                            command = command
                                            name = name
                                            required = required
                                            description = description
                                        |}
                        |]
                    administrationSettings =
                        [|
                            if not exitsOnly then
                                for _, name, description in AdministrationSettings.entries do
                                    yield
                                        {|
                                            name = name
                                            description = description
                                        |}
                        |]
                    exitCodes =
                        exitCodes
                        |> List.map (fun code ->
                            {|
                                code = ExitCode.value code
                                description = exitDescriptions code
                            |})
                        |> List.toArray
                |}
            )
        else
            [
                if not exitsOnly then
                    yield "Commands"

                    for command in publicCommands do
                        yield $"  {command.Synopsis}  {command.Description}"

                    yield ""
                    yield "Probe targets"

                    for probe in HostPaths.health do
                        yield $"  {probe.Name}  {probe.Description}"

                    yield ""
                    yield "Host settings"

                    for command, name, required, description in settings do
                        let requirement = if required then "required" else "optional"
                        yield $"  {command}: {name} ({requirement})  {description}"

                    yield ""
                    yield "Administration settings"

                    for _, name, description in AdministrationSettings.entries do
                        yield $"  {name}  {description}"

                    yield ""
                yield "Exit codes"
                yield! exitLines
            ]
            |> String.concat Environment.NewLine
            |> Encoding.UTF8.GetBytes

    write (bytes, ExitCode.value ExitCode.Success)

let private execute command arguments =
    let refuse issue =
        usage [ command ] issue |> Replies.usage |> write

    let extra () =
        refuse (UsageError.NotApplicable("arguments", command.Name))

    match command.Target, arguments with
    | CommandTarget.Serve, [] -> HostProgram.runCommand HostProgram.serve
    | CommandTarget.Serve, [ "--help" ] -> help false false
    | CommandTarget.ServeWriter, [] -> HostProgram.runCommand HostProgram.serveWriter
    | CommandTarget.ServeWriter, [ "--help" ] -> help false false
    | CommandTarget.Probe, [] -> refuse (UsageError.MissingOperand "target")
    | CommandTarget.Probe, [ target ] ->
        // Inside the writer, the private health socket answers every target with its reasons;
        // elsewhere the public origin answers its targets with a status alone.
        let healthSocket =
            WebSettings.read WebSetting.WriterHealthSocket
            |> Option.filter (String.IsNullOrWhiteSpace >> not)

        let offered =
            match healthSocket with
            | Some _ -> HostPaths.health
            | None -> HostPaths.health |> List.filter _.Public

        match offered |> List.tryFind (fun probe -> probe.Name = target), healthSocket with
        | Some probe, Some socket ->
            HostProgram.runCommand (fun () ->
                WebProbe.runPrivate socket probe.Route.Path |> _.GetAwaiter().GetResult())
        | Some probe, None ->
            HostProgram.runCommand (fun () ->
                WebProbe.run probe.Route.Path |> _.GetAwaiter().GetResult())
        | None, _ ->
            let allowed = offered |> List.map _.Name
            refuse (UsageError.InvalidChoice("target", target, allowed))
    | CommandTarget.ValidateBrowserAssets, [ directory ] ->
        HostProgram.runCommand (fun () ->
            PublicAssets.Inventory directory |> ignore
            ExitCode.value ExitCode.Success)
    | CommandTarget.Help, [] -> help false false
    | CommandTarget.Help, [ "--json" ] -> help true false
    | CommandTarget.Help, [ "exit-codes" ] -> help false true
    | CommandTarget.Help, [ "exit-codes"; "--json" ] -> help true true
    | CommandTarget.Version, ([] | [ "--json" ]) -> Replies.version () |> write
    | CommandTarget.Administration name, _ ->
        Administration.Program.run name command.Synopsis arguments
    | _ -> extra ()

[<EntryPoint>]
let main arguments =
    match Array.toList arguments with
    | [ "--help" ] -> help false false
    | [] ->
        usage publicCommands (UsageError.MissingOperand "COMMAND")
        |> Replies.usage
        |> write
    | token :: tail ->
        match tryCommand token with
        | Some command -> execute command tail
        | None ->
            usage publicCommands (UsageError.UnknownCommand(token, []))
            |> Replies.usage
            |> write
