namespace ClaimGrind.Server

open System.Text.Json
open ClaimGrind.CommandLine
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain

[<RequireQualifiedAccess>]
type WebSetting =
    | WitnessConnectionFile
    | ConnectionFile
    | AuditorConnectionFile
    | AuditAuthorityInterval
    | AuditFullInterval
    | DataKeyFile
    | LedgerKeyFile
    | CertificatePath
    | KeyRingDirectory
    | Origin
    | ListenAddress
    | ListenPort
    | ProbeCaCertFile
    | OidcIssuer
    | OidcClientId
    | OidcClientSecretFile
    | OidcApiAudience
    | OidcCliClientId
    | OidcCliApprovalClientId
    | OidcWebApprovalClientId
    | OidcWebApprovalClientSecretFile
    | OidcServiceClientIds
    | OidcAcceptedAmr
    | CorePermits
    | CoreQueue
    | LoginPermits
    | SessionIdle
    | SessionAbsolute
    | OidcCaCertFile
    | MetricsStatsdHost
    | EdgeCorrelationFile
    | DigestSmtpHost
    | DigestSmtpPort
    | DigestSmtpTls
    | DigestSmtpCredentialsFile
    | DigestSmtpCaCertFile
    | DigestFrom
    | DigestTime
    | DigestLanguage
    | WriterSocket
    | WriterHealthSocket
    | WriterPeerUser
    | WriterPeerGroup

