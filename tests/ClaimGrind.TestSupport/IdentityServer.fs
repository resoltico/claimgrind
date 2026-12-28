module internal ClaimGrind.TestSupport.IdentityServer

open System
open System.IO
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Text
open System.Net.Http
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open DotNet.Testcontainers.Builders
open DotNet.Testcontainers.Configurations
open DotNet.Testcontainers.Containers

let private rootCertificate () =
    use key = RSA.Create 2048

    let request =
        CertificateRequest(
            "CN=ClaimGrind synthetic identity root",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1
        )

    request.CertificateExtensions.Add(X509BasicConstraintsExtension(true, false, 0, true))

    request.CertificateExtensions.Add(
        X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign ||| X509KeyUsageFlags.CrlSign, true)
    )

    request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1.), DateTimeOffset.UtcNow.AddDays 1.)

let private serverCertificate (root: X509Certificate2) =
    let key = RSA.Create 2048

    let request =
        CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)

    let names = SubjectAlternativeNameBuilder()
    names.AddDnsName "localhost"
    request.CertificateExtensions.Add(names.Build())
    request.CertificateExtensions.Add(X509BasicConstraintsExtension(false, false, 0, true))
    let usages = OidCollection()
    usages.Add(Oid "1.3.6.1.5.5.7.3.1") |> ignore
    request.CertificateExtensions.Add(X509EnhancedKeyUsageExtension(usages, true))

    use issued =
        request.Create(
            root,
            DateTimeOffset.UtcNow.AddHours(-1.),
            DateTimeOffset(root.NotAfter.ToUniversalTime()).AddMinutes(-1.),
            RandomNumberGenerator.GetBytes 16
        )

    key, issued.CopyWithPrivateKey key

let private secret () =
    RandomNumberGenerator.GetBytes 24 |> Convert.ToHexStringLower

// A readiness prerequisite only; the published host still performs authoritative metadata admission.
let internal metadataMatches issuer (bytes: ReadOnlyMemory<byte>) =
    try
        use document = JsonDocument.Parse bytes

        if document.RootElement.ValueKind <> JsonValueKind.Object then
            false
        else
            match document.RootElement.TryGetProperty "issuer" with
            | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() = issuer
            | _ -> false
    with :? JsonException ->
        false

let private keycloakImage (lines: seq<string>) =
    let stage =
        Regex(
            @"\A\s*FROM\s+(.+?)\s+AS\s+keycloak\s*\z",
            RegexOptions.IgnoreCase
            ||| RegexOptions.CultureInvariant
            ||| RegexOptions.NonBacktracking
        )

    let pin =
        @"\Aquay\.io/keycloak/keycloak:[A-Za-z0-9_][A-Za-z0-9_.-]*@sha256:[0-9a-f]{64}\z"

    match lines |> Seq.map stage.Match |> Seq.filter _.Success |> Seq.tryExactlyOne with
    | Some declaration when Regex.IsMatch(declaration.Groups[1].Value, pin) ->
        declaration.Groups[1].Value
    | _ ->
        invalidOp
            "deployment/Dockerfile must declare one digest-pinned Keycloak image in its keycloak stage."

let private pinnedImage () =
    Path.Combine(RepositoryRoot.find (), "deployment", "Dockerfile")
    |> File.ReadLines
    |> keycloakImage

// Share the augmented server image only. Each fixture imports fresh realms and generates its
// own credentials, keys and runtime data in an independently owned container.
let private optimizedImage =
    lazy
        let context = Directory.CreateTempSubdirectory("claimgrind-identity-build-")
        let path = Path.Combine(context.FullName, "Dockerfile")
        let image = pinnedImage ()

        let run = Guid.NewGuid().ToString("N")

        // Removing an image also removes its unnamed layers. The label keeps this run from building on
        // those of another, which can end and remove them at any moment.
        File.WriteAllText(
            path,
            $"FROM {image}\nLABEL claimgrind.identity-test={run}\nRUN /opt/keycloak/bin/kc.sh build --db=dev-file --cache=local\n"
        )

        try
            let timer = System.Diagnostics.Stopwatch.StartNew()

            let configured =
                ImageFromDockerfileBuilder()
                    .WithName("claimgrind-identity-test:" + run)
                    .WithDockerfileDirectory(context.FullName)
                    .WithDeleteIfExists(false)
                    .WithCleanUp(true)
                    .Build()

            use deadline = new CancellationTokenSource(TimeSpan.FromMinutes 3.)
            configured.CreateAsync(deadline.Token).GetAwaiter().GetResult()

            Console.WriteLine(
                $"Acceptance identity image preparation: {timer.Elapsed.TotalSeconds:F2}s"
            )

            configured.FullName
        finally
            context.Delete true

