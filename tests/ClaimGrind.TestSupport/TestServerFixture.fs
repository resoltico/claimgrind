module ClaimGrind.TestSupport.TestServerFixture

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Security.Claims
open System.Text
open System.Text.Json
open System.Security.Cryptography
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection.Extensions
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Server
open ClaimGrind.Server.Composition
open ClaimGrind.TestSupport.HandlerStub

let origin = Uri "https://localhost:5443"

let oidc =
    {
        Issuer = Uri "https://issuer.example.test/realm"
        TrustRoot = None
        ClientId = "web"
        ClientSecret = "synthetic"
        ApiAudience = "api"
        CliClientId = "cli"
        CliApprovalClientId = "cli-approval"
        WebApprovalClientId = "web-approval"
        WebApprovalClientSecret = "synthetic"
        AcceptedMethods = ClaimGrind.TestSupport.SyntheticMethod.accepted
        ServiceClientIds = Set.singleton "service"
    }

let internal sessionStore (database: PostgresFixture.Database) =
    SessionStore(database.RuntimeSource, database.Installation) :> ISessionStore

/// Synthetic issuer claims use whole seconds; wait until the real browser admission can protect them.
let internal protectedBrowserCredential (database: PostgresFixture.Database) principal =
    task {
        use connection = database.RuntimeSource.OpenConnection()
        let timer = Diagnostics.Stopwatch.StartNew()
        let mutable credential = None

        while credential.IsNone && timer.Elapsed < TimeSpan.FromSeconds 10. do
            let! state =
                Credentials.current connection principal Threading.CancellationToken.None

            let issued =
                DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds())

            let! observed = SessionRows.now connection Threading.CancellationToken.None

            match
                Credentials.browser
                    database.Fixture.InstallationId
                    observed
                    state
                    (Some
                        {
                            IssuedAt = issued
                            AuthenticatedAt = issued
                        })
            with
            | BrowserCredential.Protected _ as value -> credential <- Some value
            | BrowserCredential.StatusOnly -> ()

            if credential.IsNone then
                do! Task.Delay 100

        return
            credential
            |> Option.defaultWith (fun () ->
                invalidOp "Synthetic browser credentials did not become fresh.")
    }

let internal waitForFreshBrowserProof database principal =
    task {
        let! _ = protectedBrowserCredential database principal
        return ()
    }

let limits =
    {
        CorePermitLimit = 4
        CoreQueueLimit = 8
        LoginPermitLimit = 60
    }

/// In-process hosts combine the writer's application routes with the front's documents.
let configuration: WriterConfiguration =
    {
        KeyRingDirectory = DirectoryInfo(Path.GetTempPath())
        Binding = WebBindings.create origin "127.0.0.1" 5443
        ConnectionString = "synthetic-not-opened"
        WitnessConnectionString = "synthetic-not-opened"
        AuditorConnectionString = "synthetic-not-opened"
        AuditAuthorityInterval = TimeSpan.FromMinutes 5.
        AuditFullInterval = TimeSpan.FromHours 24.
        MetricsHost = None
        Socket = "/nonexistent/claimgrind-writer.sock"
        HealthSocket = "/nonexistent/claimgrind-health.sock"
        Peer = { User = 1u; Group = 1u }
        SessionIdle = TimeSpan.FromMinutes 30.
        SessionAbsolute = TimeSpan.FromHours 8.
        RequestGate = limits
        Oidc = Some oidc
        Digest = None
    }

