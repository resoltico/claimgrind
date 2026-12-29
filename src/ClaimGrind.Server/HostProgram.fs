module ClaimGrind.Server.HostProgram

open ClaimGrind.Server
open ClaimGrind.CommandLine

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.HostSecurity


open System
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Antiforgery
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.StaticFiles
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Hosting
open ClaimGrind.Server.Composition

let private assetDirectory () =
    let published = Path.Combine(AppContext.BaseDirectory, "wwwroot")
    let index = Path.Combine(published, "index.html")

    if Directory.Exists(published) && File.Exists(index) then
        published
    else
        WebStartupDiagnostics.refuse WebStartupProblem.AssetsMissing

let private configureFrontKestrel
    (configuration: FrontConfiguration)
    (builder: WebApplicationBuilder)
    =
    builder.WebHost.ConfigureKestrel(fun options ->
        options.AddServerHeader <- false
        options.Limits.MaxRequestBodySize <- int64 Limits.MaximumRequestBytes
        // A client that holds a connection without finishing its request loses it.
        options.Limits.RequestHeadersTimeout <- FrontLimits.headersTimeout
        options.Limits.MaxRequestHeadersTotalSize <- WriterTransport.frontHeaderBytes
        options.Limits.MinRequestBodyDataRate <- FrontLimits.bodyDataRate

        options.Listen(
            configuration.Binding.ListenAddress,
            configuration.Binding.ListenPort,
            fun listen ->
                listen.Protocols <- FrontProtocols.http

                listen.UseHttps(
                    FrontProtocols.handshake
                        configuration.Binding.Origin
                        configuration.Certificate
                        (OperatingSystem.IsLinux())
                )
                |> ignore
        ))
    |> ignore

/// The writer listens only on its Unix socket and admits only the configured front user.
let private configureWriterKestrel
    (configuration: WriterConfiguration)
    (builder: WebApplicationBuilder)
    =
    builder.WebHost.ConfigureKestrel(fun options ->
        options.AddServerHeader <- false
        options.Limits.MaxRequestBodySize <- int64 Limits.MaximumRequestBytes
        options.Limits.MaxRequestHeadersTotalSize <- WriterTransport.writerHeaderBytes

        options.ListenUnixSocket(
            configuration.Socket,
            fun listen ->
                listen.Use(WriterTransport.admitPeer Console.Error configuration.Peer) |> ignore
        )

        options.ListenUnixSocket(
            configuration.HealthSocket,
            fun listen -> listen.Use(WriterTransport.admitOwner Console.Error) |> ignore
        ))
    |> ignore

let private configureAntiforgery
    directory
    keyRing
    issuer
    methods
    idle
    sessions
    providerSessionTag
    (services: IServiceCollection)
    =
    SessionKeys.configure directory keyRing issuer methods idle sessions providerSessionTag services

    services.AddAntiforgery(fun options ->
        options.HeaderName <- HttpNames.AntiforgeryHeader
        options.SuppressReadingTokenFromFormBody <- true
        options.Cookie.Name <- "__Host-ClaimGrindAntiforgery"
        options.Cookie.HttpOnly <- true
        options.Cookie.IsEssential <- true
        options.Cookie.Path <- "/"
        options.Cookie.SecurePolicy <- CookieSecurePolicy.Always
        options.Cookie.SameSite <- SameSiteMode.Strict)
    |> ignore

let private requireTrustedConnection
    (configuration: FrontConfiguration)
    (context: HttpContext)
    (next: RequestDelegate)
    : Task =
    (task {
        match RequestGate.connection configuration.Binding context with
        | Ok() -> do! next.Invoke(context)
        | Error failure ->
            HttpHeaders.noStore context
            do! (RouteSupport.gateFailure context failure).ExecuteAsync(context)
    }
    :> Task)