type Identity
    (
        origin: string,
        accessTokenLifespan: int,
        accounts: IdentityRealm.Account list,
        ?optimized: bool
    ) =
    let optimized = defaultArg optimized false
    let image = if optimized then optimizedImage.Value else pinnedImage ()

    let realm: IdentityRealm.Definition =
        {
            Name = "synthetic"
            Origin = origin
            AccessTokenLifespan = accessTokenLifespan
            Accounts = accounts
        }

    let root = rootCertificate ()
    let key, certificate = serverCertificate root

    let webSecret = secret ()
    let webApprovalSecret = secret ()
    let serviceSecret = secret ()
    let unscopedSecret = secret ()
    let password = secret ()
    let adminPassword = secret ()
    let foreignSecret = secret ()

    let runId = Guid.NewGuid().ToString "N"

    let container =
        ContainerBuilder(image)
            .WithName("claimgrind-identity-test-" + runId)
            .WithLabel("claimgrind.test", "identity")
            .WithLabel("claimgrind.test-run", runId)
            .WithCreateParameterModifier(fun parameters ->
                parameters.User <- "0"
                (nonNull parameters.HostConfig).Memory <- 2L * 1024L * 1024L * 1024L)
            .WithTmpfsMount("/opt/keycloak/data/h2")
            .WithPortBinding(8443, true)
            .WithCreateParameterModifier(FixturePorts.publish)
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "synthetic-admin")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", adminPassword)
            .WithResourceMapping(
                Encoding.UTF8.GetBytes(
                    certificate.ExportCertificatePem() + root.ExportCertificatePem()
                ),
                FilePath.Of "/opt/keycloak/conf/server.crt",
                0u,
                0u,
                UnixFileModes.UserRead
            )
            .WithResourceMapping(
                Encoding.UTF8.GetBytes(key.ExportPkcs8PrivateKeyPem()),
                FilePath.Of "/opt/keycloak/conf/server.key",
                0u,
                0u,
                UnixFileModes.UserRead
            )
            .WithResourceMapping(
                IdentityRealm.bytes
                    realm
                    {
                        Web = webSecret
                        WebApproval = webApprovalSecret
                        Service = serviceSecret
                        Unscoped = unscopedSecret
                    }
                    password,
                FilePath.Of "/opt/keycloak/data/import/realm.json"
            )
            .WithResourceMapping(
                IdentityRealm.bytes
                    { realm with
                        Name = "foreign"
                        Accounts =
                            realm.Accounts
                            |> List.map (fun account -> { account with Subject = None })
                    }
                    {
                        Web = webSecret
                        WebApproval = webApprovalSecret
                        Service = foreignSecret
                        Unscoped = unscopedSecret
                    }
                    password,
                FilePath.Of "/opt/keycloak/data/import/foreign.json"
            )
            .WithCommand(
                [|
                    if optimized then
                        "start"
                        "--optimized"
                    else
                        "start-dev"
                    "--http-enabled=false"
                    "--hostname-strict=false"
                    "--https-certificate-file=/opt/keycloak/conf/server.crt"
                    "--https-certificate-key-file=/opt/keycloak/conf/server.key"
                    "--import-realm"
                    "--log-level=warn"
                |]
            )
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(8443))
            .Build()

    member _.Root = root
    member _.WebSecret = webSecret
    member _.WebApprovalSecret = webApprovalSecret
    member _.ServiceSecret = serviceSecret

    member _.Issuer =
        "https://localhost:"
        + string (container.GetMappedPublicPort 8443)
        + "/realms/"
        + realm.Name

    member _.Credentials =
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes
            {|
                webClientId = "web"
                webClientSecret = webSecret
                apiAudience = "api"
                serviceClientId = "service"
                serviceClientSecret = serviceSecret
                secondServiceClientId = "second-service"
                publicClientId = "cli"
                approvalClientId = "cli-approval"
                webApprovalClientId = "web-approval"
                webApprovalClientSecret = webApprovalSecret
                unscopedClientId = "unscoped"
                unscopedClientSecret = unscopedSecret
                adminUsername = "synthetic-admin"
                adminPassword = adminPassword
                foreignRealm = "foreign"
                foreignClientSecret = foreignSecret
                users =
                    accounts
                    |> List.map (fun account ->
                        {|
                            username = account.Username
                            password = password
                        |})
                    |> List.toArray
            |}

    member this.Start(token: CancellationToken) =
        task {
            do! container.StartAsync token
            use handler = ClaimGrind.Server.AuthMiddleware.syntheticTrustHandler root

            use client =
                new HttpClient(
                    handler,
                    false,
                    Timeout = TimeSpan.FromSeconds 5.,
                    MaxResponseContentBufferSize = 65536L
                )

            do! IdentityReadiness.waitForIssuer client (Uri this.Issuer) token
        }

    member this.Start(http: HttpClient, token: CancellationToken) =
        task {
            do! container.StartAsync token
            let issuer = this.Issuer

            do!
                ClaimGrind.TestSupport.IdentityReadiness.wait
                    http
                    (Uri(issuer + "/.well-known/openid-configuration"))
                    (metadataMatches issuer)
                    token
        }

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    try
                        do! container.DisposeAsync().AsTask()
                    finally
                        certificate.Dispose()
                        key.Dispose()
                        root.Dispose()
                }
            )
