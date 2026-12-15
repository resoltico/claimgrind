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

let private openRuntime
    (configuration: WebConfiguration)
    (masterKey: MasterKey)
    (ct: CancellationToken)
    =
    task {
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

    application.Use(
        Func<HttpContext, RequestDelegate, Task>(
            RequestLog.middlewareWithEdge configuration.EdgeCredential Console.Error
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

    for probe in HostPaths.health do
        let readiness =
            match probe.Target with
            | HealthTarget.Live -> fun () -> true
            | HealthTarget.Ready ->
                fun () -> runtime.Accepting && primary.IsReady && recovery.IsReady
            | HealthTarget.Primary -> fun () -> snapshot probe.Name primary
            | HealthTarget.Recovery -> fun () -> snapshot probe.Name recovery
            | HealthTarget.Identity -> fun () -> snapshot probe.Name identity

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(
                HostRoutes.health probe.Route.Path (probe.Target = HealthTarget.Live) readiness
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

let private runAsync (ct: CancellationToken) =
    task {
        let configuration, key = Configuration.load ()

        use key = key
        use _resources = Configuration.ownResources configuration

        let oidc = Option.get configuration.Oidc

        let assets = assetDirectory ()
        let files = PublicAssets.Inventory assets

        let! runtime =
            task {
                try
                    return! openRuntime configuration key ct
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

let serve () =
    use _diagnostics = StorageFailureLog.attach Console.Error
    use _correlation = ClaimGrind.Application.Runtime.correlate (Guid.NewGuid())
    use lifetime = new ProcessLifetime()

    try
        runAsync lifetime.Token |> _.GetAwaiter().GetResult()
    with :? OperationCanceledException when lifetime.Token.IsCancellationRequested ->
        0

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