module WebSettings =
    let private digestEntries =
        [
            WebSetting.DigestSmtpHost, "CLAIMGRIND_DIGEST_SMTP_HOST"
            WebSetting.DigestSmtpPort, "CLAIMGRIND_DIGEST_SMTP_PORT"
            WebSetting.DigestSmtpTls, "CLAIMGRIND_DIGEST_SMTP_TLS"
            WebSetting.DigestSmtpCredentialsFile, "CLAIMGRIND_DIGEST_SMTP_CREDENTIALS_FILE"
            WebSetting.DigestSmtpCaCertFile, "CLAIMGRIND_DIGEST_SMTP_CA_CERT_FILE"
            WebSetting.DigestFrom, "CLAIMGRIND_DIGEST_FROM"
            WebSetting.DigestTime, "CLAIMGRIND_DIGEST_TIME"
            WebSetting.DigestLanguage, "CLAIMGRIND_DIGEST_LANGUAGE"
        ]

    let private entries =
        [
            WebSetting.WitnessConnectionFile, "CLAIMGRIND_WITNESS_CONNECTION_FILE"
            WebSetting.ConnectionFile, "CLAIMGRIND_CONNECTION_FILE"
            WebSetting.AuditorConnectionFile, "CLAIMGRIND_AUDITOR_CONNECTION_FILE"
            WebSetting.AuditAuthorityInterval, "CLAIMGRIND_AUDIT_AUTHORITY_SECONDS"
            WebSetting.AuditFullInterval, "CLAIMGRIND_AUDIT_FULL_HOURS"
            WebSetting.DataKeyFile, "CLAIMGRIND_DATA_KEY_FILE"
            WebSetting.LedgerKeyFile, "CLAIMGRIND_LEDGER_KEY_FILE"
            WebSetting.KeyRingDirectory, "CLAIMGRIND_WEB_KEY_RING_DIRECTORY"
            WebSetting.CertificatePath, "CLAIMGRIND_WEB_CERTIFICATE_PATH"
            WebSetting.Origin, "CLAIMGRIND_WEB_ORIGIN"
            WebSetting.ListenAddress, "CLAIMGRIND_WEB_LISTEN_ADDRESS"
            WebSetting.ListenPort, "CLAIMGRIND_WEB_LISTEN_PORT"
            WebSetting.ProbeCaCertFile, "CLAIMGRIND_WEB_PROBE_CA_CERT_FILE"
            WebSetting.OidcIssuer, "CLAIMGRIND_OIDC_ISSUER"
            WebSetting.OidcClientId, "CLAIMGRIND_OIDC_CLIENT_ID"
            WebSetting.OidcClientSecretFile, "CLAIMGRIND_OIDC_CLIENT_SECRET_FILE"
            WebSetting.OidcApiAudience, "CLAIMGRIND_OIDC_API_AUDIENCE"
            WebSetting.OidcServiceClientIds, "CLAIMGRIND_OIDC_SERVICE_CLIENT_IDS"
            WebSetting.OidcCliClientId, "CLAIMGRIND_OIDC_CLI_CLIENT_ID"
            WebSetting.OidcCliApprovalClientId, "CLAIMGRIND_OIDC_CLI_APPROVAL_CLIENT_ID"
            WebSetting.OidcWebApprovalClientId, "CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_ID"
            WebSetting.OidcWebApprovalClientSecretFile,
            "CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_SECRET_FILE"
            WebSetting.OidcAcceptedAmr, "CLAIMGRIND_OIDC_ACCEPTED_AMR"
            WebSetting.CorePermits, "CLAIMGRIND_WEB_CORE_PERMITS"
            WebSetting.CoreQueue, "CLAIMGRIND_WEB_CORE_QUEUE"
            WebSetting.LoginPermits, "CLAIMGRIND_WEB_LOGIN_PERMITS"
            WebSetting.SessionIdle, "CLAIMGRIND_WEB_SESSION_IDLE_MINUTES"
            WebSetting.SessionAbsolute, "CLAIMGRIND_WEB_SESSION_ABSOLUTE_MINUTES"
            WebSetting.OidcCaCertFile, "CLAIMGRIND_OIDC_CA_CERT_FILE"
            WebSetting.MetricsStatsdHost, "CLAIMGRIND_METRICS_STATSD_HOST"
            WebSetting.EdgeCorrelationFile, "CLAIMGRIND_EDGE_CORRELATION_FILE"
            WebSetting.WriterSocket, "CLAIMGRIND_WRITER_SOCKET"
            WebSetting.WriterHealthSocket, "CLAIMGRIND_WRITER_HEALTH_SOCKET"
            WebSetting.WriterPeerUser, "CLAIMGRIND_WRITER_PEER_UID"
            WebSetting.WriterPeerGroup, "CLAIMGRIND_WRITER_PEER_GID"
        ]
        @ digestEntries

    let all = entries |> List.map fst

    let internal digest = digestEntries |> List.map fst

    /// `serve`: the internet-facing front holds no database login, data key, ledger key,
    /// session key ring or identity client secret.
    let frontRequired = [ WebSetting.CertificatePath; WebSetting.WriterSocket ]

    let frontOptional =
        [
            WebSetting.Origin
            WebSetting.ListenAddress
            WebSetting.ListenPort
            WebSetting.ProbeCaCertFile
            WebSetting.EdgeCorrelationFile
        ]

    /// `serve-writer`: the only process with storage, keys and credentials.
    let writerRequired =
        [
            WebSetting.ConnectionFile
            WebSetting.WitnessConnectionFile
            WebSetting.AuditorConnectionFile
            WebSetting.DataKeyFile
            WebSetting.LedgerKeyFile
            WebSetting.KeyRingDirectory
            WebSetting.OidcIssuer
            WebSetting.OidcClientId
            WebSetting.OidcClientSecretFile
            WebSetting.OidcApiAudience
            WebSetting.OidcCliClientId
            WebSetting.OidcCliApprovalClientId
            WebSetting.OidcWebApprovalClientId
            WebSetting.OidcWebApprovalClientSecretFile
            WebSetting.OidcServiceClientIds
            WebSetting.OidcAcceptedAmr
            WebSetting.WriterSocket
            WebSetting.WriterHealthSocket
            WebSetting.WriterPeerUser
            WebSetting.WriterPeerGroup
        ]

    let writerOptional =
        [
            WebSetting.Origin
            WebSetting.CorePermits
            WebSetting.CoreQueue
            WebSetting.LoginPermits
            WebSetting.SessionIdle
            WebSetting.SessionAbsolute
            WebSetting.OidcCaCertFile
            WebSetting.MetricsStatsdHost
            WebSetting.AuditAuthorityInterval
            WebSetting.AuditFullInterval
        ]
        @ digest

    let token setting =
        entries |> List.find (fst >> (=) setting) |> snd

    let guidance =
        function
        | WebSetting.ConnectionFile
        | WebSetting.WitnessConnectionFile
        | WebSetting.AuditorConnectionFile ->
            "Supply an absolute private file containing the database connection string."
        | WebSetting.AuditAuthorityInterval ->
            "Supply the seconds between authority checks, from 1 to 3600."
        | WebSetting.AuditFullInterval ->
            "Supply the hours between full verifications, from 1 to 168."
        | WebSetting.DataKeyFile ->
            "Supply an absolute private file containing the installation data key."
        | WebSetting.LedgerKeyFile ->
            "Supply an absolute private file containing the installation's ECDSA P-256 ledger signing key in PKCS#8 PEM."
        | WebSetting.CertificatePath ->
            "Supply an absolute private file containing the host certificate and private key."
        | WebSetting.KeyRingDirectory ->
            "Supply the absolute path to the host-owned private key-ring directory."
        | WebSetting.Origin ->
            "Supply an HTTPS origin without a path, query, fragment, or user information."
        | WebSetting.ListenAddress -> "Supply a numeric IPv4 or IPv6 listen address."
        | WebSetting.ListenPort -> "Supply a listen port between 1 and 65535."
        | WebSetting.ProbeCaCertFile
        | WebSetting.OidcCaCertFile ->
            "Supply an absolute path to a PEM certificate authority for the local HTTPS endpoint, in a file that only its owner can change."
        | WebSetting.OidcIssuer ->
            "Supply the exact HTTPS issuer identifier published by the identity provider."
        | WebSetting.OidcClientId ->
            "Supply the identity provider's registered client ID for browser login."
        | WebSetting.OidcClientSecretFile ->
            "Supply an absolute private file containing the browser client's secret."
        | WebSetting.OidcApiAudience -> "Supply the registered API audience."
        | WebSetting.OidcCliClientId ->
            "Supply the identity provider's registered client ID for interactive CLI login."
        | WebSetting.OidcCliApprovalClientId ->
            "Supply the ID of the identity provider's client that the CLI uses only to approve a change."
        | WebSetting.OidcWebApprovalClientId ->
            "Supply the ID of the identity provider's client that the Web app uses only to approve a change."
        | WebSetting.OidcWebApprovalClientSecretFile ->
            "Supply an absolute private file containing the secret of the Web app's approvals client."
        | WebSetting.OidcServiceClientIds ->
            "Supply a comma-separated list of distinct registered service client IDs."
        | WebSetting.OidcAcceptedAmr ->
            "Supply a comma-separated list of distinct values of the claim amr that prove a second factor, such as passkey,otp."
        | WebSetting.CorePermits
        | WebSetting.CoreQueue
        | WebSetting.LoginPermits ->
            "Supply a positive integer within the limit described in the operating guide."
        | WebSetting.SessionIdle
        | WebSetting.SessionAbsolute ->
            "Supply a session lifetime in whole minutes within the limits in the operating guide."
        | WebSetting.MetricsStatsdHost ->
            "Supply the hostname or IP address of the private StatsD collector."
        | WebSetting.EdgeCorrelationFile ->
            "Supply an absolute private file containing the 64 lowercase hexadecimal digits of the edge credential."
        | WebSetting.DigestSmtpHost -> "Supply the hostname or IP address of the SMTP service."
        | WebSetting.DigestSmtpPort -> "Supply an SMTP port between 1 and 65535."
        | WebSetting.DigestSmtpTls ->
            "Select implicit TLS or STARTTLS using the value shown in the operating guide."
        | WebSetting.DigestSmtpCredentialsFile ->
            "Supply an absolute private file with the SMTP username and password on separate lines."
        | WebSetting.DigestSmtpCaCertFile ->
            "Supply an absolute path to the SMTP service's PEM certificate authority."
        | WebSetting.DigestFrom -> "Supply a bare email address for the digest sender."
        | WebSetting.DigestTime -> "Supply the scheduled time in 24-hour HH:mm format."
        | WebSetting.DigestLanguage -> "Supply a supported ClaimGrind language tag."
        | WebSetting.WriterSocket ->
            "Supply the absolute path of the writer's Unix socket, shared only by the front and the writer."
        | WebSetting.WriterHealthSocket ->
            "Supply the absolute path of the writer's private health socket, in a directory only the writer's user can enter."
        | WebSetting.WriterPeerUser ->
            "Supply the numeric user ID of the front process, the only peer the writer admits; not 0."
        | WebSetting.WriterPeerGroup ->
            "Supply the numeric group ID of the front process, which the writer requires with its user; not 0."

    let read setting =
        System.Environment.GetEnvironmentVariable(token setting) |> Option.ofObj

    let defaultOrigin = "https://localhost:5443"
    let defaultListenAddress = "127.0.0.1"

