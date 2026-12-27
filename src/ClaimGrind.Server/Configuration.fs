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
        CliApprovalClientId: string
        WebApprovalClientId: string
        WebApprovalClientSecret: string
        ServiceClientIds: Set<string>
        AcceptedMethods: AcceptedMethods
    }

/// The writer: storage, keys, sessions and identity. Its binding names the public origin; the
/// front alone listens on it and admits network peers.
[<NoEquality; NoComparison>]
type WriterConfiguration =
    {
        KeyRingDirectory: DirectoryInfo
        Binding: WebBinding
        ConnectionString: string
        WitnessConnectionString: string
        /// Continuous verification's SELECT-only login.
        AuditorConnectionString: string
        AuditAuthorityInterval: TimeSpan
        AuditFullInterval: TimeSpan
        SessionIdle: TimeSpan
        SessionAbsolute: TimeSpan
        RequestGate: RequestGateLimits
        Oidc: OidcConfiguration option
        Digest: DigestConfiguration option
        MetricsHost: string option
        Socket: string
        /// The private health socket, in a directory only the writer's user can enter; only that
        /// user is admitted on it.
        HealthSocket: string
        /// The only account admitted on the socket: the front's user and group, neither of them 0.
        Peer: PeerCredentials
    }

/// The internet-facing front: TLS, public documents and relay to the writer socket.
[<NoEquality; NoComparison>]
type FrontConfiguration =
    {
        Binding: WebBinding
        Certificate: ServerCertificateBundle
        EdgeCredential: byte array option
        Socket: string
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

    let private boundedInt setting minimum maximum (raw: string) =
        match Int32.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, value when value >= minimum && value <= maximum -> value
        | _ -> invalid setting

    let private numberFrom minimum read setting fallback maximum =
        read setting
        |> Option.map (boundedInt setting minimum maximum)
        |> Option.defaultValue fallback

    let private number read setting fallback maximum =
        numberFrom 1 read setting fallback maximum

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
                validation.Check(fun () -> boundedInt WebSetting.ListenPort 1 65535 value))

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
        let cliApprovalClient = identifier WebSetting.OidcCliApprovalClientId
        let webApprovalClient = identifier WebSetting.OidcWebApprovalClientId

        let serviceClients =
            identifier WebSetting.OidcServiceClientIds
            |> Option.bind (fun value ->
                validation.Check(fun () ->
                    let names = value.Split(',') |> Array.map _.Trim() |> Array.toList

                    if List.exists String.IsNullOrWhiteSpace names then
                        invalid WebSetting.OidcServiceClientIds

                    names))

        let acceptedMethods =
            validation.Check(fun () -> required read WebSetting.OidcAcceptedAmr)
            |> Option.bind (fun value ->
                match AcceptedMethods.parse value with
                | Ok methods -> Some methods
                | Error problems ->
                    for problem in problems do
                        validation.Add(
                            match problem with
                            | MethodListProblem.Malformed ->
                                WebStartupProblem.InvalidSetting WebSetting.OidcAcceptedAmr
                            | MethodListProblem.Insufficient(value, shows) ->
                                WebStartupProblem.OidcMethodInsufficient(value, shows)
                        )

                    None)

        let secretFrom setting =
            check setting (fun path ->
                match PrivateInputs.text 8192 path with
                | Ok value when not (String.IsNullOrWhiteSpace value) -> value.Trim()
                | _ ->
                    WebStartupDiagnostics.refuse (
                        WebStartupProblem.OidcPrivateInputRefused setting
                    ))

        let secret = secretFrom WebSetting.OidcClientSecretFile
        let webApprovalSecret = secretFrom WebSetting.OidcWebApprovalClientSecretFile

        let namedIdentifiers =
            [
                WebSetting.OidcClientId, clientId |> Option.toList
                WebSetting.OidcApiAudience, audience |> Option.toList
                WebSetting.OidcCliClientId, cliClient |> Option.toList
                WebSetting.OidcCliApprovalClientId, cliApprovalClient |> Option.toList
                WebSetting.OidcWebApprovalClientId, webApprovalClient |> Option.toList
                WebSetting.OidcServiceClientIds, defaultArg serviceClients []
            ]

        let counts = namedIdentifiers |> List.collect snd |> List.countBy id |> Map.ofList

        for setting, names in namedIdentifiers do
            if names |> List.exists (fun identifier -> counts[identifier] > 1) then
                validation.Add(WebStartupProblem.OidcIdentifiersOverlap setting)

        let root = trustPath validation read WebSetting.OidcCaCertFile issuer

        match
            issuer,
            clientId,
            audience,
            cliClient,
            cliApprovalClient,
            webApprovalClient,
            serviceClients,
            acceptedMethods,
            secret,
            webApprovalSecret
        with
        | Some issuer,
          Some clientId,
          Some audience,
          Some cliClient,
          Some cliApprovalClient,
          Some webApprovalClient,
          Some serviceClients,
          Some acceptedMethods,
          Some secret,
          Some webApprovalSecret ->
            Some
                {
                    Issuer = issuer
                    TrustRoot = None
                    ClientId = clientId
                    ClientSecret = secret
                    ApiAudience = audience
                    CliClientId = cliClient
                    CliApprovalClientId = cliApprovalClient
                    WebApprovalClientId = webApprovalClient
                    WebApprovalClientSecret = webApprovalSecret
                    ServiceClientIds = Set.ofList serviceClients
                    AcceptedMethods = acceptedMethods
                },
            root
        | _ -> None, root

    let ownResources (configuration: WriterConfiguration) =
        { new IDisposable with
            member _.Dispose() =
                try
                    configuration.Digest |> Option.iter DigestConfiguration.dispose
                finally
                    configuration.Oidc |> Option.bind _.TrustRoot |> Option.iter _.Dispose()
        }

    let ownFrontResources (configuration: FrontConfiguration) =
        { new IDisposable with
            member _.Dispose() =
                try
                    configuration.EdgeCredential
                    |> Option.iter (fun value -> CryptographicOperations.ZeroMemory value)
                finally
                    configuration.Certificate.Dispose()
        }

    let private socketAt setting (validation: StartupValidation) read =
        validation.Check(fun () ->
            required read setting
            |> fun path ->
                if not (Path.IsPathFullyQualified path) then
                    invalid setting

                path)

    let private socketPath = socketAt WebSetting.WriterSocket

    let private edgeCredential (validation: StartupValidation) read =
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
                                (fun ch -> (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))
                                value
                        )
                    then
                        invalid WebSetting.EdgeCorrelationFile

                    Convert.FromHexString value
                | Error _ -> invalid WebSetting.EdgeCorrelationFile))

    let private metricsHost (validation: StartupValidation) read =
        read WebSetting.MetricsStatsdHost
        |> Option.bind (fun host ->
            validation.Check(fun () ->
                if Uri.CheckHostName host = UriHostNameType.Unknown then
                    invalid WebSetting.MetricsStatsdHost

                host))

    let private snapshot () =
        let values =
            WebSettings.all
            |> List.map (fun setting -> setting, WebSettings.read setting)
            |> Map.ofList

        fun setting -> values[setting]

    let loadFront () =
        let read = snapshot ()
        let normal = optionalText read
        let validation = StartupValidation()

        let certificatePath =
            validation.Check(fun () ->
                let path = required read WebSetting.CertificatePath

                if not (Path.IsPathFullyQualified path) then
                    invalid WebSetting.CertificatePath

                path)

        let socket = socketPath validation read
        let binding, _ = bindingAndProbeTrust validation read
        let edge = edgeCredential validation normal

        match validation.Problems with
        | problems when not (List.isEmpty problems) ->
            edge |> Option.iter (fun value -> CryptographicOperations.ZeroMemory value)
            raise (WebConfigurationException problems)
        | _ ->
            let binding = Option.get binding

            try
                {
                    Binding = binding
                    Certificate =
                        TlsCertificate.load binding.Origin.IdnHost (Option.get certificatePath)
                    EdgeCredential = edge
                    Socket = Option.get socket
                }
            with _ ->
                edge |> Option.iter (fun value -> CryptographicOperations.ZeroMemory value)
                reraise ()

    let loadWriter () =
        let read = snapshot ()
        let normal = optionalText read
        let validation = StartupValidation()

        let check setting parse =
            validation.Check(fun () -> required read setting |> parse)

        let configuredConnection =
            check WebSetting.ConnectionFile (fun path -> connection path WebSetting.ConnectionFile)

        let witnessConnection =
            check WebSetting.WitnessConnectionFile (fun path ->
                connection path WebSetting.WitnessConnectionFile)

        let auditorConnection =
            check WebSetting.AuditorConnectionFile (fun path ->
                connection path WebSetting.AuditorConnectionFile)

        let authorityInterval =
            validation.Check(fun () -> number normal WebSetting.AuditAuthorityInterval 300 3600)

        let fullInterval =
            validation.Check(fun () -> number normal WebSetting.AuditFullInterval 24 168)

        let socket = socketPath validation read
        let healthSocket = socketAt WebSetting.WriterHealthSocket validation read

        // Root may not be the peer: it would admit any process that gained root in the front.
        let account setting =
            check setting (fun raw ->
                match UInt32.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture) with
                | true, value when value <> 0u -> value
                | _ -> invalid setting)

        let peerUser = account WebSetting.WriterPeerUser
        let peerGroup = account WebSetting.WriterPeerGroup

        let keyRingDirectory = check WebSetting.KeyRingDirectory SessionKeys.admit

        let dataKey =
            check WebSetting.DataKeyFile (fun path ->
                MasterKeyFile.read path
                |> Option.defaultWith (fun () ->
                    WebStartupDiagnostics.refuse WebStartupProblem.DataKeyFileInvalid))

        let ledgerKey =
            check WebSetting.LedgerKeyFile (fun path ->
                LedgerKeyFile.read path
                |> Option.defaultWith (fun () ->
                    WebStartupDiagnostics.refuse WebStartupProblem.LedgerKeyFileInvalid))

        let origin =
            validation.Check(fun () ->
                optionalText read WebSetting.Origin
                |> Option.defaultValue WebSettings.defaultOrigin
                |> parseOrigin)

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
        // A page learns of the end with its next answer, up to 12 seconds later. A shorter limit
        // would leave too little of the notice before it.
        let idle =
            validation.Check(fun () -> numberFrom 2 normal WebSetting.SessionIdle 30 30)

        let signIn = int SignInLifetime.maximum.TotalMinutes

        let absolute =
            validation.Check(fun () -> number normal WebSetting.SessionAbsolute signIn signIn)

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

        auditorConnection
        |> Option.iter (checkPool WebSetting.AuditorConnectionFile (Some 1))

        let metrics = metricsHost validation read

        let smtpRoot =
            read WebSetting.DigestSmtpCaCertFile
            |> Option.bind (fun path ->
                validation.Check(fun () ->
                    if not (Path.IsPathFullyQualified path) then
                        invalid WebSetting.DigestSmtpCaCertFile

                    path))

        let cleanPrivateInputs () =
            dataKey |> Option.iter (fun key -> (key :> IDisposable).Dispose())
            ledgerKey |> Option.iter (fun key -> (key :> IDisposable).Dispose())

        match validation.Problems with
        | problems when not (List.isEmpty problems) ->
            cleanPrivateInputs ()
            raise (WebConfigurationException problems)
        | _ ->
            let origin = Option.get origin
            let oidc = Option.get configuredOidc

            try
                let root =
                    oidcRoot
                    |> Option.map (
                        PrivateTrustRoot.load (
                            WebStartupProblem.InvalidSetting WebSetting.OidcCaCertFile
                        )
                    )

                try
                    let digest = digest |> Option.map (DigestConfiguration.loadTrustRoot smtpRoot)

                    {
                        KeyRingDirectory = Option.get keyRingDirectory
                        // The front admits network peers; any address it forwards was admitted there.
                        Binding =
                            {
                                Origin = origin
                                ListenAddress = IPAddress.IPv6Any
                                ListenPort = origin.Port
                            }
                        ConnectionString = Option.get configuredConnection
                        WitnessConnectionString = Option.get witnessConnection
                        AuditorConnectionString = Option.get auditorConnection
                        AuditAuthorityInterval =
                            TimeSpan.FromSeconds(float (Option.get authorityInterval))
                        AuditFullInterval = TimeSpan.FromHours(float (Option.get fullInterval))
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
                        Socket = Option.get socket
                        HealthSocket = Option.get healthSocket
                        Peer =
                            {
                                User = Option.get peerUser
                                Group = Option.get peerGroup
                            }
                    },
                    Option.get dataKey,
                    Option.get ledgerKey
                with _ ->
                    root |> Option.iter _.Dispose()
                    reraise ()
            with _ ->
                cleanPrivateInputs ()
                reraise ()