let private openRuntime
    (configuration: WriterConfiguration)
    (masterKey: MasterKey)
    (ledgerKey: LedgerSigningKey)
    (ct: CancellationToken)
    =
    task {
        let! opened =
            Runtime.openWitnessedConnection
                configuration.ConnectionString
                configuration.WitnessConnectionString
                masterKey
                ledgerKey
                ct

        match opened with
        | Ok value -> return value
        | Error RuntimeOpenFault.Cancelled when ct.IsCancellationRequested ->
            return raise (OperationCanceledException(ct))
        | Error reason -> return WebStartupDiagnostics.refuse (WebStartupProblem.RuntimeOpen reason)
    }

/// The writer's services; the caller chooses its listener.
let internal configuredBuilder
    (log: BoundedLog)
    (configuration: WriterConfiguration)
    (oidc: OidcConfiguration)
    (runtime: IRuntime)
    =
    let builder = WebApplication.CreateBuilder()

    builder.Logging.ClearProviders() |> ignore

    builder.Logging.AddProvider(new FrameworkExceptionLog(RequestLog.reportRequestException log))
    |> ignore

    configureAntiforgery
        configuration.KeyRingDirectory
        (KeyRingSeal(runtime.SealKeyRing, runtime.OpenKeyRing))
        oidc.Issuer
        oidc.AcceptedMethods
        configuration.SessionIdle
        runtime.Sessions
        (fun name -> runtime.ProviderSessionTag(oidc.Issuer, name))
        builder.Services

    AuthMiddleware.configure oidc configuration.SessionAbsolute builder.Services
    builder.Services.AddSingleton(PrincipalTagger runtime.PrincipalTag) |> ignore

    RateLimits.configure configuration.RequestGate builder.Services
    MetricExport.configure configuration.MetricsHost builder.Services

    builder.Services.AddHostedService<HousekeepingService>(fun _ ->
        new HousekeepingService(
            (fun token ->
                task {
                    let! result = runtime.Housekeep token
                    WebMetrics.sessionsExpired result.SessionsDeleted
                }),
            TimeProvider.System
        ))
    |> ignore

    configuration.Digest
    |> Option.iter (fun digest ->
        builder.Services.AddHostedService<DigestService>(fun _ ->
            new DigestService(
                DigestService.runDue Console.Error configuration.Binding.Origin runtime digest,
                TimeProvider.System
            ))
        |> ignore)

    builder.Services.AddAuthorization() |> ignore
    builder

let private healthRoutes (application: WebApplication) readiness =
    for probe in HostPaths.health |> List.filter _.Public do
        application.Use(
            Func<HttpContext, RequestDelegate, Task>(
                HostRoutes.health
                    probe.Route.Path
                    (probe.Target = HealthTarget.Live)
                    (readiness probe)
            )
        )
        |> ignore

