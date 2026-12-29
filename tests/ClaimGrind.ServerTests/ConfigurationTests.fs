module ClaimGrind.ServerTests.ConfigurationTests

open System
open System.IO
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Text.Json
open Expecto
open ClaimGrind.Server
open ClaimGrind.TestSupport.PrivateTestPaths

let private load () =
    let configuration, key, ledgerKey = Configuration.loadWriter ()
    use key = key
    use ledgerKey = ledgerKey
    configuration

let private configured action =
    let names = WebSettings.all |> List.map WebSettings.token

    let previous =
        names |> List.map (fun name -> name, Environment.GetEnvironmentVariable name)

    let directory = newPrivateDirectory "claimgrind-web-config-"

    try
        for name in names do
            Environment.SetEnvironmentVariable(name, null)

        let connection = Path.Combine(directory, "connection")
        File.WriteAllText(connection, "Host=localhost;Maximum Pool Size=16")
        let certificate = Path.Combine(directory, "server.pfx")
        use key = RSA.Create 2048

        let request =
            CertificateRequest(
                "CN=probe.localhost",
                key,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1
            )

        let names = SubjectAlternativeNameBuilder()
        names.AddDnsName "probe.localhost"
        request.CertificateExtensions.Add(names.Build())
        let usages = OidCollection()
        usages.Add(Oid "1.3.6.1.5.5.7.3.1") |> ignore
        request.CertificateExtensions.Add(X509EnhancedKeyUsageExtension(usages, false))

        use issued =
            request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddHours(-1.),
                DateTimeOffset.UtcNow.AddHours 1.
            )

        File.WriteAllBytes(certificate, issued.Export X509ContentType.Pfx)

        for path in [ connection; certificate ] do
            File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

        let keyFile = Path.Combine(directory, "data.key")
        File.WriteAllBytes(keyFile, RandomNumberGenerator.GetBytes 32)
        File.SetUnixFileMode(keyFile, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        Environment.SetEnvironmentVariable("CLAIMGRIND_DATA_KEY_FILE", keyFile)
        let ledgerKeyFile = Path.Combine(directory, "ledger.key")

        do
            use ledger = ECDsa.Create ECCurve.NamedCurves.nistP256
            File.WriteAllText(ledgerKeyFile, ledger.ExportPkcs8PrivateKeyPem())

        File.SetUnixFileMode(ledgerKeyFile, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        Environment.SetEnvironmentVariable("CLAIMGRIND_LEDGER_KEY_FILE", ledgerKeyFile)
        Environment.SetEnvironmentVariable("CLAIMGRIND_CONNECTION_FILE", connection)
        Environment.SetEnvironmentVariable("CLAIMGRIND_WITNESS_CONNECTION_FILE", connection)
        Environment.SetEnvironmentVariable("CLAIMGRIND_AUDITOR_CONNECTION_FILE", connection)
        Environment.SetEnvironmentVariable("CLAIMGRIND_WEB_CERTIFICATE_PATH", certificate)
        Environment.SetEnvironmentVariable("CLAIMGRIND_WEB_ORIGIN", "https://probe.localhost:5443")
        Environment.SetEnvironmentVariable("CLAIMGRIND_WEB_KEY_RING_DIRECTORY", directory)
        let secret = Path.Combine(directory, "oidc.secret")
        File.WriteAllText(secret, "synthetic-oidc-secret")
        File.SetUnixFileMode(secret, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

        Environment.SetEnvironmentVariable(
            "CLAIMGRIND_OIDC_ISSUER",
            "https://oidc.example.test/realm"
        )

        Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_CLIENT_ID", "web")
        Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_CLIENT_SECRET_FILE", secret)
        Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_API_AUDIENCE", "api")
        Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_CLI_CLIENT_ID", "cli")
        Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_CLI_APPROVAL_CLIENT_ID", "cli-approval")
        Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_ID", "web-approval")

        Environment.SetEnvironmentVariable(
            "CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_SECRET_FILE",
            secret
        )

        Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_SERVICE_CLIENT_IDS", "automation")
        Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_ACCEPTED_AMR", "passkey,otp")

        Environment.SetEnvironmentVariable(
            "CLAIMGRIND_WRITER_SOCKET",
            Path.Combine(directory, "writer.sock")
        )

        Environment.SetEnvironmentVariable(
            "CLAIMGRIND_WRITER_HEALTH_SOCKET",
            Path.Combine(directory, "health.sock")
        )

        Environment.SetEnvironmentVariable("CLAIMGRIND_WRITER_PEER_UID", "10001")
        Environment.SetEnvironmentVariable("CLAIMGRIND_WRITER_PEER_GID", "10001")
        action directory connection
    finally
        for name, value in previous do
            Environment.SetEnvironmentVariable(name, value)

        Directory.Delete(directory, true)

let private catalogue () =
    let expected =
        set
            [
                "CLAIMGRIND_CONNECTION_FILE"
                "CLAIMGRIND_WITNESS_CONNECTION_FILE"
                "CLAIMGRIND_AUDITOR_CONNECTION_FILE"
                "CLAIMGRIND_AUDIT_AUTHORITY_SECONDS"
                "CLAIMGRIND_AUDIT_FULL_HOURS"
                "CLAIMGRIND_DATA_KEY_FILE"
                "CLAIMGRIND_LEDGER_KEY_FILE"
                "CLAIMGRIND_WEB_ORIGIN"
                "CLAIMGRIND_WEB_LISTEN_ADDRESS"
                "CLAIMGRIND_WEB_LISTEN_PORT"
                "CLAIMGRIND_WEB_KEY_RING_DIRECTORY"
                "CLAIMGRIND_WEB_CERTIFICATE_PATH"
                "CLAIMGRIND_WEB_SESSION_IDLE_MINUTES"
                "CLAIMGRIND_WEB_SESSION_ABSOLUTE_MINUTES"
                "CLAIMGRIND_WEB_CORE_PERMITS"
                "CLAIMGRIND_WEB_CORE_QUEUE"
                "CLAIMGRIND_WEB_LOGIN_PERMITS"
                "CLAIMGRIND_OIDC_ISSUER"
                "CLAIMGRIND_OIDC_CLIENT_ID"
                "CLAIMGRIND_OIDC_CLIENT_SECRET_FILE"
                "CLAIMGRIND_OIDC_API_AUDIENCE"
                "CLAIMGRIND_OIDC_CLI_CLIENT_ID"
                "CLAIMGRIND_OIDC_CLI_APPROVAL_CLIENT_ID"
                "CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_ID"
                "CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_SECRET_FILE"
                "CLAIMGRIND_OIDC_SERVICE_CLIENT_IDS"
                "CLAIMGRIND_OIDC_ACCEPTED_AMR"
                "CLAIMGRIND_OIDC_CA_CERT_FILE"
                "CLAIMGRIND_WEB_PROBE_CA_CERT_FILE"
                "CLAIMGRIND_METRICS_STATSD_HOST"
                "CLAIMGRIND_EDGE_CORRELATION_FILE"
                "CLAIMGRIND_DIGEST_SMTP_HOST"
                "CLAIMGRIND_DIGEST_SMTP_PORT"
                "CLAIMGRIND_DIGEST_SMTP_TLS"
                "CLAIMGRIND_DIGEST_SMTP_CREDENTIALS_FILE"
                "CLAIMGRIND_DIGEST_SMTP_CA_CERT_FILE"
                "CLAIMGRIND_DIGEST_FROM"
                "CLAIMGRIND_DIGEST_TIME"
                "CLAIMGRIND_DIGEST_LANGUAGE"
                "CLAIMGRIND_WRITER_SOCKET"
                "CLAIMGRIND_WRITER_HEALTH_SOCKET"
                "CLAIMGRIND_WRITER_PEER_UID"
                "CLAIMGRIND_WRITER_PEER_GID"
            ]

    Expect.equal
        (WebSettings.all |> List.map WebSettings.token |> Set.ofList)
        expected
        "Exactly the documented setting names"

    Expect.equal WebSettings.all.Length expected.Count "No duplicate registry entries"

let private limits () =
    configured (fun _ _ ->
        let value = load ()
        use _certificates = Configuration.ownResources value
        Expect.equal value.RequestGate.CorePermitLimit 4 "Default permits"

        Expect.equal
            value.AuditAuthorityInterval
            (TimeSpan.FromMinutes 5.)
            "Default authority interval"

        Expect.equal
            value.AuditFullInterval
            (TimeSpan.FromHours 24.)
            "Default full verification interval"

        Expect.equal
            value.RequestGate.CoreQueueLimit
            8
            "Queued writers leave ingress capacity for other work"

        for name, value in
            [
                "CLAIMGRIND_WEB_CORE_PERMITS", "5"
                "CLAIMGRIND_WEB_CORE_QUEUE", "-1"
                "CLAIMGRIND_WEB_CORE_QUEUE", "9"
                "CLAIMGRIND_WEB_LOGIN_PERMITS", "nonnumeric"
                "CLAIMGRIND_AUDIT_AUTHORITY_SECONDS", "0"
                "CLAIMGRIND_AUDIT_AUTHORITY_SECONDS", "3601"
                "CLAIMGRIND_AUDIT_FULL_HOURS", "0"
                "CLAIMGRIND_AUDIT_FULL_HOURS", "169"
            ] do
            Environment.SetEnvironmentVariable(name, value)
            Expect.throws (fun () -> load () |> ignore) "Invalid bounds fail closed"
            Environment.SetEnvironmentVariable(name, null))

let private poolCapacity () =
    configured (fun directory connection ->
        let witness = Path.Combine(directory, "witness.connection")
        File.WriteAllText(witness, "Host=localhost;Maximum Pool Size=6")
        File.SetUnixFileMode(witness, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

        Environment.SetEnvironmentVariable(
            WebSettings.token WebSetting.WitnessConnectionFile,
            witness
        )

        let auditor = Path.Combine(directory, "auditor.connection")
        File.WriteAllText(auditor, "Host=localhost;Maximum Pool Size=1")
        File.SetUnixFileMode(auditor, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

        Environment.SetEnvironmentVariable(
            WebSettings.token WebSetting.AuditorConnectionFile,
            auditor
        )

        let rejects path (settings: string) description =
            File.WriteAllText(path, settings)
            let mutable refused = false

            try
                let configured = load ()
                use _certificates = Configuration.ownResources configured
                ()
            with WebConfigurationException [ WebStartupProblem.PoolCapacityInsufficient _ ] ->
                refused <- true

            Expect.isTrue refused description

        rejects
            connection
            "Host=localhost;Maximum Pool Size=15"
            "Fifteen primary slots are required"

        rejects connection "Host=localhost;Pooling=false" "The primary must pool"
        File.WriteAllText(connection, "Host=localhost;Maximum Pool Size=16")

        rejects
            witness
            "Host=localhost;Maximum Pool Size=5"
            "The witness needs a sixth slot for the ledger anchor"

        File.WriteAllText(witness, "Host=localhost;Maximum Pool Size=6")
        rejects auditor "Host=localhost;Pooling=false" "The auditor must pool"
        File.WriteAllText(auditor, "Host=localhost;Maximum Pool Size=1")

        let configured = load ()
        use _certificates = Configuration.ownResources configured
        ())

let private privateConnection () =
    configured (fun _ connection ->
        File.SetUnixFileMode(connection, UnixFileMode.UserRead ||| UnixFileMode.GroupWrite)
        Expect.throws (fun () -> load () |> ignore) "Group write refused"
        File.SetUnixFileMode(connection, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        File.WriteAllBytes(connection, [| 0xffuy |])
        Expect.throws (fun () -> load () |> ignore) "Malformed UTF-8 refused")

let private keyRing () =
    configured (fun directory _ ->
        for value in [ "relative"; Path.Combine(directory, "missing") ] do
            Environment.SetEnvironmentVariable("CLAIMGRIND_WEB_KEY_RING_DIRECTORY", value)

            Expect.throws (fun () -> load () |> ignore) "Existing absolute directory required"

        Environment.SetEnvironmentVariable("CLAIMGRIND_WEB_KEY_RING_DIRECTORY", directory)

        for bit in [ UnixFileMode.GroupWrite; UnixFileMode.OtherWrite ] do
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead
                ||| UnixFileMode.UserWrite
                ||| UnixFileMode.UserExecute
                ||| bit
            )

            Expect.throws (fun () -> load () |> ignore) "Shared write refuses"

        File.SetUnixFileMode(
            directory,
            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
        )

        Environment.SetEnvironmentVariable("CLAIMGRIND_WEB_KEY_RING_DIRECTORY", null)
        Expect.throws (fun () -> load () |> ignore) "Required setting")

let private idleLimit () =
    configured (fun _ _ ->
        let limit (value: string | null) =
            Environment.SetEnvironmentVariable("CLAIMGRIND_WEB_SESSION_IDLE_MINUTES", value)
            let configuration = load ()
            use _certificates = Configuration.ownResources configuration
            configuration.SessionIdle

        Expect.equal (limit null) (TimeSpan.FromMinutes 30.) "The default"

        Expect.equal
            (limit "2")
            (TimeSpan.FromMinutes 2.)
            "The smallest that leaves time to answer"

        for value in [ "0"; "1"; "31"; "2.5" ] do
            Expect.throws (fun () -> limit value |> ignore) $"{value} minutes refused")

let private digestSettings =
    [
        "CLAIMGRIND_DIGEST_SMTP_HOST", "mail.example.test"
        "CLAIMGRIND_DIGEST_SMTP_PORT", "587"
        "CLAIMGRIND_DIGEST_SMTP_TLS", "STARTTLS"
        "CLAIMGRIND_DIGEST_FROM", "sender@example.test"
        "CLAIMGRIND_DIGEST_TIME", "07:00"
    ]

let private expectDigestFault code setting =
    try
        let configuration = load ()
        use _certificates = Configuration.ownResources configuration
        failtestf "Expected startup to refuse %s." setting
    with error ->
        let problems =
            match error with
            | WebConfigurationException problems -> problems
            | WebStartupException problem -> [ problem ]
            | _ -> reraise ()

        use failure = JsonDocument.Parse((WebStartupDiagnostics.encode problems).AsMemory())
        let problem = failure.RootElement.GetProperty("problems")[0]

        Expect.equal (problem.GetProperty("code").GetString()) code "Closed fault code"

        Expect.equal (problem.GetProperty("setting").GetString()) setting "Reports the setting name"

        Expect.equal
            (failure.RootElement.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq)
            (set [ "kind"; "problems" ])
            "The fault contains no submitted inputs"

let private digestAvailability () =
    configured (fun _ connection ->
        File.WriteAllText(connection, "Host=localhost;Maximum Pool Size=17")
        let withoutSettings = load ()
        use _withoutCertificates = Configuration.ownResources withoutSettings
        Expect.isNone withoutSettings.Digest "Absent settings disable digest"

        for setting, value in digestSettings do
            Environment.SetEnvironmentVariable(setting, value)

        let configuredDigest = load ()
        use _configuredCertificates = Configuration.ownResources configuredDigest

        let digest =
            Expect.wantSome configuredDigest.Digest "Complete settings enable digest"

        Expect.equal digest.Language "en" "Default language"
        Expect.equal digest.Time (TimeOnly(7, 0)) "Business time of day"
        Expect.equal digest.Smtp.Tls DigestSmtpTls.StartTls "Mandatory STARTTLS"
        Expect.equal digest.Smtp.Port 587 "Configured SMTP port"
        Expect.isNone digest.Smtp.Credentials "Authentication is optional"
        Expect.isNone digest.Smtp.TrustRoot "Default platform trust"

        for setting, value in digestSettings do
            Environment.SetEnvironmentVariable(setting, null)
            expectDigestFault "SETTING_REQUIRED" setting
            Environment.SetEnvironmentVariable(setting, value)

        for setting, value in
            [
                "CLAIMGRIND_DIGEST_SMTP_HOST", "smtp://mail.example.test"
                "CLAIMGRIND_DIGEST_SMTP_PORT", "65536"
                "CLAIMGRIND_DIGEST_SMTP_TLS", "PLAINTEXT"
                "CLAIMGRIND_DIGEST_FROM", "Sender <sender@example.test>"
                "CLAIMGRIND_DIGEST_TIME", "24:00"
                "CLAIMGRIND_DIGEST_TIME", "7:00"
                "CLAIMGRIND_DIGEST_LANGUAGE", "en-XA"
            ] do
            let previous = Environment.GetEnvironmentVariable setting
            Environment.SetEnvironmentVariable(setting, value)
            expectDigestFault "SETTING_INVALID" setting
            Environment.SetEnvironmentVariable(setting, previous)

        Environment.SetEnvironmentVariable("CLAIMGRIND_DIGEST_LANGUAGE", "lv")
        Environment.SetEnvironmentVariable("CLAIMGRIND_DIGEST_SMTP_TLS", "IMPLICIT")
        let localized = load ()
        use _localizedCertificates = Configuration.ownResources localized
        let digest = Expect.wantSome localized.Digest "Offered language and implicit TLS"
        Expect.equal digest.Language "lv" "Configured language"
        Expect.equal digest.Smtp.Tls DigestSmtpTls.Implicit "Implicit TLS")

let private digestPrivateFiles () =
    configured (fun directory connection ->
        File.WriteAllText(connection, "Host=localhost;Maximum Pool Size=17")

        for setting, value in digestSettings do
            Environment.SetEnvironmentVariable(setting, value)

        let setting = "CLAIMGRIND_DIGEST_SMTP_CREDENTIALS_FILE"
        let credentials = Path.Combine(directory, "credentials")
        File.WriteAllText(credentials, "synthetic-user\r\n synthetic-password \r\n")
        Environment.SetEnvironmentVariable(setting, credentials)
        File.SetUnixFileMode(credentials, UnixFileMode.UserRead ||| UnixFileMode.GroupWrite)
        expectDigestFault "SETTING_INVALID" setting

        File.SetUnixFileMode(credentials, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        let configured = load ()
        use _certificates = Configuration.ownResources configured

        let digest = Expect.wantSome configured.Digest "Digest is enabled"

        Expect.equal
            digest.Smtp.Credentials
            (Some("synthetic-user", " synthetic-password "))
            "Reads the two private lines and preserves the password"

        File.AppendAllText(credentials, "unexpected third line")
        expectDigestFault "SETTING_INVALID" setting

        Environment.SetEnvironmentVariable(setting, null)
        let setting = "CLAIMGRIND_DIGEST_SMTP_CA_CERT_FILE"
        let ca = Path.Combine(directory, "ca.pem")
        File.WriteAllText(ca, "not a certificate")
        File.SetUnixFileMode(ca, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        Environment.SetEnvironmentVariable(setting, ca)
        expectDigestFault "SETTING_INVALID" setting)

/// Only a private P-256 private key is a ledger key; a public key or another curve is refused.
let private ledgerKeyFile () =
    configured (fun directory _ ->
        let path = Path.Combine(directory, "ledger.key")

        let refused (text: string) =
            File.WriteAllText(path, text)
            File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

            try
                let configuration = load ()
                use _resources = Configuration.ownResources configuration
                failtest "An invalid ledger key file must be refused"
            with WebConfigurationException [ WebStartupProblem.LedgerKeyFileInvalid ] ->
                ()

        use p384 = ECDsa.Create ECCurve.NamedCurves.nistP384
        refused (p384.ExportPkcs8PrivateKeyPem())
        use p256 = ECDsa.Create ECCurve.NamedCurves.nistP256
        refused (p256.ExportSubjectPublicKeyInfoPem())
        refused "not a key"

        File.WriteAllText(path, p256.ExportPkcs8PrivateKeyPem())
        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.OtherRead)

        try
            let configuration = load ()
            use _resources = Configuration.ownResources configuration
            failtest "A world-readable ledger key file must be refused"
        with WebConfigurationException [ WebStartupProblem.LedgerKeyFileInvalid ] ->
            ()

        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        let configuration = load ()
        use _resources = Configuration.ownResources configuration
        ())

let private individualOidcSetting () =
    configured (fun _ _ ->
        Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_API_AUDIENCE", null)

        try
            let configuration = load ()
            use _resources = Configuration.ownResources configuration
            failtest "An empty OIDC audience must be rejected"
        with WebConfigurationException [ WebStartupProblem.MissingSetting WebSetting.OidcApiAudience ] ->
            ())

let private acceptedMethodsSetting () =
    configured (fun _ _ ->
        let problems (value: string | null) =
            Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_ACCEPTED_AMR", value)

            try
                let configuration = load ()
                use _resources = Configuration.ownResources configuration
                []
            with WebConfigurationException problems ->
                problems

        Expect.isEmpty (problems "otp,passkey") "The control starts"

        match problems null with
        | [ WebStartupProblem.MissingSetting WebSetting.OidcAcceptedAmr ] -> ()
        | other -> failtestf "The writer does not start without the setting, got %A" other

        for value in [ " "; "passkey,"; "otp,otp" ] do
            Expect.isNonEmpty (problems value) $"The writer does not start with '{value}'"

        match problems "passkey,PWD" with
        | [ WebStartupProblem.OidcMethodInsufficient("pwd", MethodShortcoming.KnowledgeOnly) ] ->
            ()
        | other -> failtestf "The refused value and its reason are named, got %A" other)

/// The front's settings name no storage login, key, key ring or identity secret, so the
/// internet-facing process cannot be configured with one.
let private frontHoldsNoSecret () =
    let secrets =
        set
            [
                WebSetting.ConnectionFile
                WebSetting.WitnessConnectionFile
                WebSetting.AuditorConnectionFile
                WebSetting.DataKeyFile
                WebSetting.LedgerKeyFile
                WebSetting.KeyRingDirectory
                WebSetting.OidcClientSecretFile
                WebSetting.OidcWebApprovalClientSecretFile
                WebSetting.DigestSmtpCredentialsFile
            ]

    let front = Set.ofList (WebSettings.frontRequired @ WebSettings.frontOptional)
    Expect.isEmpty (Set.intersect front secrets) "The front reads no secret setting"

    Expect.isTrue
        (Set.isSubset secrets (Set.ofList (WebSettings.writerRequired @ WebSettings.writerOptional)))
        "The writer reads every secret setting"

    configured (fun directory _ ->
        for setting in secrets do
            Environment.SetEnvironmentVariable(WebSettings.token setting, null)

        let configuration = Configuration.loadFront ()
        use _resources = Configuration.ownFrontResources configuration

        Expect.equal
            configuration.Socket
            (Path.Combine(directory, "writer.sock"))
            "The front starts with only its certificate and the writer socket")

let private writerPeer () =
    configured (fun _ _ ->
        // Root is never the peer, as user or as group.
        for name, setting in
            [
                "CLAIMGRIND_WRITER_PEER_UID", WebSetting.WriterPeerUser
                "CLAIMGRIND_WRITER_PEER_GID", WebSetting.WriterPeerGroup
            ] do
            for value in [ "0"; "-1"; "abc"; "4294967296"; " 10001"; "+10001" ] do
                Environment.SetEnvironmentVariable(name, value)

                try
                    let configuration = load ()
                    use _resources = Configuration.ownResources configuration
                    failtestf "Peer %s %s must be refused" name value
                with WebConfigurationException [ WebStartupProblem.InvalidSetting refused ] when
                    refused = setting ->
                    ()

            Environment.SetEnvironmentVariable(name, "10001")

        let configuration = load ()
        use _resources = Configuration.ownResources configuration

        Expect.equal
            configuration.Peer
            { User = 10001u; Group = 10001u }
            "The admitted peer is exact"

        Environment.SetEnvironmentVariable("CLAIMGRIND_WRITER_SOCKET", "relative.sock")

        try
            let configuration = load ()
            use _resources = Configuration.ownResources configuration
            failtest "A relative writer socket must be refused"
        with WebConfigurationException [ WebStartupProblem.InvalidSetting WebSetting.WriterSocket ] ->
            ()

        Environment.SetEnvironmentVariable(
            "CLAIMGRIND_WRITER_SOCKET",
            "/run/claimgrind-writer/writer.sock"
        )

        Environment.SetEnvironmentVariable("CLAIMGRIND_WRITER_HEALTH_SOCKET", "relative.sock")

        try
            let configuration = load ()
            use _resources = Configuration.ownResources configuration
            failtest "A relative health socket must be refused"
        with WebConfigurationException [ WebStartupProblem.InvalidSetting WebSetting.WriterHealthSocket ] ->
            ())

[<Tests>]
let tests =
    testList
        "host configuration"
        [
            testCase "one invalid OIDC setting names only that setting" individualOidcSetting
            testCase
                "the writer starts only with methods that prove a second factor"
                acceptedMethodsSetting
            testCase "the front reads no storage, key or identity secret" frontHoldsNoSecret
            testCase
                "the writer admits one exact unprivileged peer and an absolute socket"
                writerPeer
            testCase "key ring requires an existing protected directory" keyRing
            testCase "the idle limit leaves time to answer its notice" idleLimit
            testCase "the ledger key file admits a private P-256 private key only" ledgerKeyFile
            testCase "the service setting registry matches the configuration contract" catalogue
            testCase "defaults are bounded and out-of-range settings are refused" limits
            testCase "the connection input is owner-private and strict UTF-8" privateConnection
            testCase
                "digest settings are optional as a group and validated at startup"
                digestAvailability
            testCase "digest credential and trust files use private admission" digestPrivateFiles
            testCase "provider capacity must cover the concurrent workload budgets" poolCapacity
        ]
    |> testSequenced
