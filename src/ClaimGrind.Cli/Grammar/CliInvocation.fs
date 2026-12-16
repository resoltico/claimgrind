namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

[<RequireQualifiedAccess>]
type CliSchema =
    | Named of string
    | Request of string
    | Response of string

[<RequireQualifiedAccess>]
type RecoveryAttemptAction = | Check

[<RequireQualifiedAccess>]
type RecoveryAction =
    | List
    | Attempt of RecoveryAttemptAction * System.Guid

type RecoveryInvocation =
    {
        Action: RecoveryAction
        Text: bool
        Rendering: RenderingContext
    }

    member this.Language = this.Rendering.Language

[<RequireQualifiedAccess>]
type CliInvocation =
    | Help of topic: CliTopic * rendering: RenderingContext * json: bool
    | CommandHelp of words: string list * rendering: RenderingContext * json: bool
    | Version of json: bool
    | Schema of selection: CliSchema
    | Call of CliPresentationOptions
    | Batch of CliPresentationOptions
    | Shell of CliPresentationOptions
    | Recovery of RecoveryInvocation
    | Configure of action: ConfigureAction * json: bool * preferences: CliPresentationOptions
    | ConfigurationFailure of CliFailure * json: bool * language: string
    | Verb of string list

module CliInvocations =
    let private hostChoices = Map [ "--format", CommandGrammar.formats "context" ]

    let private renderingChoices = Map.ofList CommandGrammar.renderingOptions

    let private renderingArguments arguments =
        let rec split command rendering =
            function
            | [] -> List.rev command, List.rev rendering
            | "--" :: _ as rest -> List.rev command @ rest, List.rev rendering
            | argument :: rest ->
                match VerbOptions.classify [] (argument :: List.truncate 1 rest) with
                | VerbOptions.Argument.Option(name, value) :: _ when
                    Map.containsKey name renderingChoices
                    ->
                    let remaining =
                        match value with
                        | VerbOptions.OptionValue.Supplied _ -> List.tail rest
                        | _ -> rest

                    split command ((name, value) :: rendering) remaining
                | _ -> split (argument :: command) rendering rest

        split [] [] arguments

    let private suppliedValue =
        function
        | VerbOptions.OptionValue.Assigned value
        | VerbOptions.OptionValue.Supplied value -> Some value
        | VerbOptions.OptionValue.Missing
        | VerbOptions.OptionValue.Switch -> None

    let private inspectsOrCopiesSettings words =
        words
        |> List.exists (fun word ->
            word = "--show"
            || word = CliCommands.copyWithSystemTrust
            || word.StartsWith(
                CliCommands.copyWithSystemTrust + "=",
                System.StringComparison.Ordinal
            )
            || List.contains word CliCommands.aliases)

    let private renderOptions arguments =
        let command, rendering = renderingArguments arguments

        let savingSettings =
            match command with
            | "configure" :: tail -> not (inspectsOrCopiesSettings tail)
            | _ -> false

        let admit values (name, token) =
            values
            |> Result.bind (fun values ->
                let choices = renderingChoices[name]

                if Map.containsKey name values then
                    Error(UsageError.DuplicateOption name)
                else
                    match suppliedValue token with
                    | Some value when savingSettings || List.contains value choices ->
                        Ok(Map.add name value values)
                    | Some value -> Error(UsageError.InvalidChoice(name, value, choices))
                    | None -> Error(UsageError.MissingValue name))

        rendering
        |> List.fold admit (Ok Map.empty)
        |> Result.map (fun values -> command, values)

    let private options arguments =
        let rec collect operands admitted =
            function
            | [] -> Ok(List.rev operands, Map.tryFind "--format" admitted)
            | VerbOptions.Argument.Operand value :: _ when
                value.StartsWith("-", System.StringComparison.Ordinal)
                ->
                Error(UsageError.UnknownOption(value, None))
            | VerbOptions.Argument.Operand value :: tail ->
                collect (value :: operands) admitted tail
            | VerbOptions.Argument.Option(name, input) :: tail ->
                match Map.tryFind name hostChoices with
                | None -> Error(UsageError.UnknownOption(name, None))
                | Some _ when Map.containsKey name admitted ->
                    Error(UsageError.DuplicateOption name)
                | Some choices ->
                    match input with
                    | VerbOptions.OptionValue.Assigned value
                    | VerbOptions.OptionValue.Supplied value ->
                        if List.contains value choices then
                            collect operands (Map.add name value admitted) tail
                        else
                            Error(UsageError.InvalidChoice(name, value, choices))
                    | VerbOptions.OptionValue.Missing
                    | VerbOptions.OptionValue.Switch -> Error(UsageError.MissingValue name)

        if List.contains "--" arguments then
            Error(UsageError.UnknownOption("--", None))
        else
            collect [] Map.empty (VerbOptions.classify [] arguments)

    let private help topic language json =
        CliTopic.parse topic
        |> Option.map (fun topic ->
            CliInvocation.Help(topic, RenderingContext.forLanguage language, json))
        |> Option.map Ok
        |> Option.defaultValue (Error(UsageError.UnknownTopic topic))

    let private commandHelp (words: string list) language json =
        let matches =
            CommandGrammar.verbs
            |> List.filter (fun entry ->
                List.truncate words.Length (CommandGrammar.words entry) = words)

        if List.isEmpty words || List.isEmpty matches then
            Error(UsageError.UnknownCommand(String.concat " " words, []))
        else
            Ok(CliInvocation.CommandHelp(words, RenderingContext.forLanguage language, json))

    let private admitHelp tail =
        options tail
        |> Result.bind (fun (operands, format) ->
            let language = "en"
            let json = format = Some "json"

            match operands with
            | [] -> help "overview" language json
            | [ topic ] when CliTopic.parse topic |> Option.isSome -> help topic language json
            | [ topic ] when not (List.contains topic CommandGrammar.families) ->
                Error(UsageError.UnknownTopic topic)
            | words -> commandHelp words language json)

    let private schemaSelector operands =
        match operands with
        | [] -> Error(UsageError.MissingOperand "SCHEMA")
        | [ name ] -> Ok(CliSchema.Named name)
        | [ name; direction ] ->
            match Api.tryFind name, direction with
            | Some endpoint, "request" -> Ok(CliSchema.Request(Api.id endpoint))
            | Some endpoint, "response" -> Ok(CliSchema.Response(Api.id endpoint))
            | _ -> Error(UsageError.UnknownSchema(String.concat " " operands))
        | _ -> Error(UsageError.UnknownSchema(String.concat " " operands))

    let private unexpectedArgument (argument: string) =
        if argument.StartsWith("-", System.StringComparison.Ordinal) then
            UsageError.UnknownOption(argument, None)
        else
            UsageError.ExtraOperand argument

    let private admitVersion =
        function
        | [] -> Ok(CliInvocation.Version false)
        | [ "--json" ] -> Ok(CliInvocation.Version true)
        | "--json" :: argument :: _
        | argument :: _ -> Error(unexpectedArgument argument)

    let private admitSchema arguments =
        match
            arguments
            |> List.tryFind (fun (item: string) ->
                item.StartsWith("-", System.StringComparison.Ordinal))
        with
        | Some argument -> Error(unexpectedArgument argument)
        | None -> schemaSelector arguments |> Result.map CliInvocation.Schema

    let private noArguments invocation =
        function
        | [] -> Ok invocation
        | argument :: _ -> Error(unexpectedArgument argument)

    let private admitRecovery arguments =
        options arguments
        |> Result.bind (fun (operands, format) ->
            let admitted action =
                Ok(
                    CliInvocation.Recovery
                        {
                            Action = action
                            Text = format <> Some "json"
                            Rendering = RenderingContext.forLanguage "en"
                        }
                )

            match operands with
            | [ "list" ] -> admitted RecoveryAction.List
            | [ "check"; raw ] ->
                VerbOptions.uuid "ATTEMPT_ID" raw
                |> Result.bind (fun attempt ->
                    admitted (RecoveryAction.Attempt(RecoveryAttemptAction.Check, attempt)))
            | _ -> Error(UsageError.MissingOperand "list | check ATTEMPT_ID"))

    let private admitCommand command tail =
        match tail with
        | [ flag ] when List.contains flag CliCommands.aliases ->
            Ok(
                CliInvocation.Help(
                    CliCommands.commandTopic command,
                    RenderingContext.forLanguage "en",
                    false
                )
            )
        | _ ->
            match command with
            | CliCommand.Help -> admitHelp tail
            | CliCommand.Version -> admitVersion tail
            | CliCommand.Schema -> admitSchema tail
            | CliCommand.Call -> noArguments (CliInvocation.Call CliPresentationOptions.empty) tail
            | CliCommand.Recovery -> admitRecovery tail
            | CliCommand.Configure ->
                CliConfigure.admit tail
                |> Result.map (fun (updates, json) ->
                    CliInvocation.Configure(updates, json, CliPresentationOptions.empty))
            | CliCommand.Shell ->
                noArguments (CliInvocation.Shell CliPresentationOptions.empty) tail
            | CliCommand.Batch ->
                noArguments (CliInvocation.Batch CliPresentationOptions.empty) tail

    let private requestedHelp arguments =
        let prefix = VerbOptions.beforeTerminator arguments

        let withoutHelp =
            prefix
            |> List.filter (fun token -> not (List.contains token CliCommands.aliases))

        let operation =
            CommandGrammar.tryOperation withoutHelp
            |> Option.orElseWith (fun () -> CommandGrammar.tryBinaryRead withoutHelp)

        let switches =
            operation
            |> Option.map (fun entry ->
                (CommandGrammar.optionGrammar entry).Switches
                @ CommandGrammar.textSourceSwitches entry)
            |> Option.defaultValue ("--show" :: "--json" :: CommandGrammar.specialSwitches)

        let tokens = VerbOptions.classify (switches @ CliCommands.aliases) prefix

        let requested =
            tokens
            |> List.exists (function
                | VerbOptions.Argument.Option(name, VerbOptions.OptionValue.Switch)
                | VerbOptions.Argument.Operand name -> List.contains name CliCommands.aliases
                | _ -> false)

        if not requested then
            None
        else
            let operands =
                tokens
                |> List.choose (function
                    | VerbOptions.Argument.Operand name when
                        not (List.contains name CliCommands.aliases)
                        ->
                        Some name
                    | _ -> None)

            let formats =
                tokens
                |> List.choose (function
                    | VerbOptions.Argument.Option("--format", value) ->
                        match suppliedValue value with
                        | Some value -> Some("--format=" + value)
                        | None -> Some "--format"
                    | _ -> None)

            match operation, operands with
            | Some entry, _ -> Some(admitHelp (CommandGrammar.words entry @ formats))
            | None, [ head ] ->
                match CliCommand.parse head with
                | Some command ->
                    Some(
                        options formats
                        |> Result.map (fun (_, format) ->
                            CliInvocation.Help(
                                CliCommands.commandTopic command,
                                RenderingContext.forLanguage "en",
                                (format = Some "json")
                            ))
                    )
                | None when List.contains head CommandGrammar.families ->
                    Some(admitHelp (head :: formats))
                | None -> None
            | None, _ -> None

    let private admitCommandLine (arguments: string list) =
        match requestedHelp arguments, arguments with
        | Some help, _ -> help
        | None, [] ->
            Ok(
                CliInvocation.Help(
                    CliTopic.Help HelpTopic.Overview,
                    RenderingContext.forLanguage "en",
                    false
                )
            )
        | None, [ flag ] when List.contains flag CliCommands.aliases ->
            Ok(
                CliInvocation.Help(
                    CliTopic.Help HelpTopic.Overview,
                    RenderingContext.forLanguage "en",
                    false
                )
            )
        | None, flag :: tail when List.contains flag CliCommands.aliases -> admitHelp tail
        | None, head :: tail ->
            // Declared multiword tasks may share a family with an executable command.
            let operation = CommandGrammar.tryOperation arguments

            match (if operation.IsSome then None else CliCommand.parse head) with
            | Some command -> admitCommand command tail
            | None when
                operation.IsNone
                && List.contains head CommandGrammar.families
                && (tail |> List.tryHead |> Option.forall (fun token -> token.StartsWith "-"))
                ->
                admitHelp arguments
            | None -> Ok(CliInvocation.Verb arguments)

    let private applyRendering context =
        function
        | CliInvocation.Help(topic, _, json) -> CliInvocation.Help(topic, context, json)
        | CliInvocation.CommandHelp(words, _, json) ->
            CliInvocation.CommandHelp(words, context, json)
        | CliInvocation.Recovery invocation ->
            CliInvocation.Recovery { invocation with Rendering = context }
        | invocation -> invocation

    let private admitRendering arguments =
        renderOptions arguments
        |> Result.bind (fun (command, rendering) ->
            let command = CommandGrammar.normalizeGlobalPrefix command

            let flags =
                rendering |> Map.toList |> List.collect (fun (name, value) -> [ name; value ])

            let command =
                match command with
                | "configure" :: tail when inspectsOrCopiesSettings tail -> command
                | "configure" :: _ -> VerbOptions.insertOptions flags command
                | _ -> command

            let language =
                Map.tryFind "--language" rendering
                |> Option.filter (fun value -> List.contains value LocalizationPolicy.languages)
                |> Option.defaultValue "en"

            let displayLocale =
                Map.tryFind "--display-locale" rendering
                |> Option.filter (fun value ->
                    List.contains value LocalizationPolicy.displayLocales)
                |> Option.defaultWith (fun () ->
                    (LocalizationPolicy.languageOption language).displayLocale)

            let context = RenderingContext.create language displayLocale |> Option.get

            let preferences =
                {
                    Language = Map.tryFind "--language" rendering
                    DisplayLocale = Map.tryFind "--display-locale" rendering
                }

            admitCommandLine command
            |> Result.map (function
                | CliInvocation.Verb words ->
                    rendering, CliInvocation.Verb(VerbOptions.insertOptions flags words)
                | CliInvocation.Configure(action, json, _) ->
                    rendering, CliInvocation.Configure(action, json, preferences)
                | CliInvocation.Call _ -> rendering, CliInvocation.Call preferences
                | CliInvocation.Batch _ -> rendering, CliInvocation.Batch preferences
                | CliInvocation.Shell _ -> rendering, CliInvocation.Shell preferences
                | invocation -> rendering, applyRendering context invocation))

    let admit arguments =
        admitRendering arguments |> Result.map snd

    /// Defaults belong only to human verbs; explicit arguments and structured modes retain their bytes.
    let internal principalIssuer profile invocation =
        match invocation with
        | CliInvocation.Verb words ->
            let explicit =
                VerbOptions.beforeTerminator words
                |> List.exists (fun (word: string) ->
                    word = "--issuer"
                    || word.StartsWith("--issuer=", System.StringComparison.Ordinal))

            let acceptsIssuer =
                CommandGrammar.tryOperation words
                |> Option.exists (fun operation ->
                    let inputs = CommandGrammar.inputs operation

                    inputs
                    |> List.exists (fun input ->
                        input.Name = TaskInputId.Target InputTarget.PrincipalIssuer))

            match explicit, acceptsIssuer, Map.tryFind CliSetting.Issuer profile with
            | false, true, Some issuer ->
                CliInvocation.Verb(VerbOptions.insertOptions [ "--issuer"; issuer ] words)
            | _ -> invocation
        | _ -> invocation

    let private rendersPreferences =
        function
        | CliInvocation.Help _
        | CliInvocation.CommandHelp _
        | CliInvocation.Recovery _ -> true
        | CliInvocation.Verb words ->
            (CommandGrammar.tryBinaryRead words).IsSome
            || (CommandGrammar.tryOperation words |> Option.isSome)
        | CliInvocation.Version _
        | CliInvocation.Schema _
        | CliInvocation.Call _
        | CliInvocation.Batch _
        | CliInvocation.Shell _
        | CliInvocation.Configure _
        | CliInvocation.ConfigurationFailure _ -> false

    /// Resolve public preferences once at each executable or shell command boundary.
    let private admitConfiguredWithDefaults environment defaults arguments =
        admitRendering arguments
        |> Result.bind (fun (rendering, invocation) ->
            if not (rendersPreferences invocation) then
                match invocation, defaults.Language with
                | CliInvocation.Verb words, Some language when
                    not (Map.containsKey "--language" rendering)
                    ->
                    Ok(
                        CliInvocation.Verb(
                            VerbOptions.insertOptions [ "--language"; language ] words
                        )
                    )
                | _ -> Ok invocation
            else
                let profileResult = CliProfile.location environment |> Result.bind CliProfile.read
                let profile = profileResult |> Result.defaultValue Map.empty

                let preferences =
                    {
                        Language =
                            Map.tryFind "--language" rendering |> Option.orElse defaults.Language
                        DisplayLocale =
                            Map.tryFind "--display-locale" rendering
                            |> Option.orElse defaults.DisplayLocale
                    }

                let (language, _), display = CliLanguage.resolve environment profile preferences

                let json =
                    match invocation with
                    | CliInvocation.Verb words -> VerbOptions.requestedFormats words = [ "json" ]
                    | CliInvocation.Help(_, _, json)
                    | CliInvocation.CommandHelp(_, _, json) -> json
                    | CliInvocation.Recovery selected -> not selected.Text
                    | _ -> false

                let failure reason =
                    Ok(CliInvocation.ConfigurationFailure(reason, json, language))

                let suppliedLocale = Map.tryFind "--display-locale" rendering

                let help =
                    match invocation with
                    | CliInvocation.Help _
                    | CliInvocation.CommandHelp _ -> true
                    | _ -> false

                match profileResult, display with
                | Error _, Ok(context, _) when help -> Ok(applyRendering context invocation)
                | _, Error _ when help ->
                    Ok(applyRendering (RenderingContext.forLanguage language) invocation)
                | Error reason, _ -> failure reason
                | _, Error reason -> failure reason
                | Ok profile, Ok(context, _) ->
                    let configured =
                        match invocation with
                        | CliInvocation.Verb words ->
                            let defaults =
                                [
                                    if not (Map.containsKey "--language" rendering) then
                                        yield! [ "--language"; context.Language ]
                                    if suppliedLocale.IsNone then
                                        yield! [ "--display-locale"; context.DisplayLocale ]
                                ]

                            CliInvocation.Verb(VerbOptions.insertOptions defaults words)
                        | other -> applyRendering context other

                    Ok(principalIssuer profile configured))

    let admitConfiguredWith environment arguments =
        admitConfiguredWithDefaults environment CliPresentationOptions.empty arguments

    let admitConfigured arguments =
        admitConfiguredWith CliLanguage.environment arguments

    let internal admitWithPresentation preferences arguments =
        admitConfiguredWithDefaults CliLanguage.environment preferences arguments

    let internal usageLanguageWith (preferences: CliPresentationOptions) arguments =
        let _, rendering = renderingArguments arguments

        match
            rendering
            |> List.choose (fun (name, value) ->
                if name = "--language" then
                    suppliedValue value
                    |> Option.filter (fun language ->
                        List.contains language LocalizationPolicy.languages)
                else
                    None)
        with
        | [ language ] -> language
        | _ -> preferences.Language |> Option.defaultWith CliLanguage.effective

    let usageLanguage arguments =
        usageLanguageWith CliPresentationOptions.empty arguments