let private services (builder: WebApplicationBuilder) sessions =
    builder.Logging.ClearProviders() |> ignore
    builder.WebHost.UseTestServer() |> ignore

    builder.Services.AddDataProtection() |> ignore

    // A fixed stand-in for the runtime's keyed tag; the derivation is tested with the cipher.
    builder.Services.AddSingleton(
        PrincipalTagger(fun principal ->
            "tag-" + (ClaimGrind.Domain.PrincipalKey.naturalKey principal).Substring(0, 16))
    )
    |> ignore

    builder.Services.Replace(
        ServiceDescriptor.Singleton<IDataProtectionProvider>(EphemeralDataProtectionProvider())
    )
    |> ignore

    builder.Services.AddAntiforgery(fun options ->
        options.HeaderName <- "X-ClaimGrind-Antiforgery"
        options.Cookie.Name <- "__Host-ClaimGrindAntiforgery"
        options.Cookie.SecurePolicy <- CookieSecurePolicy.Always)
    |> ignore

    // As in the product, a credential belongs to the browser session it was issued in.
    builder.Services.AddSingleton<
        Microsoft.AspNetCore.Antiforgery.IAntiforgeryAdditionalDataProvider,
        BrowserAntiforgeryScope
     >()
    |> ignore

    builder.Services
        .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(fun options ->
            options.Cookie.Name <- "__Host-ClaimGrindSession"
            options.Cookie.SecurePolicy <- CookieSecurePolicy.Always

            options.Events.OnRedirectToLogin <-
                Func<RedirectContext<CookieAuthenticationOptions>, Task>(fun context ->
                    context.Response.StatusCode <- 401
                    Task.CompletedTask))
    |> ignore

    sessions
    |> Option.iter (fun storage ->
        builder.Services.AddSingleton<
            Microsoft.Extensions.Options.IPostConfigureOptions<CookieAuthenticationOptions>
         >
            (fun provider ->
                let protection = provider.GetRequiredService<IDataProtectionProvider>()

                Microsoft.Extensions.Options.PostConfigureOptions<CookieAuthenticationOptions>(
                    CookieAuthenticationDefaults.AuthenticationScheme,
                    fun options ->
                        options.SessionStore <-
                            OidcTicketStore(
                                oidc.Issuer,
                                ClaimGrind.TestSupport.SyntheticMethod.accepted,
                                TimeSpan.FromMinutes 30.,
                                TimeSpan.FromHours 8.,
                                storage,
                                SessionResults.providerSessionTag,
                                protection,
                                ignore
                            )
                )
                :> Microsoft.Extensions.Options.IPostConfigureOptions<CookieAuthenticationOptions>)
        |> ignore)

    builder.Services.AddAuthorization() |> ignore
    RateLimits.configure limits builder.Services

let private pipeline files (application: WebApplication) sink readiness =
    application.Use(
        Func<HttpContext, RequestDelegate, Task>(fun context next ->
            // The test server sets no client address; a test may set one ahead of this pipeline.
            if isNull context.Connection.RemoteIpAddress then
                context.Connection.RemoteIpAddress <- IPAddress.Loopback

            HttpHeaders.register origin context
            next.Invoke context)
    )
    |> ignore

    application.Use(Func<HttpContext, RequestDelegate, Task>(RequestLog.middleware sink))
    |> ignore

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(
            RouteSupport.handleFailures
                (RequestLog.reportException sink)
                application.Lifetime.ApplicationStopping
        )
    )
    |> ignore

    for route in HostPaths.health do
        match route.Target with
        | HealthTarget.Live
        | HealthTarget.Ready ->
            application.Use(
                Func<HttpContext, RequestDelegate, Task>(
                    HostRoutes.health route.Route.Path (route.Target = HealthTarget.Live) (fun () ->
                        route.Target = HealthTarget.Live || readiness ())
                )
            )
            |> ignore
        | _ -> ()

    HostRoutes.publicAssets files application |> ignore

    application.Use(Func<HttpContext, RequestDelegate, Task>(RateLimits.ingress))
    |> ignore

    application.Use(Func<HttpContext, RequestDelegate, Task>(ApiRoutes.ingress))
    |> ignore

    RateLimits.authentication application
    application.UseRateLimiter() |> ignore
    application.UseAuthorization() |> ignore