/// The writer's pipeline: the front's ingress facts first, then every credential gate unchanged.
let private configureWriterRoutes
    (log: BoundedLog)
    (configuration: WriterConfiguration)
    (runtime: IRuntime)
    (application: WebApplication)
    =
    let stopping = application.Lifetime.ApplicationStopping

    let observe probe absent budget =
        Readiness(probe, absent, budget, stopping, TimeProvider.System)

    let localBudget = TimeSpan.FromSeconds 2.

    let primary =
        observe
            runtime.Register
            ClaimGrind.Application.Contracts.ReadinessReason.RegisterUnavailable
            localBudget

    let recovery =
        observe
            runtime.Recovery
            ClaimGrind.Application.Contracts.ReadinessReason.WitnessUnavailable
            ClaimGrind.Application.Runtime.witnessObservationBudget

    let issuer = application.Services.GetRequiredService<IssuerMetadata>()

    let identity =
        Readiness.Checking(
            (fun token ->
                task {
                    let! result = issuer.GetFresh token
                    return Result.isOk result
                }),
            ClaimGrind.Application.Contracts.ReadinessReason.IdentityUnavailable,
            localBudget,
            stopping,
            TimeProvider.System
        )

    let started () =
        if runtime.Accepting then
            []
        else
            [ ClaimGrind.Application.Contracts.ReadinessReason.Stopping ]

    let reasons (observation: Readiness) = Option.toList observation.Reason

    // Identity is observed apart: sign-in needs it, but sessions and requests already admitted do not.
    let ready () =
        started () @ reasons primary @ reasons recovery |> List.distinct

    let reasonsFor =
        function
        | HealthTarget.Live
        | HealthTarget.Started -> started ()
        | HealthTarget.Ready -> ready ()
        | HealthTarget.Primary -> reasons primary
        | HealthTarget.Recovery -> reasons recovery
        | HealthTarget.Identity -> reasons identity

    application.Use(Func<HttpContext, RequestDelegate, Task>(HostRoutes.privateHealth reasonsFor))
    |> ignore

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(
            WriterTransport.requestFacts configuration.Binding.Origin
        )
    )
    |> ignore

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(fun context next ->
            HttpHeaders.register configuration.Binding.Origin context
            next.Invoke context)
    )
    |> ignore

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(
            RequestLog.middlewareWith
                RequestLog.Upstream.Front
                WriterTransport.forwardedRequestId
                log
        )
    )
    |> ignore

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(
            RouteSupport.handleFailures
                (RequestLog.reportRequestException log)
                application.Lifetime.ApplicationStopping
        )
    )
    |> ignore

    application.Use(Func<HttpContext, RequestDelegate, Task>(WriterTransport.exactTarget))
    |> ignore

    application.Lifetime.ApplicationStarted.Register(fun () ->
        for observation in [ primary; recovery; identity ] do
            Task.Run(Func<Task>(fun () -> observation.Run())) |> ignore

        Task.Run(
            Func<Task>(fun () ->
                ReadinessLog.run
                    (fun () -> primary.Observed && recovery.Observed)
                    ready
                    Console.Error
                    stopping)
        )
        |> ignore)
    |> ignore

    let snapshot dependency (observation: Readiness) =
        let reason, age = observation.Snapshot
        age |> Option.iter (WebMetrics.observationAge dependency)
        reason

    healthRoutes application (fun probe ->
        match probe.Target with
        | HealthTarget.Ready ->
            fun () ->
                snapshot "primary" primary |> ignore
                snapshot "recovery" recovery |> ignore
                snapshot "identity" identity |> ignore
                List.isEmpty (ready ())
        | _ -> fun () -> true)

    application.Use(Func<HttpContext, RequestDelegate, Task>(RateLimits.ingress))
    |> ignore

    application.Use(Func<HttpContext, RequestDelegate, Task>(ApiRoutes.ingress))
    |> ignore

    // Ahead of authentication, whose places belong to people.
    configuration.Oidc
    |> Option.iter (fun oidc ->
        let endpoint =
            new ProviderSignOutEndpoint(
                oidc,
                issuer,
                runtime.Sessions,
                (fun name -> runtime.ProviderSessionTag(oidc.Issuer, name)),
                TimeProvider.System
            )

        application.Lifetime.ApplicationStopped.Register(fun () ->
            (endpoint :> IDisposable).Dispose())
        |> ignore

        application.Use(Func<HttpContext, RequestDelegate, Task>(endpoint.Handle))
        |> ignore)

    RateLimits.authentication application
    application.UseRateLimiter() |> ignore
    application.UseAuthorization() |> ignore

    HostRoutes.mapApplication
        configuration
        runtime.InstallationId
        None
        ClaimGrind.Server.ApiRoutes.route
        (fun principal requester cancellation action ->
            runtime.WithActor(principal, requester, cancellation, action))
        application

    HostRoutes.mapMissing application

