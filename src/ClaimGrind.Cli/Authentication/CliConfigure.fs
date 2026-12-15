namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open System
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

module internal CliConfigure =
    let private names =
        CliProfile.fields
        |> List.map (fun (setting, name) -> "--" + CommandGrammar.kebab name, setting)
        |> Map.ofList

    let private flagBySetting =
        names
        |> Map.toList
        |> List.map (fun (flag, setting) -> setting, flag)
        |> Map.ofList

    let private settingName setting =
        Map.tryFind setting flagBySetting
        |> Option.defaultWith (fun () -> InputDiagnostics.settingName setting)

    let repair read (updates: Map<CliSetting, string> option) setting issue =
        let command = "claimgrind configure"

        let connection =
            command + " --service-url URL --issuer ISSUER --client-id ID --auth-mode MODE"

        let name = InputDiagnostics.settingName setting

        let profileName =
            CliProfile.fields
            |> List.tryFind (fst >> (=) setting)
            |> Option.map (fun (_, key) -> "profile.json " + key)
            |> Option.defaultValue name

        match setting, issue with
        | (CliSetting.Profile | CliSetting.ProfileLanguage | CliSetting.ProfileDisplayLocale),
          ConfigurationIssue.PlatformUnsupported -> name, "claimgrind help configuration"
        | (CliSetting.Profile | CliSetting.ProfileLanguage | CliSetting.ProfileDisplayLocale), _ ->
            name, "export XDG_CONFIG_HOME=\"$(mktemp -d)\""
        | CliSetting.SecretFile, _ -> name, "export " + name + "=/ABSOLUTE/CLIENT-SECRET"
        | _, _ when updates |> Option.exists (fun values -> Map.containsKey setting values) ->
            let fix =
                match setting with
                | CliSetting.Language
                | CliSetting.DisplayLocale
                | CliSetting.OidcTrustRoot
                | CliSetting.ServiceTrustRoot -> command + " " + settingName setting + " VALUE"
                | _ -> connection

            settingName setting, fix
        | _, ConfigurationIssue.Missing ->
            (if updates.IsSome then settingName setting else name), connection
        | _, _ when updates.IsNone && (read name |> Option.isSome) -> name, "unset " + name
        | (CliSetting.Language | CliSetting.DisplayLocale | CliSetting.OidcTrustRoot | CliSetting.ServiceTrustRoot),
          _ -> profileName, command + " " + settingName setting + " VALUE"
        | _ -> profileName, connection

    let private shown
        json
        effective
        display
        path
        (values: Map<CliSetting, string option * string>)
        =
        let fields =
            InputDiagnostics.settings
            |> List.map (fun (setting, name) ->
                let value, source = values |> Map.find setting

                let settingValue =
                    if setting = CliSetting.SecretFile then
                        "present", JsonValue.Boolean value.IsSome
                    else
                        "value",
                        value |> Option.map JsonValue.String |> Option.defaultValue JsonValue.Null

                name, JsonValue.Object [ settingValue; "source", JsonValue.String source ])

        if not json then
            let row label value source =
                label
                + "\t"
                + (value
                   |> Option.map (
                       JsonValue.String >> WireWriter.bytes >> System.Text.Encoding.UTF8.GetString
                   )
                   |> Option.defaultValue "—")
                + "\t"
                + source

            [
                row "profile.json" (Some path) ""
                row "CLAIMGRIND_LANGUAGE" (Some(fst effective)) (snd effective)
                row "CLAIMGRIND_DISPLAY_LOCALE" (Some(fst display)) (snd display)
                for setting, name in InputDiagnostics.settings do
                    let value, source = values[setting]

                    if setting <> CliSetting.Language && setting <> CliSetting.DisplayLocale then
                        if setting = CliSetting.SecretFile then
                            row name None source
                        else
                            row name value source
            ]
            |> String.concat "\n"
            |> fun table -> System.Text.Encoding.UTF8.GetBytes(table + "\n")
        else
            JsonValue.Object
                [
                    "profileFile", JsonValue.String path
                    "effectiveLanguage",
                    JsonValue.Object
                        [
                            "value", JsonValue.String(fst effective)
                            "source", JsonValue.String(snd effective)
                        ]
                    "effectiveDisplayLocale",
                    JsonValue.Object
                        [
                            "value", JsonValue.String(fst display)
                            "source", JsonValue.String(snd display)
                        ]
                    "settings", JsonValue.Object fields
                ]
            |> WireWriter.indentedBytes

    let runWith environment preferences updates json =
        let profileResult =
            CliProfile.location environment
            |> Result.bind (fun path ->
                CliProfile.read path |> Result.map (fun values -> path, values))

        let profile = profileResult |> Result.map snd |> Result.defaultValue Map.empty
        let language, display = CliLanguage.resolve environment profile preferences

        let result =
            profileResult
            |> Result.bind (fun (path, profile) ->
                match updates with
                | None ->
                    display
                    |> Result.mapError (fun _ ->
                        ClientFailure.ConfigurationIssue(
                            CliSetting.DisplayLocale,
                            ConfigurationIssue.DisplayLocaleUnknown
                        ))
                    |> Result.map (fun (context, source) ->
                        shown
                            json
                            language
                            (context.DisplayLocale, source)
                            path
                            (RemoteConfiguration.settingSources environment profile))
                | Some updates ->
                    Map.fold (fun values key value -> Map.add key value values) profile updates
                    |> RemoteConfiguration.validatePublic
                    |> Result.bind (CliProfile.write path)
                    |> Result.map (fun () -> [||]))

        fst language, result

    let admit arguments =
        let argumentValue flag =
            function
            | VerbOptions.OptionValue.Assigned value
            | VerbOptions.OptionValue.Supplied value -> Ok value
            | _ -> Error(UsageError.MissingValue flag)

        let rec collect show (format: string option) values =
            function
            | [] when show && Map.isEmpty values -> Ok(None, (format = Some "json"))
            | [] when show -> Error(UsageError.NotApplicable("--show", "configuration updates"))
            | [] when Map.isEmpty values -> Error UsageError.SettingRequired
            | [] -> Ok(Some values, (format = Some "json"))
            | VerbOptions.Argument.Option("--show", VerbOptions.OptionValue.Switch) :: rest ->
                if show then
                    Error(UsageError.DuplicateOption "--show")
                else
                    collect true format values rest
            | VerbOptions.Argument.Option("--show", _) :: _ ->
                Error(UsageError.NotApplicable("value", "--show"))
            | VerbOptions.Argument.Option("--format", value) :: rest ->
                if format.IsSome then
                    Error(UsageError.DuplicateOption "--format")
                else
                    argumentValue "--format" value
                    |> Result.bind (fun value ->
                        if value = "text" || value = "json" then
                            collect show (Some value) values rest
                        else
                            Error(UsageError.InvalidChoice("--format", value, [ "text"; "json" ])))
            | VerbOptions.Argument.Option(flag, value) :: rest ->
                match Map.tryFind flag names with
                | None -> Error(UsageError.UnknownOption(flag, None))
                | Some setting when Map.containsKey setting values ->
                    Error(UsageError.DuplicateOption flag)
                | Some setting ->
                    argumentValue flag value
                    |> Result.bind (fun value ->
                        collect show format (Map.add setting value values) rest)
            | VerbOptions.Argument.Operand _ :: _ ->
                Error(UsageError.NotApplicable("operand", "configure"))

        VerbOptions.classify [ "--show" ] arguments |> collect false None Map.empty
