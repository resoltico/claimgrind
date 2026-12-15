namespace ClaimGrind.Server

open ClaimGrind.Application
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain

open System
open System.IO
open System.Net
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Globalization
open ClaimGrind.HostSecurity
open ClaimGrind.Server.Composition

[<NoEquality; NoComparison>]
type RequestGateLimits =
    {
        CorePermitLimit: int
        CoreQueueLimit: int
        LoginPermitLimit: int
    }

[<NoEquality; NoComparison>]
type OidcConfiguration =
    {
        Issuer: Uri
        TrustRoot: X509Certificate2 option
        ClientId: string
        ClientSecret: string
        ApiAudience: string
        CliClientId: string
        ServiceClientIds: Set<string>
    }

[<NoEquality; NoComparison>]
type WebConfiguration =
    {
        KeyRingDirectory: DirectoryInfo
        Binding: WebBinding
        ConnectionString: string
        WitnessConnectionString: string
        Certificate: ServerCertificateBundle
        SessionIdle: TimeSpan
        SessionAbsolute: TimeSpan
        RequestGate: RequestGateLimits
        Oidc: OidcConfiguration option
        Digest: DigestConfiguration option
        MetricsHost: string option
        EdgeCredential: byte array option
    }

module Configuration =
    let parseOrigin = WebBindings.parseOrigin

    let private invalid setting =
        WebStartupDiagnostics.refuse (WebStartupProblem.InvalidSetting setting)

    let private optionalText read setting =
        read setting |> Option.filter (String.IsNullOrWhiteSpace >> not)

    let private required read setting =
        optionalText read setting
        |> Option.defaultWith (fun () ->
            WebStartupDiagnostics.refuse (WebStartupProblem.MissingSetting setting))

    let private boundedInt setting maximum (raw: string) =
        match Int32.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, value when value >= 1 && value <= maximum -> value
        | _ -> invalid setting

    let private number read setting fallback maximum =
        read setting
        |> Option.map (boundedInt setting maximum)
        |> Option.defaultValue fallback

    let private trustPath (validation: StartupValidation) read setting origin =
        match read setting with
        | Some(_: string) when origin |> Option.exists (HttpsOrigins.isLocal >> not) ->
            validation.Add(WebStartupProblem.LocalEndpointRequired setting)
            None
        | Some path ->
            validation.Check(fun () ->
                if not (Path.IsPathFullyQualified path) then
                    invalid setting

                path)
        | None -> None

    let private bindingAndProbeTrust (validation: StartupValidation) read =
        let origin =
            validation.Check(fun () ->
                optionalText read WebSetting.Origin
                |> Option.defaultValue WebSettings.defaultOrigin
                |> parseOrigin)

        let address =
            validation.Check(fun () ->
                optionalText read WebSetting.ListenAddress
                |> Option.defaultValue WebSettings.defaultListenAddress
                |> WebBindings.address)

        let port =
            optionalText read WebSetting.ListenPort
            |> Option.bind (fun value ->
                validation.Check(fun () -> boundedInt WebSetting.ListenPort 65535 value))

        let binding =
            match origin, address with
            | Some origin, Some address ->
                Some
                    {
                        Origin = origin
                        ListenAddress = address
                        ListenPort = defaultArg port origin.Port
                    }
            | _ -> None

        let root =
            trustPath validation (optionalText read) WebSetting.ProbeCaCertFile origin

        binding, root

    let internal probeConfiguration () =
        let validation = StartupValidation()
        let binding, root = bindingAndProbeTrust validation WebSettings.read

        match validation.Problems with
        | [] -> Option.get binding, root
        | problems -> raise (WebConfigurationException problems)

    let private connection path setting =
        match PrivateInputs.text 8192 path with
        | Ok text when not (String.IsNullOrWhiteSpace text) -> text.Trim()
        | Ok _ -> WebStartupDiagnostics.refuse (WebStartupProblem.ConnectionFileInvalid setting)
        | Error _ -> WebStartupDiagnostics.refuse (WebStartupProblem.ConnectionFileRefused setting)

    let private oidc (validation: StartupValidation) read =
        let check setting parse =
            validation.Check(fun () -> required read setting |> parse)

        let issuer =
            check WebSetting.OidcIssuer (fun value ->
                match OidcAuthority.parse value with
                | Ok issuer -> issuer
                | Error _ -> invalid WebSetting.OidcIssuer)

        let identifier setting =
            check setting (fun (value: string) ->
                if value.Length > 256 || value <> value.Trim() then
                    invalid setting

                value)

        let clientId = identifier WebSetting.OidcClientId
        let audience = identifier WebSetting.OidcApiAudience
        let cliClient = identifier WebSetting.OidcCliClientId

        let serviceClients =
            identifier WebSetting.OidcServiceClientIds
            |> Option.bind (fun value ->
                validation.Check(fun () ->
                    let names = value.Split(',') |> Array.map _.Trim() |> Array.toList

                    if List.exists String.IsNullOrWhiteSpace names then
                        invalid WebSetting.OidcServiceClientIds

                    names))

        let secret =
            check WebSetting.OidcClientSecretFile (fun path ->
                match PrivateInputs.text 8192 path with
                | Ok value when not (String.IsNullOrWhiteSpace value) -> value.Trim()
                | _ -> WebStartupDiagnostics.refuse WebStartupProblem.OidcPrivateInputRefused)

        let namedIdentifiers =
            [
                WebSetting.OidcClientId, clientId |> Option.toList
                WebSetting.OidcApiAudience, audience |> Option.toList
                WebSetting.OidcCliClientId, cliClient |> Option.toList
                WebSetting.OidcServiceClientIds, defaultArg serviceClients []
            ]

        let counts = namedIdentifiers |> List.collect snd |> List.countBy id |> Map.ofList

        for setting, names in namedIdentifiers do
            if names |> List.exists (fun identifier -> counts[identifier] > 1) then
                validation.Add(WebStartupProblem.OidcIdentifiersOverlap setting)

        let root = trustPath validation read WebSetting.OidcCaCertFile issuer

        match issuer, clientId, audience, cliClient, serviceClients, secret with
        | Some issuer,
          Some clientId,
          Some audience,
          Some cliClient,
          Some serviceClients,
          Some secret ->
            Some
                {
                    Issuer = issuer
                    TrustRoot = None
                    ClientId = clientId
                    ClientSecret = secret
                    ApiAudience = audience
                    CliClientId = cliClient
                    ServiceClientIds = Set.ofList serviceClients
                },
            root
        | _ -> None, root

    let ownResources (configuration: WebConfiguration) =
        { new IDisposable with
            member _.Dispose() =
                try
                    configuration.Digest |> Option.iter DigestConfiguration.dispose

                    configuration.EdgeCredential
                    |> Option.iter (fun value -> CryptographicOperations.ZeroMemory value)
                finally
                    try
                        configuration.Oidc |> Option.bind _.TrustRoot |> Option.iter _.Dispose()
                    finally
                        configuration.Certificate.Dispose()
        }

    let load () =
        let values =
            WebSettings.all
            |> List.map (fun setting -> setting, WebSettings.read setting)
            |> Map.ofList

        let read setting = values[setting]
        let normal = optionalText read
        let validation = StartupValidation()

        let check setting parse =
            validation.Check(fun () -> required read setting |> parse)

        let configuredConnection =
            check WebSetting.ConnectionFile (fun path -> connection path WebSetting.ConnectionFile)

        let witnessConnection =
            check WebSetting.WitnessConnectionFile (fun path ->
                connection path WebSetting.WitnessConnectionFile)

        let certificatePath =
            check WebSetting.CertificatePath (fun path ->
                if not (Path.IsPathFullyQualified path) then
                    invalid WebSetting.CertificatePath

                path)

        let keyRingDirectory = check WebSetting.KeyRingDirectory SessionKeys.admit

        let dataKey =
            check WebSetting.DataKeyFile (fun path ->
                MasterKeyFile.read path
                |> Option.defaultWith (fun () ->
                    WebStartupDiagnostics.refuse WebStartupProblem.DataKeyFileInvalid))

        let binding, _ = bindingAndProbeTrust validation read

        let permits =
            validation.Check(fun () ->
                number
                    normal
                    WebSetting.CorePermits
                    AdmissionPolicy.maximumCorePermits
                    AdmissionPolicy.maximumCorePermits)

        let queue =
            validation.Check(fun () ->
                number
                    normal
                    WebSetting.CoreQueue
                    AdmissionPolicy.maximumQueuedWriters
                    AdmissionPolicy.maximumQueuedWriters)

        let login = validation.Check(fun () -> number normal WebSetting.LoginPermits 60 600)
        let idle = validation.Check(fun () -> number normal WebSetting.SessionIdle 30 30)

        let absolute =
            validation.Check(fun () -> number normal WebSetting.SessionAbsolute 480 480)

        match idle, absolute with
        | Some idle, Some absolute when absolute < idle ->
            validation.Add WebStartupProblem.SessionLifetimeInvalid
        | _ -> ()

        let configuredOidc, oidcRoot = oidc validation read
        let digest = DigestConfiguration.read validation read

        let hasDigest = WebSettings.digest |> List.exists (read >> Option.isSome)

        let checkPool setting minimum connection =
            match Runtime.connectionPoolCapacity connection with
            | Error RuntimePoolRefusal.InvalidConnectionString ->
                validation.Add(WebStartupProblem.ConnectionFileInvalid setting)
            | Error RuntimePoolRefusal.PoolingDisabled ->
                validation.Add(WebStartupProblem.PoolCapacityInsufficient setting)
            | Ok capacity ->
                minimum
                |> Option.iter (fun needed ->
                    if capacity < needed then
                        validation.Add(WebStartupProblem.PoolCapacityInsufficient setting))

        let primaryMinimum =
            permits
            |> Option.map (fun count ->
                AdmissionPolicy.minimumPoolCapacity count
                + (if hasDigest then AdmissionPolicy.digest else 0))

        configuredConnection
        |> Option.iter (checkPool WebSetting.ConnectionFile primaryMinimum)

        witnessConnection
        |> Option.iter (
            checkPool WebSetting.WitnessConnectionFile (Some Runtime.minimumWitnessPoolCapacity)
        )

        let metrics =
            read WebSetting.MetricsStatsdHost
            |> Option.bind (fun host ->
                validation.Check(fun () ->
                    if Uri.CheckHostName host = UriHostNameType.Unknown then
                        invalid WebSetting.MetricsStatsdHost

                    host))

        let edge =
            read WebSetting.EdgeCorrelationFile
            |> Option.bind (fun path ->
                validation.Check(fun () ->
                    match PrivateInputs.text 128 path with
                    | Ok secret ->
                        let value = secret.Trim()

                        if
                            value.Length <> 64
                            || not (
                                Seq.forall
                                    (fun ch ->
                                        (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))
                                    value
                            )
                        then
                            invalid WebSetting.EdgeCorrelationFile

                        Convert.FromHexString value
                    | Error _ -> invalid WebSetting.EdgeCorrelationFile))

        let smtpRoot =
            read WebSetting.DigestSmtpCaCertFile
            |> Option.bind (fun path ->
                validation.Check(fun () ->
                    if not (Path.IsPathFullyQualified path) then
                        invalid WebSetting.DigestSmtpCaCertFile

                    path))

        let cleanPrivateInputs () =
            dataKey |> Option.iter (fun key -> (key :> IDisposable).Dispose())
            edge |> Option.iter (fun value -> CryptographicOperations.ZeroMemory value)

        match validation.Problems with
        | problems when not (List.isEmpty problems) ->
            cleanPrivateInputs ()
            raise (WebConfigurationException problems)
        | _ ->
            let binding = Option.get binding
            let oidc = Option.get configuredOidc

            try
                // Certificate parsing and chain validation allocate resources. Open them in sequence.
                let certificate =
                    TlsCertificate.load binding.Origin.IdnHost (Option.get certificatePath)

                try
                    let root =
                        oidcRoot
                        |> Option.map (
                            PrivateTrustRoot.load (
                                WebStartupProblem.InvalidSetting WebSetting.OidcCaCertFile
                            )
                        )

                    try
                        let digest =
                            digest |> Option.map (DigestConfiguration.loadTrustRoot smtpRoot)

                        {
                            KeyRingDirectory = Option.get keyRingDirectory
                            Binding = binding
                            ConnectionString = Option.get configuredConnection
                            WitnessConnectionString = Option.get witnessConnection
                            Certificate = certificate
                            SessionIdle = TimeSpan.FromMinutes(float (Option.get idle))
                            SessionAbsolute = TimeSpan.FromMinutes(float (Option.get absolute))
                            RequestGate =
                                {
                                    CorePermitLimit = Option.get permits
                                    CoreQueueLimit = Option.get queue
                                    LoginPermitLimit = Option.get login
                                }
                            Oidc = Some { oidc with TrustRoot = root }
                            Digest = digest
                            MetricsHost = metrics
                            EdgeCredential = edge
                        },
                        Option.get dataKey
                    with _ ->
                        root |> Option.iter _.Dispose()
                        reraise ()
                with _ ->
                    certificate.Dispose()
                    reraise ()
            with _ ->
                cleanPrivateInputs ()
                reraise ()