/// The front's pipeline: TLS ingress, public documents, and relay of everything else to the writer.
/// The services the front's pipeline reads.
let internal addFrontServices (files: PublicAssets.Inventory) (builder: WebApplicationBuilder) =
    builder.Services.AddSingleton files |> ignore
    builder.Services.AddSingleton<DynamicIngress>() |> ignore
    builder.Services.AddSingleton<ClientRequests>() |> ignore
    builder.Services.AddSingleton<RefusedBodies<string>>() |> ignore

let internal configureFrontRoutes
    (log: BoundedLog)
    (files: PublicAssets.Inventory)
    (configuration: FrontConfiguration)
    (writer: WriterTransport.Client)
    (application: WebApplication)
    =
    application.Use(
        Func<HttpContext, RequestDelegate, Task>(fun context next ->
            HttpHeaders.register configuration.Binding.Origin context
            next.Invoke context)
    )
    |> ignore

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(
            RequestLog.middlewareWith
                RequestLog.Upstream.Edge
                (RequestLog.edgeRequestId configuration.EdgeCredential)
                log
        )
    )
    |> ignore

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(
            RouteSupport.handleFailures
                (RequestLog.reportRequestException log)
                application.Lifetime.ApplicationStopping
        )
    )
    |> ignore

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(requireTrustedConnection configuration)
    )
    |> ignore

    let publicFiles = HostRoutes.publicAssets files application

    application.Use(Func<HttpContext, RequestDelegate, Task>(HostRoutes.publicDocument publicFiles))
    |> ignore

    for probe in HostPaths.health do
        if probe.Target = HealthTarget.Live then
            application.Use(
                Func<HttpContext, RequestDelegate, Task>(
                    HostRoutes.health probe.Route.Path true (fun () -> true)
                )
            )
            |> ignore

    application.Use(Func<HttpContext, RequestDelegate, Task>(RateLimits.ingress))
    |> ignore

    application.Use(Func<HttpContext, RequestDelegate, Task>(ApiRoutes.ingress))
    |> ignore

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(WriterTransport.relay writer files.Recovery)
    )
    |> ignore

    HostRoutes.mapDocuments publicFiles application

let private reportProblems problems =
    try
        use stream = StandardSinks.errors ()
        let line = Array.append (WebStartupDiagnostics.encode problems) [| 10uy |]
        stream.Write line

        if not Console.IsErrorRedirected then
            let guidance =
                problems
                |> List.map WebStartupDiagnostics.text
                |> String.concat Environment.NewLine

            stream.Write(System.Text.Encoding.UTF8.GetBytes(guidance + Environment.NewLine))

        stream.Flush()
    with _ ->
        ()

let private report reason = reportProblems [ reason ]

/// Preserve primary work failures and report bounded teardown independently.
let internal withShutdown work shutdown reportShutdown =
    task {
        let! primary =
            task {
                try
                    let! result = work ()
                    return Ok result
                with error ->
                    return
                        Error(System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture error)
            }

        let! outcome =
            task {
                try
                    return! shutdown ()
                with _ ->
                    return ShutdownOutcome.TeardownFailed
            }

        if outcome <> ShutdownOutcome.Drained then
            try
                reportShutdown outcome
            with _ ->
                ()

        match primary with
        | Ok result -> return result, outcome
        | Error error ->
            error.Throw()
            return Unchecked.defaultof<_>
    }

let private shutdownBudget = TimeSpan.FromSeconds 30.

