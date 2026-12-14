module ClaimGrind.Server.HostProgram

open ClaimGrind.Server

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

let private output (bytes: byte array) =
    try
        use stream = StandardSinks.output ()
        stream.Write bytes
        stream.Flush()
    with _ ->
        WebStartupDiagnostics.refuse WebStartupProblem.OutputDeliveryFailed

let private text value =
    System.Text.Encoding.UTF8.GetBytes(value + Environment.NewLine) |> output

let private help () =
    [
        "claimgrind-server serve "
        + BuildIdentity.current.Version
        + " — HTTPS human interface"
        "  claimgrind-server serve           Start the configured HTTPS host"
        "  claimgrind-server serve --help    Show this configuration-free help"
        "  claimgrind-server serve --version  Show the compiled product version"
        "  claimgrind-server version --json  Show compiled release identity as JSON"
        "  claimgrind-server probe live      Probe this configured listener without opening a runtime"
        "  claimgrind-server probe ready     Probe fresh primary and witness observations"
        "  claimgrind-server probe recovery  Probe independent recovery admission"
        "Required settings (credentials are private file paths):"
        yield!
            WebSettings.required
            |> List.map (fun setting -> "  " + WebSettings.token setting)
        $"HTTP JSON requests have a fixed {Limits.MaximumRequestBytes}-byte limit (including upload manifests)."
        "Optional settings:"
        yield!
            WebSettings.optional
            |> List.map (fun setting -> "  " + WebSettings.token setting)
    ]
    |> String.concat Environment.NewLine
    |> text

let private assetDirectory () =
    let published = Path.Combine(AppContext.BaseDirectory, "wwwroot")
    let index = Path.Combine(published, "index.html")

    if Directory.Exists(published) && File.Exists(index) then
        published
    else
        WebStartupDiagnostics.refuse WebStartupProblem.AssetsMissing

let private writeHostFailure context reason =
    task {
        HttpHeaders.noStore context
        do! (RouteSupport.hostFailure context reason).ExecuteAsync(context)
    }

let private configureKestrel (configuration: WebConfiguration) (builder: WebApplicationBuilder) =
    builder.WebHost.ConfigureKestrel(fun options ->
        options.AddServerHeader <- false
        options.Limits.MaxRequestBodySize <- int64 Limits.MaximumRequestBytes

        options.Listen(
            configuration.Binding.ListenAddress,
            configuration.Binding.ListenPort,
            fun listen ->
                listen.UseHttps(
                    configuration.Certificate.Leaf,
                    fun https -> https.ServerCertificateChain <- configuration.Certificate.Chain
                )
                |> ignore
        ))
    |> ignore

let private configureAntiforgery directory issuer idle sessions (services: IServiceCollection) =
    SessionKeys.configure directory issuer idle sessions services

    services.AddAntiforgery(fun options ->
        options.HeaderName <- RequestGate.antiforgeryHeader
        options.SuppressReadingTokenFromFormBody <- true
        options.Cookie.Name <- "__Host-ClaimGrindAntiforgery"
        options.Cookie.HttpOnly <- true
        options.Cookie.IsEssential <- true
        options.Cookie.Path <- "/"
        options.Cookie.SecurePolicy <- CookieSecurePolicy.Always
        options.Cookie.SameSite <- SameSiteMode.Strict)
    |> ignore

let private requireTrustedConnection
    (configuration: WebConfiguration)
    (context: HttpContext)
    (next: RequestDelegate)
    : Task =
    (task {
        if RequestGate.trustedConnection configuration.Binding context then
            do! next.Invoke(context)
        else
            do! writeHostFailure context HostFailureReason.ConnectionRejected
    }
    :> Task)

let private openRuntime (configuration: WebConfiguration) (ct: CancellationToken) =
    task {
        use masterKey =
            MasterKeyFile.read configuration.DataKeyFile
            |> Option.defaultWith (fun () ->
                WebStartupDiagnostics.refuse WebStartupProblem.DataKeyFileInvalid)

        let! opened =
            Runtime.openWitnessedConnection
                configuration.ConnectionString
                configuration.WitnessConnectionString
                masterKey
                ct

        match opened with
        | Ok value -> return value
        | Error RuntimeOpenFault.Cancelled when ct.IsCancellationRequested ->
            return raise (OperationCanceledException(ct))
        | Error reason -> return WebStartupDiagnostics.refuse (WebStartupProblem.RuntimeOpen reason)
    }

let internal configuredBuilder
    assets
    (configuration: WebConfiguration)
    (oidc: OidcConfiguration)
    (runtime: IRuntime)
    =
    let builder =
        WebApplication.CreateBuilder(WebApplicationOptions(WebRootPath = assets))

    builder.Logging.ClearProviders() |> ignore
    builder.Logging.AddProvider(new FrameworkExceptionLog(Console.Error)) |> ignore
    configureKestrel configuration builder

    configureAntiforgery
        configuration.KeyRingDirectory
        oidc.Issuer
        configuration.SessionIdle
        runtime.Sessions
        builder.Services

    AuthMiddleware.configure oidc configuration.SessionAbsolute builder.Services

    RateLimits.configure configuration.RequestGate builder.Services
    MetricExport.configure builder.Services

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