[<RequireQualifiedAccess; NoComparison; NoEquality>]
type WebStartupProblem =
    | MissingSetting of WebSetting
    | InvalidSetting of WebSetting
    | OriginInvalid
    | ConnectionFileRefused of WebSetting
    | ConnectionFileInvalid of WebSetting
    | DataKeyFileInvalid
    | LedgerKeyFileInvalid
    | PoolCapacityInsufficient of WebSetting
    | SessionLifetimeInvalid
    | OidcPrivateInputRefused of WebSetting
    | OidcIdentifiersOverlap of WebSetting
    | OidcMethodInsufficient of value: string * MethodShortcoming
    | LocalEndpointRequired of WebSetting
    | CertificateAccessRefused
    | CertificateInvalid
    | CertificateKeyMissing
    | KeyRingUnprotected
    | SocketDirectoryUnsafe
    | HealthDirectoryUnsafe
    | AssetsMissing
    | PrivilegedProcess
    | UnexpectedFailure
    | RuntimeOpen of RuntimeOpenFault
    | RuntimeDrainBoundExpired
    | RuntimeTeardownFailed
    | OutputDeliveryFailed

[<NoEquality; NoComparison>]
exception WebStartupException of WebStartupProblem

[<NoEquality; NoComparison>]
exception WebConfigurationException of WebStartupProblem list