let private runWriterAsync log (ct: CancellationToken) =
    task {
        let configuration, key, ledgerKey = Configuration.loadWriter ()

        use key = key
        // Before any storage is opened: the socket's directory is the writer's alone, and whatever an
        // earlier writer left at the socket path goes.
        WriterSocket.prepare configuration.Socket
        WriterSocket.prepareHealth configuration.HealthSocket

        // A front that runs as the writer's user can read the writer's keys; deployments keep them
        // apart, and this event makes a shared user visible.
        if configuration.Peer.User = WriterSocket.effectiveUser () then
            ClaimGrind.Application.Runtime.reportSecurityEvent
                ClaimGrind.Application.Contracts.SecurityEvent.PeerSharesWriterUser

        // Every accepted write is signed, so the signing key lives as long as the runtime.
        use ledgerKey = ledgerKey
        use _resources = Configuration.ownResources configuration

        let oidc = Option.get configuration.Oidc

        let! runtime =
            task {
                try
                    return! openRuntime configuration key ledgerKey ct
                finally
                    (key :> IDisposable).Dispose()
            }

        let stopped =
            TaskCompletionSource<int64>(TaskCreationOptions.RunContinuationsAsynchronously)

        let beginStop () =
            let now = System.Diagnostics.Stopwatch.GetTimestamp()
            runtime.BeginStop()
            stopped.TrySetResult now |> ignore

        let remaining started =
            max TimeSpan.Zero (shutdownBudget - System.Diagnostics.Stopwatch.GetElapsedTime started)

        use _stop = ct.Register(Action beginStop)

        let work () =
            task {
                try
                    ct.ThrowIfCancellationRequested()

                    let! auditor =
                        Runtime.openAuditor runtime configuration.AuditorConnectionString ct

                    use auditor =
                        match auditor with
                        | Ok auditor -> auditor
                        | Error reason ->
                            WebStartupDiagnostics.refuse (WebStartupProblem.RuntimeOpen reason)

                    let builder = configuredBuilder log configuration oidc runtime
                    configureWriterKestrel configuration builder

                    let audit =
                        new AuditService(
                            auditor.Check,
                            auditor.Startup,
                            auditor.LastFull,
                            (fun ct ->
                                task {
                                    match! runtime.Register ct with
                                    | None -> return false
                                    | Some ClaimGrind.Application.Contracts.ReadinessReason.RegisterPaused
                                    | Some ClaimGrind.Application.Contracts.ReadinessReason.RegisterDiverged ->
                                        return true
                                    | Some _ ->
                                        return
                                            raise (
                                                InvalidOperationException
                                                    "The register did not report its mode."
                                            )
                                }),
                            configuration.AuditAuthorityInterval,
                            configuration.AuditFullInterval,
                            TimeProvider.System,
                            Console.Error
                        )

                    do! audit.Startup ct
                    builder.Services.AddHostedService<AuditService>(fun _ -> audit) |> ignore

                    builder.Services.Configure<HostOptions>(fun (options: HostOptions) ->
                        options.ShutdownTimeout <- shutdownBudget)
                    |> ignore

                    let application = builder.Build()

                    use _hostStop =
                        application.Lifetime.ApplicationStopping.Register(Action beginStop)

                    configureWriterRoutes log configuration runtime application
                    do! application.StartAsync(ct)
                    // Group members may connect; the peer check then admits only the front's user.
                    File.SetUnixFileMode(
                        configuration.Socket,
                        UnixFileMode.UserRead
                        ||| UnixFileMode.UserWrite
                        ||| UnixFileMode.GroupRead
                        ||| UnixFileMode.GroupWrite
                    )

                    File.SetUnixFileMode(
                        configuration.HealthSocket,
                        UnixFileMode.UserRead ||| UnixFileMode.UserWrite
                    )

                    do! application.WaitForShutdownAsync(ct)
                    return ExitCode.value ExitCode.Success
                with
                | :? OperationCanceledException when ct.IsCancellationRequested ->
                    return ExitCode.value ExitCode.Success
                | error ->
                    // Keep the primary failure visible even if the drain watchdog wins.
                    RequestLog.reportException Console.Error error
                    return raise error
            }

        let reportShutdown =
            function
            | ShutdownOutcome.Drained -> ()
            | ShutdownOutcome.BoundExpired -> report WebStartupProblem.RuntimeDrainBoundExpired
            | ShutdownOutcome.TeardownFailed -> report WebStartupProblem.RuntimeTeardownFailed

        use watchdog = new CancellationTokenSource()

        let host =
            withShutdown
                work
                (fun () ->
                    beginStop ()
                    runtime.Shutdown(remaining stopped.Task.Result))
                reportShutdown

        let deadline =
            task {
                let! started = stopped.Task.WaitAsync(watchdog.Token)
                do! Task.Delay(remaining started, watchdog.Token)
            }

        let! completed = Task.WhenAny(host :> Task, deadline)

        if obj.ReferenceEquals(completed, host) || host.IsCompleted then
            watchdog.Cancel()
            let! result, shutdown = host

            return
                if shutdown = ShutdownOutcome.Drained then
                    result
                else
                    ExitCode.value ExitCode.Failed
        else
            reportShutdown ShutdownOutcome.BoundExpired
            return ExitCode.value ExitCode.Failed
    }

