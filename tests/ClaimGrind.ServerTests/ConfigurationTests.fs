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
    let configuration, key = Configuration.load ()
    use key = key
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
        File.WriteAllText(connection, "Host=localhost;Maximum Pool Size=15")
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
        Environment.SetEnvironmentVariable("CLAIMGRIND_CONNECTION_FILE", connection)
        Environment.SetEnvironmentVariable("CLAIMGRIND_WITNESS_CONNECTION_FILE", connection)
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
        Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_SERVICE_CLIENT_IDS", "automation")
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
                "CLAIMGRIND_DATA_KEY_FILE"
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
                "CLAIMGRIND_OIDC_SERVICE_CLIENT_IDS"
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
            value.RequestGate.CoreQueueLimit
            8
            "Queued writers leave ingress capacity for other work"

        for name, value in
            [
                "CLAIMGRIND_WEB_CORE_PERMITS", "5"
                "CLAIMGRIND_WEB_CORE_QUEUE", "-1"
                "CLAIMGRIND_WEB_CORE_QUEUE", "9"
                "CLAIMGRIND_WEB_LOGIN_PERMITS", "nonnumeric"
            ] do
            Environment.SetEnvironmentVariable(name, value)
            Expect.throws (fun () -> load () |> ignore) "Invalid bounds fail closed"
            Environment.SetEnvironmentVariable(name, null))

let private poolCapacity () =
    configured (fun directory connection ->
        let witness = Path.Combine(directory, "witness.connection")
        File.WriteAllText(witness, "Host=localhost;Maximum Pool Size=5")
        File.SetUnixFileMode(witness, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

        Environment.SetEnvironmentVariable(
            WebSettings.token WebSetting.WitnessConnectionFile,
            witness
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
            "Host=localhost;Maximum Pool Size=13"
            "Fourteen primary slots are required"

        rejects connection "Host=localhost;Pooling=false" "The primary must pool"
        File.WriteAllText(connection, "Host=localhost;Maximum Pool Size=14")

        rejects
            witness
            "Host=localhost;Maximum Pool Size=4"
            "The witness needs a fifth slot for observation"

        File.WriteAllText(witness, "Host=localhost;Maximum Pool Size=5")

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
        File.WriteAllText(connection, "Host=localhost;Maximum Pool Size=16")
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
        File.WriteAllText(connection, "Host=localhost;Maximum Pool Size=16")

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

let private individualOidcSetting () =
    configured (fun _ _ ->
        Environment.SetEnvironmentVariable("CLAIMGRIND_OIDC_API_AUDIENCE", null)

        try
            let configuration = load ()
            use _resources = Configuration.ownResources configuration
            failtest "An empty OIDC audience must be rejected"
        with WebConfigurationException [ WebStartupProblem.MissingSetting WebSetting.OidcApiAudience ] ->
            ())

[<Tests>]
let tests =
    testList
        "host configuration"
        [
            testCase "one invalid OIDC setting names only that setting" individualOidcSetting
            testCase "key ring requires an existing protected directory" keyRing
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