let private configureRoutes
    (files: PublicAssets.Inventory)
    (configuration: WebConfiguration)
    (runtime: IRuntime)
    (application: WebApplication)
    =
    application.Use(
        Func<HttpContext, RequestDelegate, Task>(fun context next ->
            HttpHeaders.register configuration.Binding.Origin context
            next.Invoke context)
    )
    |> ignore

    let edgeCredential = RequestLog.loadEdgeCredential ()

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(
            RequestLog.middlewareWithEdge edgeCredential Console.Error
        )
    )
    |> ignore

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(
            RouteSupport.handleFailures Console.Error application.Lifetime.ApplicationStopping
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

    let stopping = application.Lifetime.ApplicationStopping

    let observe probe =
        Readiness(probe, stopping, TimeProvider.System)

    let primary = observe runtime.Ready
    let recovery = observe runtime.RecoveryReady
    let issuer = application.Services.GetRequiredService<IssuerMetadata>()

    let identity =
        observe (fun token ->
            task {
                let! result = issuer.GetFresh token
                return Result.isOk result
            })

    application.Lifetime.ApplicationStarted.Register(fun () ->
        for observation in [ primary; recovery; identity ] do
            Task.Run(Func<Task>(fun () -> observation.Run())) |> ignore)
    |> ignore

    let snapshot dependency (observation: Readiness) =
        let ready, age = observation.Snapshot
        age |> Option.iter (WebMetrics.observationAge dependency)
        ready

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(
            HostRoutes.health (fun () -> runtime.Accepting && primary.IsReady && recovery.IsReady)
        )
    )
    |> ignore

    for dependency, path, observation in
        [
            "primary", "/health/primary", primary
            "witness", "/health/recovery", recovery
            "identity", "/health/identity", identity
        ] do
        application.Use(
            Func<HttpContext, RequestDelegate, Task>(
                HostRoutes.componentHealth path (fun () -> snapshot dependency observation)
            )
        )
        |> ignore

    application.Use(Func<HttpContext, RequestDelegate, Task>(RateLimits.ingress))
    |> ignore

    application.Use(Func<HttpContext, RequestDelegate, Task>(ApiRoutes.ingress))
    |> ignore

    RateLimits.authentication application
    application.UseRateLimiter() |> ignore
    application.UseAuthorization() |> ignore

    HostRoutes.map
        publicFiles
        configuration
        runtime.InstallationId
        None
        ClaimGrind.Server.ApiRoutes.route
        (fun principal cancellation action -> runtime.WithActor(principal, cancellation, action))
        application


let private report reason =
    try
        use stream = StandardSinks.errors ()
        let line = Array.append (WebStartupDiagnostics.encode reason) [| 10uy |]
        stream.Write line
        stream.Flush()
    with _ ->
        ()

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

let private runAsync (ct: CancellationToken) =
    task {
        let configuration = Configuration.load ()

        use _certificates = Configuration.ownCertificates configuration

        let oidc =
            configuration.Oidc
            |> Option.defaultWith (fun () ->
                WebStartupDiagnostics.refuse WebStartupProblem.OidcConfigurationInvalid)

        let assets = assetDirectory ()
        let files = PublicAssets.Inventory assets

        let! runtime = openRuntime configuration ct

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
                    let builder = configuredBuilder assets configuration oidc runtime
                    builder.Services.AddSingleton files |> ignore

                    builder.Services.Configure<HostOptions>(fun (options: HostOptions) ->
                        options.ShutdownTimeout <- shutdownBudget)
                    |> ignore

                    let application = builder.Build()

                    use _hostStop =
                        application.Lifetime.ApplicationStopping.Register(Action beginStop)

                    configureRoutes files configuration runtime application

                    Console.WriteLine(
                        "ClaimGrind Web login URL: "
                        + configuration.Binding.Origin.GetLeftPart(UriPartial.Authority)
                    )

                    do! (application :> IHost).RunAsync(ct)
                    return 0
                with
                | :? OperationCanceledException when ct.IsCancellationRequested -> return 0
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
            return if shutdown = ShutdownOutcome.Drained then result else 3
        else
            reportShutdown ShutdownOutcome.BoundExpired
            return 3
    }

let private run () =
    use _diagnostics = StorageFailureLog.attach Console.Error
    use _correlation = ClaimGrind.Application.Runtime.correlate (Guid.NewGuid())
    use lifetime = new ProcessLifetime()

    try
        runAsync lifetime.Token |> _.GetAwaiter().GetResult()
    with :? OperationCanceledException when lifetime.Token.IsCancellationRequested ->
        0

let private dispatch arguments =
    match arguments |> Array.toList with
    | [] -> run ()
    | [ "validate-browser-assets"; directory ] ->
        PublicAssets.Inventory directory |> ignore
        0
    | [ "probe"; "live" ] -> WebProbe.run "/health/live" |> _.GetAwaiter().GetResult()
    | [ "probe"; "ready" ] -> WebProbe.run "/health/ready" |> _.GetAwaiter().GetResult()
    | [ "probe"; "recovery" ] -> WebProbe.run "/health/recovery" |> _.GetAwaiter().GetResult()
    | [ "probe"; "primary" ] -> WebProbe.run "/health/primary" |> _.GetAwaiter().GetResult()
    | [ "probe"; "identity" ] -> WebProbe.run "/health/identity" |> _.GetAwaiter().GetResult()
    | [ "help" ]
    | [ "--help" ] ->
        help ()
        0
    | [ "version" ]
    | [ "--version" ] ->
        text BuildIdentity.current.Version
        0
    | _ -> WebStartupDiagnostics.refuse WebStartupProblem.UnsupportedInvocation

let main arguments =
    try
        dispatch arguments
    with
    | WebStartupException reason ->
        report reason

        match reason with
        | WebStartupProblem.UnsupportedInvocation -> 64
        | _ -> 3
    | error ->
        RequestLog.reportException Console.Error error
        report WebStartupProblem.UnexpectedFailure
        70