/// Evaluate independent settings before admitting their combined value.
type internal StartupValidation() =
    let problems = ResizeArray<WebStartupProblem>()
    member _.Add problem = problems.Add problem
    member _.Problems = List.ofSeq problems

    member _.Check(read: unit -> 'value) =
        try
            Some(read ())
        with WebStartupException problem ->
            problems.Add problem
            None

module WebStartupDiagnostics =
    let refuse reason = raise (WebStartupException reason)

    let exitCode =
        function
        | WebStartupProblem.UnexpectedFailure -> ExitCode.InternalError
        | WebStartupProblem.RuntimeOpen _
        | WebStartupProblem.RuntimeDrainBoundExpired
        | WebStartupProblem.RuntimeTeardownFailed
        | WebStartupProblem.OutputDeliveryFailed -> ExitCode.Failed
        | WebStartupProblem.MissingSetting _
        | WebStartupProblem.InvalidSetting _
        | WebStartupProblem.OriginInvalid
        | WebStartupProblem.ConnectionFileRefused _
        | WebStartupProblem.ConnectionFileInvalid _
        | WebStartupProblem.DataKeyFileInvalid
        | WebStartupProblem.LedgerKeyFileInvalid
        | WebStartupProblem.PoolCapacityInsufficient _
        | WebStartupProblem.SessionLifetimeInvalid
        | WebStartupProblem.OidcPrivateInputRefused _
        | WebStartupProblem.OidcIdentifiersOverlap _
        | WebStartupProblem.OidcMethodInsufficient _
        | WebStartupProblem.LocalEndpointRequired _
        | WebStartupProblem.CertificateAccessRefused
        | WebStartupProblem.CertificateInvalid
        | WebStartupProblem.CertificateKeyMissing
        | WebStartupProblem.KeyRingUnprotected
        | WebStartupProblem.SocketDirectoryUnsafe
        | WebStartupProblem.HealthDirectoryUnsafe
        | WebStartupProblem.AssetsMissing
        | WebStartupProblem.PrivilegedProcess -> ExitCode.Configuration

    let private declared =
        let setting code setting = code, Some(WebSettings.token setting)

        let operatorCode fault =
            Vocabulary.token OperatorFault.vocabulary fault

        function
        | WebStartupProblem.MissingSetting name -> setting "SETTING_REQUIRED" name
        | WebStartupProblem.InvalidSetting name -> setting "SETTING_INVALID" name
        | WebStartupProblem.OriginInvalid -> setting "ORIGIN_INVALID" WebSetting.Origin
        | WebStartupProblem.ConnectionFileRefused name ->
            setting (operatorCode OperatorFault.ConnectionFileRefused) name
        | WebStartupProblem.ConnectionFileInvalid name ->
            setting (operatorCode OperatorFault.ConnectionFileInvalid) name
        | WebStartupProblem.DataKeyFileInvalid ->
            setting (operatorCode OperatorFault.DataKeyFileInvalid) WebSetting.DataKeyFile
        | WebStartupProblem.LedgerKeyFileInvalid ->
            setting (operatorCode OperatorFault.LedgerKeyFileInvalid) WebSetting.LedgerKeyFile
        | WebStartupProblem.PoolCapacityInsufficient name ->
            setting "POOL_CAPACITY_INSUFFICIENT" name
        | WebStartupProblem.SessionLifetimeInvalid ->
            setting "SESSION_LIFETIME_INVALID" WebSetting.SessionAbsolute
        | WebStartupProblem.OidcPrivateInputRefused name -> setting "PRIVATE_INPUT_REFUSED" name
        | WebStartupProblem.OidcIdentifiersOverlap name -> setting "OIDC_IDENTIFIERS_OVERLAP" name
        | WebStartupProblem.OidcMethodInsufficient _ ->
            setting "OIDC_METHOD_INSUFFICIENT" WebSetting.OidcAcceptedAmr
        | WebStartupProblem.LocalEndpointRequired name -> setting "LOCAL_ENDPOINT_REQUIRED" name
        | WebStartupProblem.CertificateAccessRefused ->
            setting "CERTIFICATE_ACCESS_REFUSED" WebSetting.CertificatePath
        | WebStartupProblem.CertificateInvalid ->
            setting "CERTIFICATE_INVALID" WebSetting.CertificatePath
        | WebStartupProblem.CertificateKeyMissing ->
            setting "CERTIFICATE_KEY_MISSING" WebSetting.CertificatePath
        | WebStartupProblem.KeyRingUnprotected ->
            setting "KEY_RING_UNPROTECTED" WebSetting.KeyRingDirectory
        | WebStartupProblem.SocketDirectoryUnsafe ->
            setting "SOCKET_DIRECTORY_UNSAFE" WebSetting.WriterSocket
        | WebStartupProblem.HealthDirectoryUnsafe ->
            setting "HEALTH_DIRECTORY_UNSAFE" WebSetting.WriterHealthSocket
        | WebStartupProblem.AssetsMissing -> "ASSETS_MISSING", None
        | WebStartupProblem.PrivilegedProcess -> "PRIVILEGED_PROCESS", None
        | WebStartupProblem.UnexpectedFailure -> "UNEXPECTED_FAILURE", None
        | WebStartupProblem.RuntimeOpen fault ->
            (match fault with
             | RuntimeOpenFault.InvalidTransport -> "RUNTIME_INVALID_TRANSPORT"
             | RuntimeOpenFault.UnsupportedServer -> "RUNTIME_UNSUPPORTED_SERVER"
             | RuntimeOpenFault.UnsupportedDatabase -> "RUNTIME_UNSUPPORTED_DATABASE"
             | RuntimeOpenFault.UnsafeRole -> "RUNTIME_UNSAFE_ROLE"
             | RuntimeOpenFault.SchemaMismatch -> "RUNTIME_SCHEMA_MISMATCH"
             | RuntimeOpenFault.WitnessMismatch -> "RUNTIME_WITNESS_MISMATCH"
             | RuntimeOpenFault.InstallationInvalid -> "RUNTIME_INSTALLATION_INVALID"
             | RuntimeOpenFault.DataKeyInvalid -> "RUNTIME_DATA_KEY_INVALID"
             | RuntimeOpenFault.LedgerKeyMismatch -> "RUNTIME_LEDGER_KEY_MISMATCH"
             | RuntimeOpenFault.HeadMismatch -> "RUNTIME_HEAD_MISMATCH"
             | RuntimeOpenFault.Unavailable -> "RUNTIME_UNAVAILABLE"
             | RuntimeOpenFault.Cancelled -> "RUNTIME_CANCELLED"),
            None
        | WebStartupProblem.RuntimeDrainBoundExpired -> "RUNTIME_DRAIN_BOUND_EXPIRED", None
        | WebStartupProblem.RuntimeTeardownFailed -> "RUNTIME_TEARDOWN_FAILED", None
        | WebStartupProblem.OutputDeliveryFailed -> "OUTPUT_DELIVERY_FAILED", None

    let encode problems =
        JsonSerializer.SerializeToUtf8Bytes
            {|
                kind = "STARTUP_FAILURE"
                problems =
                    problems
                    |> List.map (fun reason ->
                        let code, setting = declared reason

                        match reason with
                        // The value is one of a closed list of ours, never other submitted input.
                        | WebStartupProblem.OidcMethodInsufficient(value, shows) ->
                            box
                                {|
                                    code = code
                                    setting = setting
                                    value = value
                                    reason = MethodShortcoming.token shows
                                |}
                        | _ -> box {| code = code; setting = setting |})
                    |> List.toArray
            |}

    let text reason =
        let _, setting = declared reason
        let name = setting |> Option.defaultValue "the host"

        match reason with
        | WebStartupProblem.MissingSetting setting ->
            $"Set {name} before starting ClaimGrind. {WebSettings.guidance setting}"
        | WebStartupProblem.InvalidSetting setting ->
            $"Correct {name}. {WebSettings.guidance setting}"
        | WebStartupProblem.OriginInvalid ->
            $"Correct {name}. {WebSettings.guidance WebSetting.Origin}"
        | WebStartupProblem.ConnectionFileRefused _
        | WebStartupProblem.ConnectionFileInvalid _
        | WebStartupProblem.DataKeyFileInvalid
        | WebStartupProblem.LedgerKeyFileInvalid
        | WebStartupProblem.OidcPrivateInputRefused _ ->
            $"Point {name} to a readable private file containing the required value."
        | WebStartupProblem.PoolCapacityInsufficient _ ->
            $"Increase the connection pool capacity in the file named by {name}."
        | WebStartupProblem.SessionLifetimeInvalid ->
            $"Set {name} at or above the idle session lifetime."
        | WebStartupProblem.OidcIdentifiersOverlap _ ->
            $"Set {name} to an identifier that is distinct from the other OIDC client identifiers and audience."
        | WebStartupProblem.OidcMethodInsufficient(value, shows) ->
            let shows =
                match shows with
                | MethodShortcoming.KnowledgeOnly -> "something the person knows"
                | MethodShortcoming.PresenceOnly -> "that someone is there"
                | MethodShortcoming.CircumstanceOnly -> "the circumstances of the sign-in"
                | MethodShortcoming.BodyFeatureOnly ->
                    "a body feature, not the device or key it unlocked"

            $"Remove {value} from {name}: it shows only {shows}. A provider can state hwk, swk, sc or otp for a second factor."
        | WebStartupProblem.LocalEndpointRequired _ ->
            $"Remove {name} or configure a local HTTPS endpoint."
        | WebStartupProblem.CertificateAccessRefused
        | WebStartupProblem.CertificateInvalid
        | WebStartupProblem.CertificateKeyMissing ->
            $"Set {name} to a readable private file with a valid server certificate and private key."
        | WebStartupProblem.KeyRingUnprotected ->
            $"Empty the directory named by {name}; it holds a key not encrypted by this installation, and browsers sign in again."
        | WebStartupProblem.SocketDirectoryUnsafe ->
            $"Give the directory holding {name} to the writer's user alone, with mode 0711, and remove any directory at the socket path."
        | WebStartupProblem.HealthDirectoryUnsafe ->
            $"Give the directory holding {name} to the writer's user alone, with mode 0700, and remove any directory at the socket path."
        | WebStartupProblem.AssetsMissing ->
            "Install the complete published server distribution, including browser assets."
        | WebStartupProblem.PrivilegedProcess ->
            "Run the server as an unprivileged user, not as root or with administrator rights."
        | WebStartupProblem.RuntimeOpen _ ->
            "Check the database, connection files, and installation status before retrying."
        | WebStartupProblem.RuntimeDrainBoundExpired ->
            "The host did not finish draining within the shutdown deadline."
        | WebStartupProblem.RuntimeTeardownFailed ->
            "The host could not release all runtime resources."
        | WebStartupProblem.OutputDeliveryFailed -> "The host could not write its output."
        | WebStartupProblem.UnexpectedFailure ->
            "An unexpected host error occurred. Inspect the server log."