let private login
    (storage: ISessionStore option)
    (credentialFor: (string -> BrowserCredential) option)
    (context: HttpContext)
    : Task =
    task {
        let subject =
            if context.Request.Query.ContainsKey "subject" then
                context.Request.Query["subject"].ToString()
            else
                "synthetic-human"

        let identity =
            ClaimsIdentity(
                [ System.Security.Claims.Claim("sub", subject) ],
                CookieAuthenticationDefaults.AuthenticationScheme
            )

        // Synthetic authenticated hints exercise production claim propagation; this route exists only in tests.
        for name in [ "name"; "preferred_username"; "email" ] do
            if context.Request.Query.ContainsKey name then
                identity.AddClaim(Claim(name, context.Request.Query[name].ToString()))

        let properties = AuthenticationProperties()
        let unproven = context.Request.Query.ContainsKey "unproven"

        let cookies =
            context.RequestServices
                .GetRequiredService<
                    Microsoft.Extensions.Options.IOptionsMonitor<CookieAuthenticationOptions>
                  >()
                .Get(CookieAuthenticationDefaults.AuthenticationScheme)

        if isNull cookies.SessionStore then
            // Framework-only test cookies carry an explicit fixture-selected proof.
            BrowserTicket.bind
                properties
                (if unproven then
                     BrowserAdmission.Unproven
                 else
                     credentialFor
                     |> Option.map (fun select -> select subject)
                     |> Option.defaultValue BrowserCredential.StatusOnly
                     |> BrowserAdmission.Proven)

            properties.Items[AuthMiddleware.idTokenProperty] <- "synthetic-logout-hint"

        if storage.IsSome && (unproven || context.Request.Query.ContainsKey "protected") then
            let store =
                storage
                |> Option.defaultWith (fun () ->
                    invalidOp "A protected fixture login needs session storage.")

            let! flow = store.StartFlow context.RequestAborted
            let now = DateTimeOffset.UtcNow
            properties.Items[BrowserTicket.flowProperty] <- flow.ToString("D")

            {
                IssuedAt = now
                AuthenticatedAt = now
            }
            |> (if unproven then
                    PersonSignIn.Unproven
                else
                    PersonSignIn.Proven)
            |> BrowserTicket.recordSignIn properties

        do!
            context.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                ClaimsPrincipal identity,
                properties
            )

        context.Response.StatusCode <- 200
    }

let publishedInventory directory (buildAssets: (string * byte array) list) =
    let sha256 (bytes: byte array) = SHA256.HashData bytes
    let script = "document.querySelector('canvas').width = 1;"

    let html =
        $"<!doctype html><html><head></head><body><canvas></canvas><script>{script}</script></body></html>"
        |> Encoding.UTF8.GetBytes

    File.WriteAllBytes(Path.Combine(directory, "attachment-preview.viewer"), html)

    let scripts = "assets/test-handshake.js"

    let entry markup =
        markup + $"<script src=\"/{scripts}\"></script>"

    let documents =
        [
            "index.html", entry "<!doctype html><title>Synthetic ClaimGrind</title>"
            "auth-recovery.html",
            entry
                "<!doctype html><main><h1 id=\"sign-in-incomplete\">Synthetic recovery</h1></main>"
            "approval-ended.html",
            entry "<!doctype html><main><h1 id=\"approval-ended\">Synthetic end</h1></main>"
            scripts, $"globalThis.fixtureContract = \"{ContractIdentity.value}\";"
            "LICENSE.txt", "Synthetic license"
            "PROJECT-NOTICE.md", "# Synthetic project notice"
            "LICENSE-COMMERCIAL.md", "# Synthetic commercial notice"
            "THIRD-PARTY-NOTICES.txt", "Synthetic dependency notices"
            "SOURCE.tar.gz", "Synthetic source bytes"
        ]
        |> List.map (fun (path, text) -> path, Encoding.UTF8.GetBytes text)

    let root = Path.Combine(RepositoryRoot.find (), "web", "locales")

    let source language =
        [
            NativeCatalog.core language
            File.ReadAllBytes(Path.Combine(root, language + ".json"))
        ]

    let catalogs =
        LocalizationPolicy.languages
        |> List.map (fun language ->
            let entries, _ = LocalizationPolicy.load language (source "en") (source language)
            let bytes = LocalizationPolicy.browserCatalog (Map.toList entries)
            let hash = sha256 bytes |> Convert.ToHexStringLower
            language, ($"assets/catalogs/{language}.{hash}.json", bytes))

    let catalogManifest =
        catalogs
        |> List.map (fun (language, (path, _)) -> language, "/" + path)
        |> Map.ofList
        |> JsonSerializer.SerializeToUtf8Bytes

    let assets =
        documents
        @ [ "catalog-manifest.json", catalogManifest ]
        @ List.map snd catalogs
        @ buildAssets
        |> Map.ofList
        |> Map.toList
        |> List.map (fun (path, bytes) ->
            let file = Path.Combine(directory, path)
            Directory.CreateDirectory(Path.GetDirectoryName file |> nonNull) |> ignore
            File.WriteAllBytes(file, bytes)

            {|
                path = "/" + path
                sha256 = sha256 bytes |> Convert.ToHexStringLower
            |})

    File.WriteAllBytes(
        Path.Combine(directory, "public-assets.json"),
        JsonSerializer.SerializeToUtf8Bytes
            {|
                schema = 1
                identityChunks = [ "/" + scripts ]
                graph = Map.ofList [ "/" + scripts, Array.empty<string> ]
                assets = assets
                viewer =
                    {|
                        resources = Array.empty<string>
                        sha256 = sha256 html |> Convert.ToHexStringLower
                        scriptSha256 =
                            script |> Encoding.UTF8.GetBytes |> sha256 |> Convert.ToBase64String
                    |}
            |}
    )

