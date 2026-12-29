namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open System
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

[<RequireQualifiedAccess>]
type TrustEndpoint =
    | Service
    | Oidc

[<RequireQualifiedAccess>]
type ConfigureAction =
    | Show
    | Save of Map<CliSetting, string>
    | CopyWithSystemTrust of directory: string * endpoint: TrustEndpoint option

module internal CliConfigure =
    let private authoredSettings =
        function
        | ConfigureAction.Save values -> Some values
        | _ -> None

    let private copyFlag = CliCommands.copyWithSystemTrust

    let private endpointChoices =
        [ "service", TrustEndpoint.Service; "oidc", TrustEndpoint.Oidc ]

    let private trustSetting =
        function
        | TrustEndpoint.Service -> CliSetting.ServiceTrustRoot
        | TrustEndpoint.Oidc -> CliSetting.OidcTrustRoot

    let private selectedEndpoint =
        function
        | CliSetting.ServiceTrustRoot -> Some TrustEndpoint.Service
        | CliSetting.OidcTrustRoot -> Some TrustEndpoint.Oidc
        | _ -> None

    let private freshProfileHome = "\"$(umask 077 && mktemp -d)\""

    let private copyCommand endpoint =
        let scope =
            match endpoint with
            | None -> ""
            | Some selected ->
                let token = endpointChoices |> List.find (snd >> (=) selected) |> fst
                " " + CliCommands.trustEndpoint + " " + token

        "claimgrind_copy_home="
        + freshProfileHome
        + " && claimgrind configure "
        + copyFlag
        + " \"$claimgrind_copy_home\""
        + scope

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

    let repair read action setting issue =
        let updates = action |> Option.bind authoredSettings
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
        | CliSetting.CopyDestination, ConfigurationIssue.PlatformUnsupported ->
            name, "claimgrind help configuration"
        | CliSetting.CopyDestination, _ ->
            let endpoint =
                match action with
                | Some(ConfigureAction.CopyWithSystemTrust(_, endpoint)) -> endpoint
                | _ -> None

            name, copyCommand endpoint
        | (CliSetting.OidcTrustRoot | CliSetting.ServiceTrustRoot),
          ConfigurationIssue.TrustRootRequiresLocalEndpoint ->
            let repair =
                copyCommand (selectedEndpoint setting)
                + " && export XDG_CONFIG_HOME=\"$claimgrind_copy_home\" && unset "
                + name

            (if read name |> Option.isSome then name else profileName), repair
        | (CliSetting.Profile | CliSetting.ProfileLanguage | CliSetting.ProfileDisplayLocale),
          ConfigurationIssue.PlatformUnsupported -> name, "claimgrind help configuration"
        | (CliSetting.Profile | CliSetting.ProfileLanguage | CliSetting.ProfileDisplayLocale), _ ->
            name,
            "claimgrind_profile_home="
            + freshProfileHome
            + " && export XDG_CONFIG_HOME=\"$claimgrind_profile_home\""
        | CliSetting.SecretFile, _ -> name, "export " + name + "=/ABSOLUTE/CLIENT-SECRET"
        | _, _ when updates |> Option.exists (fun values -> Map.containsKey setting values) ->
            let fix =
                match setting with
                | CliSetting.Language
                | CliSetting.DisplayLocale
                | CliSetting.ApprovalClientId
                | CliSetting.OidcTrustRoot
                | CliSetting.ServiceTrustRoot -> command + " " + settingName setting + " VALUE"
                | _ -> connection

            settingName setting, fix
        // The connection works without it, so its repair leaves the other settings alone.
        | CliSetting.ApprovalClientId, ConfigurationIssue.Missing ->
            name, command + " " + settingName setting + " ID"
        | _, ConfigurationIssue.Missing ->
            (if updates.IsSome then settingName setting else name), connection
        | (CliSetting.OidcTrustRoot | CliSetting.ServiceTrustRoot),
          ConfigurationIssue.TrustRootChangeable when read name |> Option.isSome ->
            name, "chmod go-w \"$" + name + "\""
        | _, _ when updates.IsNone && (read name |> Option.isSome) -> name, "unset " + name
        | (CliSetting.Language | CliSetting.DisplayLocale | CliSetting.ApprovalClientId | CliSetting.OidcTrustRoot | CliSetting.ServiceTrustRoot),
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
                + (value |> Option.map TerminalText.data |> Option.defaultValue "—")
                + "\t"
                + source

            [
                row "profile.json" (Some path) "profile"
                row "CLAIMGRIND_LANGUAGE" (Some(fst effective)) (snd effective)
                row "CLAIMGRIND_DISPLAY_LOCALE" (Some(fst display)) (snd display)
                for setting, name in InputDiagnostics.settings do
                    let value, source = values[setting]

                    if setting <> CliSetting.Language && setting <> CliSetting.DisplayLocale then
                        if setting = CliSetting.SecretFile then
                            row name (value |> Option.map (fun _ -> "present")) source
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

    let runWith environment preferences action json =
        let profileResult =
            CliProfile.location environment
            |> Result.bind (fun path ->
                CliProfile.read path |> Result.map (fun values -> path, values))

        let profile = profileResult |> Result.map snd |> Result.defaultValue Map.empty
        let language, display = CliLanguage.resolve environment profile preferences

        let result =
            profileResult
            |> Result.bind (fun (path, profile) ->
                match action with
                | ConfigureAction.Show ->
                    display
                    |> Result.map (fun (context, source) ->
                        shown
                            json
                            language
                            (context.DisplayLocale, source)
                            path
                            (RemoteConfiguration.settingSources environment profile))
                | ConfigureAction.Save updates ->
                    let updated =
                        Map.fold (fun values key value -> Map.add key value values) profile updates

                    updated
                    |> RemoteConfiguration.validatePublic
                    |> Result.bind (CliProfile.write path)
                    |> Result.map (fun () ->
                        let (savedLanguage, _), _ =
                            CliLanguage.resolve environment updated preferences

                        let settings =
                            updates
                            |> Map.keys
                            |> Seq.map InputDiagnostics.settingName
                            |> String.concat
                                (LocalizationPolicy.displayOption
                                    (RenderingContext.forLanguage savedLanguage).DisplayLocale)
                                    .listSeparator

                        let message =
                            MessageCatalogs.renderCli
                                savedLanguage
                                (CliMessage.ConfigurationSaved(TerminalText.data path, settings))

                        System.Text.Encoding.UTF8.GetBytes(message + "\n"))
                | ConfigureAction.CopyWithSystemTrust(directory, endpoint) ->
                    (match endpoint with
                     | Some selected -> Map.remove (trustSetting selected) profile
                     | None ->
                         profile
                         |> Map.remove CliSetting.OidcTrustRoot
                         |> Map.remove CliSetting.ServiceTrustRoot)
                    |> RemoteConfiguration.validatePublic
                    |> Result.bind (CliProfile.writeFresh directory)
                    |> Result.map (fun () -> [||]))

        fst language, result

    let admit arguments =
        let argumentValue flag =
            function
            | VerbOptions.OptionValue.Assigned value
            | VerbOptions.OptionValue.Supplied value -> Ok value
            | _ -> Error(UsageError.MissingValue flag)

        let rec collect show copy endpoint (format: string option) values =
            function
            | [] when Option.isSome endpoint && Option.isNone copy ->
                Error(UsageError.MissingOption copyFlag)
            | [] when show && Map.isEmpty values && Option.isNone copy ->
                Ok(ConfigureAction.Show, (format = Some "json"))
            | [] when show -> Error(UsageError.NotApplicable("--show", "configuration updates"))
            | [] when Option.isSome copy && Map.isEmpty values ->
                Ok(
                    ConfigureAction.CopyWithSystemTrust(Option.get copy, endpoint),
                    (format = Some "json")
                )
            | [] when Option.isSome copy ->
                Error(UsageError.NotApplicable(copyFlag, "configuration updates"))
            | [] when Map.isEmpty values -> Error UsageError.SettingRequired
            | [] -> Ok(ConfigureAction.Save values, (format = Some "json"))
            | VerbOptions.Argument.Option(flag, value) :: rest when flag = copyFlag ->
                if Option.isSome copy then
                    Error(UsageError.DuplicateOption flag)
                else
                    argumentValue flag value
                    |> Result.bind (fun directory ->
                        collect show (Some directory) endpoint format values rest)
            | VerbOptions.Argument.Option(flag, value) :: rest when flag = CliCommands.trustEndpoint ->
                if Option.isSome endpoint then
                    Error(UsageError.DuplicateOption flag)
                else
                    argumentValue flag value
                    |> Result.bind (fun raw ->
                        match endpointChoices |> List.tryFind (fst >> (=) raw) with
                        | Some(_, value) -> collect show copy (Some value) format values rest
                        | None ->
                            Error(
                                UsageError.InvalidChoice(flag, raw, List.map fst endpointChoices)
                            ))
            | VerbOptions.Argument.Option("--show", VerbOptions.OptionValue.Switch) :: rest ->
                if show then
                    Error(UsageError.DuplicateOption "--show")
                else
                    collect true copy endpoint format values rest
            | VerbOptions.Argument.Option("--show", _) :: _ ->
                Error(UsageError.NotApplicable("value", "--show"))
            | VerbOptions.Argument.Option("--format", value) :: rest ->
                if format.IsSome then
                    Error(UsageError.DuplicateOption "--format")
                else
                    argumentValue "--format" value
                    |> Result.bind (fun value ->
                        if value = "text" || value = "json" then
                            collect show copy endpoint (Some value) values rest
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
                        collect show copy endpoint format (Map.add setting value values) rest)
            | VerbOptions.Argument.Operand _ :: _ ->
                Error(UsageError.NotApplicable("operand", "configure"))

        VerbOptions.classify [ "--show" ] arguments
        |> collect false None None None Map.empty