let private runFrontAsync log (ct: CancellationToken) =
    task {
        let configuration = Configuration.loadFront ()
        use _resources = Configuration.ownFrontResources configuration
        let assets = assetDirectory ()
        let files = PublicAssets.Inventory assets
        use writer = new WriterTransport.Client(configuration.Socket)

        let builder =
            WebApplication.CreateBuilder(WebApplicationOptions(WebRootPath = assets))

        builder.Logging.ClearProviders() |> ignore

        builder.Logging.AddProvider(
            new FrameworkExceptionLog(RequestLog.reportRequestException log)
        )
        |> ignore

        configureFrontKestrel configuration builder
        addFrontServices files builder

        builder.Services.Configure<HostOptions>(fun (options: HostOptions) ->
            options.ShutdownTimeout <- shutdownBudget)
        |> ignore

        let application = builder.Build()
        configureFrontRoutes log files configuration writer application

        Console.WriteLine(
            "ClaimGrind Web login URL: "
            + configuration.Binding.Origin.GetLeftPart(UriPartial.Authority)
        )

        try
            do! (application :> IHost).RunAsync(ct)
            return ExitCode.value ExitCode.Success
        with :? OperationCanceledException when ct.IsCancellationRequested ->
            return ExitCode.value ExitCode.Success
    }

let private hosted (run: CancellationToken -> Task<int>) =
    use _correlation = ClaimGrind.Application.Runtime.correlate (Guid.NewGuid())
    use lifetime = new ProcessLifetime()

    try
        run lifetime.Token |> _.GetAwaiter().GetResult()
    with :? OperationCanceledException when lifetime.Token.IsCancellationRequested ->
        ExitCode.value ExitCode.Success

/// Neither server process runs privileged: a compromise would otherwise own its container or host.
let internal refusePrivileged privileged =
    if privileged then
        WebStartupDiagnostics.refuse WebStartupProblem.PrivilegedProcess

/// `serve`: the internet-facing front. It holds no storage login, key or identity secret.
let serve () =
    refusePrivileged Environment.IsPrivilegedProcess
    use log = new BoundedLog(TimeProvider.System, Console.Error)
    hosted (runFrontAsync log)

/// `serve-writer`: storage, keys, sessions and identity, reachable only through the front.
let serveWriter () =
    refusePrivileged Environment.IsPrivilegedProcess
    use log = new BoundedLog(TimeProvider.System, Console.Error)
    use _diagnostics = StorageFailureLog.attach log
    use _securityEvents = SecurityEventLog.attach TimeProvider.System Console.Error
    hosted (runWriterAsync log)

let runCommand action =
    try
        action ()
    with
    | WebConfigurationException problems ->
        reportProblems problems
        ExitCode.value ExitCode.Configuration
    | WebStartupException reason ->
        report reason

        WebStartupDiagnostics.exitCode reason |> ExitCode.value
    | error ->
        RequestLog.reportException Console.Error error
        report WebStartupProblem.UnexpectedFailure
        ExitCode.value (WebStartupDiagnostics.exitCode WebStartupProblem.UnexpectedFailure)