type Host
    (
        ready: bool,
        ?forActor: PrincipalKey -> ServiceContext,
        ?installationId: Guid,
        ?sessions: ClaimGrind.Application.ISessionStore,
        ?buildAssets: (string * byte array) list,
        ?serviceSetup: IServiceCollection -> unit,
        ?browserCredentialFor: (string -> BrowserCredential)
    ) =
    let assets = Directory.CreateTempSubdirectory("claimgrind-host-").FullName
    let sink = new StringWriter()
    let facade = Stub()
    let installationId = defaultArg installationId HandlerStub.operationId

    let builder =
        WebApplication.CreateBuilder(WebApplicationOptions(WebRootPath = assets))

    do
        publishedInventory assets (defaultArg buildAssets [])
        services builder sessions
        serviceSetup |> Option.iter (fun configure -> configure builder.Services)

    let files = PublicAssets.Inventory assets
    do builder.Services.AddSingleton files |> ignore
    let application = builder.Build()

    do
        pipeline files application sink (fun () -> ready)

        application.MapPost("/__test/login", RequestDelegate(login sessions browserCredentialFor))
        |> ignore

        HostRoutes.mapApplication
            configuration
            installationId
            (Some(Uri "https://issuer.example.test/logout"))
            (if forActor.IsSome then
                 ClaimGrind.Server.ApiRoutes.route
             else
                 facade.Handlers)
            (fun principal requester _ action ->
                task {
                    if not facade.RuntimeAvailable then
                        return Error ActorAdmissionFailure.Stopping
                    else
                        facade.Principal <- Some principal
                        // Stands in for the core resolving the requester inside its snapshot.
                        facade.ResolvedActor |> Option.iter requester

                        let actor =
                            match forActor with
                            | Some factory -> factory principal
                            | None -> facade.InvocationContext principal

                        let! result = action actor
                        return Ok result
                })
            application

        HostRoutes.mapDocuments files application

        application.StartAsync().GetAwaiter().GetResult()

    let client = application.GetTestClient()
    let mutable cookies = Map.empty<string, string>
    do client.BaseAddress <- origin
    member _.Client = client
    member _.AssetsDirectory = assets

    /// The cookies a browser would send, for a request a test builds itself.
    member _.Cookies = cookies |> Map.toList |> List.map snd |> String.concat "; "
    member _.Services = application.Services
    member _.HandlerStub = facade
    member _.Log = sink.ToString()

    member _.ClearLog() =
        sink.GetStringBuilder().Clear() |> ignore

    member this.SendResponse
        (
            method: HttpMethod,
            path: string,
            body: byte array option,
            headers: (string * string) list,
            ?cancellationToken: System.Threading.CancellationToken
        ) =
        task {
            use request = new HttpRequestMessage(method, path)
            request.Headers.Host <- origin.Authority

            request.Headers.TryAddWithoutValidation("Cookie", this.Cookies) |> ignore

            for name, value in headers do
                request.Headers.TryAddWithoutValidation(name, value) |> ignore

            body
            |> Option.iter (fun bytes ->
                let content = new ByteArrayContent(bytes) in
                content.Headers.ContentType <- MediaTypeHeaderValue.Parse "application/json"
                request.Content <- content)

            let! response =
                client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    defaultArg cancellationToken System.Threading.CancellationToken.None
                )

            match response.Headers.TryGetValues "Set-Cookie" with
            | true, values ->
                for value in nonNull values do
                    let pair = value.Split(';', 2)[0] in
                    cookies <- Map.add (pair.Split('=', 2)[0]) pair cookies
            | _ -> ()

            return response
        }

    member this.Send(method, path, body, headers) =
        task {
            use! response = this.SendResponse(method, path, body, headers)
            let! payload = response.Content.ReadAsByteArrayAsync()
            return int response.StatusCode, payload
        }

    member this.Bootstrap() =
        this.Send(
            HttpMethod.Get,
            "/api/session",
            None,
            [ "ClaimGrind-Contract", ContractIdentity.value ]
        )

    member this.Token() =
        task {
            let! _, bytes = this.Bootstrap()
            use doc = JsonDocument.Parse bytes

            return
                doc.RootElement
                    .GetProperty("outcome")
                    .GetProperty("data")
                    .GetProperty("antiforgeryToken")
                    .GetString()
                |> nonNull
        }

    member this.Login() =
        this.Send(HttpMethod.Post, "/__test/login", None, [])

    member this.LoginProtected() =
        this.Send(HttpMethod.Post, "/__test/login?protected=true", None, [])

    member this.CallResponse
        (
            endpoint,
            body,
            token,
            ?fingerprint: string,
            ?installation: string,
            ?representation: Representation,
            ?cancellationToken: System.Threading.CancellationToken
        ) =
        this.SendResponse(
            HttpMethod.Post,
            "/api/" + endpoint,
            Some body,
            [
                "Origin", origin.GetLeftPart(UriPartial.Authority)
                "X-ClaimGrind-Antiforgery", token
                "ClaimGrind-Contract", defaultArg fingerprint (ContractIdentity.value)
                "ClaimGrind-Installation", defaultArg installation (installationId.ToString("D"))
                match representation with
                | Some value -> Representation.HeaderName, Representation.token value
                | None -> ()
            ],
            ?cancellationToken = cancellationToken
        )

    member this.Call
        (
            endpoint,
            body,
            token,
            ?fingerprint: string,
            ?installation: string,
            ?representation: Representation
        ) =
        task {
            use! response =
                this.CallResponse(
                    endpoint,
                    body,
                    token,
                    ?fingerprint = fingerprint,
                    ?installation = installation,
                    ?representation = representation
                )

            let! payload = response.Content.ReadAsByteArrayAsync()
            return int response.StatusCode, payload
        }

    interface IDisposable with
        member _.Dispose() =
            client.Dispose()
            application.StopAsync().GetAwaiter().GetResult()
            application.DisposeAsync().AsTask().GetAwaiter().GetResult()
            sink.Dispose()
            Directory.Delete(assets, true)

/// Hold a real async authentication owner without starting provider/core work.
let internal holdAuthentication (admission: ClaimGrind.Server.AuthenticationAdmission) context =
    task {
        let entered =
            System.Threading.Tasks.TaskCompletionSource(
                System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
            )

        let release =
            System.Threading.Tasks.TaskCompletionSource(
                System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
            )

        let work =
            admission.Run(
                context,
                fun _ ->
                    task {
                        entered.SetResult()
                        do! release.Task
                    }
            )

        do! entered.Task.WaitAsync(System.TimeSpan.FromSeconds 3.)

        return
            { new System.IDisposable with
                member _.Dispose() =
                    release.TrySetResult() |> ignore
                    work.GetAwaiter().GetResult() |> ignore
            }
    }
