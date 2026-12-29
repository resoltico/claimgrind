namespace ClaimGrind.Cli

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System

[<RequireQualifiedAccess>]
type RemoteClientMode =
    | Interactive
    | Automation

[<NoComparison>]
type RemoteConfiguration =
    {
        Service: Uri
        Issuer: Uri
        ClientId: string
        /// Signs in only to approve one change. Without it the CLI cannot make a change that needs one.
        ApprovalClientId: string option
        Mode: RemoteClientMode
        SecretFile: string option
        OidcTrustRootFile: string option
        ServiceTrustRootFile: string option
    }

module RemoteConfiguration =
    let private refuse setting issue =
        Error(CliFailure.ConfigurationIssue(setting, issue))

    let private required read setting =
        match read setting with
        | None -> refuse setting ConfigurationIssue.Missing
        | Some value -> Ok value

    let private url read setting =
        required read setting
        |> Result.bind (fun value ->
            match Uri.TryCreate(value, UriKind.Absolute) with
            | true, (NonNull uri) when
                value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && uri.Scheme = Uri.UriSchemeHttps
                && uri.Host <> ""
                && not (
                    value
                    |> Seq.exists (fun ch ->
                        Char.IsWhiteSpace ch || Char.IsControl ch || ch = '\\')
                )
                ->
                let pathStart = value.IndexOfAny([| '/'; '\\'; '?'; '#' |], "https://".Length)
                let authority = if pathStart < 0 then value else value[.. pathStart - 1]

                if authority.Contains '@' || uri.Query <> "" || uri.Fragment <> "" then
                    refuse setting ConfigurationIssue.UrlComponentsRefused
                elif
                    setting = CliSetting.ServiceUrl
                    && (uri.AbsolutePath <> "/" || (pathStart >= 0 && value[pathStart..] <> "/"))
                then
                    refuse setting ConfigurationIssue.OriginRequired
                else
                    Ok uri
            | _ -> refuse setting ConfigurationIssue.HttpsRequired)

    let private absolutePath setting (path: string) =
        if IO.Path.IsPathFullyQualified path then
            Ok path
        else
            refuse setting ConfigurationIssue.AbsolutePathRequired

    let private optionalPath read setting =
        match read setting with
        | Some path -> absolutePath setting path |> Result.map Some
        | None -> Ok None

    let private clientId setting (value: string) =
        if String.IsNullOrWhiteSpace value then
            refuse setting ConfigurationIssue.ClientIdBlank
        elif value <> value.Trim() then
            refuse setting ConfigurationIssue.ClientIdPadded
        elif value.Length > CliConfigurationLimits.MaximumClientIdCodeUnits then
            refuse setting ConfigurationIssue.ClientIdTooLong
        else
            Ok value

    let private approvalClientId read =
        match read CliSetting.ApprovalClientId with
        | Some value -> clientId CliSetting.ApprovalClientId value |> Result.map Some
        | None -> Ok None

    let private mode read =
        required read CliSetting.AuthMode
        |> Result.bind (function
            | CliConfigurationLimits.Interactive -> Ok RemoteClientMode.Interactive
            | CliConfigurationLimits.Automation -> Ok RemoteClientMode.Automation
            | _ -> refuse CliSetting.AuthMode ConfigurationIssue.AuthModeUnknown)

    let private connection read =
        url read CliSetting.ServiceUrl
        |> Result.bind (fun service ->
            url read CliSetting.Issuer
            |> Result.bind (fun issuer ->
                required read CliSetting.ClientId
                |> Result.bind (clientId CliSetting.ClientId)
                |> Result.bind (fun id ->
                    mode read |> Result.map (fun mode -> service, issuer, id, mode))))

    let private presentation read =
        CliLanguage.resolve
            (fun _ -> None)
            Map.empty
            {
                Language = read CliSetting.Language
                DisplayLocale = read CliSetting.DisplayLocale
            }
        |> snd
        |> Result.map ignore

    let private trustPaths read =
        optionalPath read CliSetting.OidcTrustRoot
        |> Result.bind (fun oidc ->
            optionalPath read CliSetting.ServiceTrustRoot
            |> Result.map (fun service -> oidc, service))

    let internal fromSettings read =
        connection read
        |> Result.bind (fun (service, issuer, id, mode) ->
            let secret =
                match mode with
                | RemoteClientMode.Interactive -> Ok None
                | RemoteClientMode.Automation ->
                    required read CliSetting.SecretFile
                    |> Result.bind (absolutePath CliSetting.SecretFile)
                    |> Result.map Some

            secret
            |> Result.bind (fun secret ->
                approvalClientId read
                |> Result.bind (fun approvals ->
                    trustPaths read
                    |> Result.map (fun (oidcRoot, serviceRoot) ->
                        {
                            Service = service
                            Issuer = issuer
                            ClientId = id
                            ApprovalClientId = approvals
                            Mode = mode
                            SecretFile = secret
                            OidcTrustRootFile = oidcRoot
                            ServiceTrustRootFile = serviceRoot
                        }))))

    let internal validatePublic values =
        let read setting = Map.tryFind setting values

        let admittedConnection () =
            if
                [
                    CliSetting.ServiceUrl
                    CliSetting.Issuer
                    CliSetting.ClientId
                    CliSetting.AuthMode
                ]
                |> List.exists (fun setting -> Map.containsKey setting values)
            then
                connection read
                |> Result.map (fun (service, _, _, _) ->
                    Map.add CliSetting.ServiceUrl service.AbsoluteUri values)
            else
                Ok values

        presentation read
        |> Result.bind (fun () -> approvalClientId read)
        |> Result.bind (fun _ -> admittedConnection ())
        |> Result.bind (fun values -> trustPaths read |> Result.map (fun _ -> values))

    let internal settingSources environment profile =
        InputDiagnostics.settings
        |> List.map (fun (setting, name) ->
            let valueSource =
                match environment name with
                | Some value -> Some value, "environment"
                | None ->
                    match Map.tryFind setting profile with
                    | Some value -> Some value, "profile"
                    | None -> None, "missing"

            setting, valueSource)
        |> Map.ofList

    let internal sources readEnvironment =
        CliProfile.location readEnvironment
        |> Result.bind (fun path ->
            CliProfile.read path
            |> Result.map (fun profile -> path, settingSources readEnvironment profile))

    let internal environment name =
        Environment.GetEnvironmentVariable name |> Option.ofObj

    let private loadWith checkPreferences =
        CliProfile.location environment
        |> Result.bind CliProfile.read
        |> Result.bind (fun profile ->
            checkPreferences profile
            |> Result.bind (fun () ->
                let values = settingSources environment profile
                fromSettings (fun setting -> fst values[setting])))

    let load () = loadWith (fun _ -> Ok())

    let loadWithPreferences preferences =
        loadWith (fun profile ->
            CliLanguage.resolve environment profile preferences |> snd |> Result.map ignore)
