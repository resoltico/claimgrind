module internal ClaimGrind.ServerTests.OidcHostFixture

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport

open System
open System.IO
open System.Net
open System.Net.Http
open System.Security.Cryptography.X509Certificates
open System.Threading.Tasks
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.OpenIdConnect
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection.Extensions
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open ClaimGrind.Server
open ClaimGrind.TestSupport.TestServerFixture

let private configure
    configuration
    root
    (idToken: string option ref)
    (sessions: ISessionStore option)
    (builder: WebApplicationBuilder)
    =
    builder.Logging.ClearProviders() |> ignore
    builder.WebHost.UseTestServer() |> ignore

    builder.Services.AddDataProtection() |> ignore

    builder.Services.AddSingleton(
        ClaimGrind.Server.PrincipalTagger(fun principal ->
            "tag-" + (PrincipalKey.naturalKey principal).Substring(0, 16))
    )
    |> ignore

    builder.Services.Replace(
        ServiceDescriptor.Singleton<IDataProtectionProvider>(EphemeralDataProtectionProvider())
    )
    |> ignore

    AuthMiddleware.configureSyntheticLoopback
        configuration
        root
        (fun token -> idToken.Value <- Some token)
        (TimeSpan.FromHours 8.)
        builder.Services

    builder.Services.Configure<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>(
        AuthMiddleware.BearerScheme,
        fun (options: Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions) ->
            options.Events.OnAuthenticationFailed <-
                Func<Microsoft.AspNetCore.Authentication.JwtBearer.AuthenticationFailedContext, Task>
                    (fun context ->
                        printfn "Synthetic JWT failure type: %s" (context.Exception.GetType().Name)
                        Task.CompletedTask)
    )
    |> ignore

    sessions
    |> Option.iter (fun storage ->
        builder.Services
            .AddOptions<Cookies.CookieAuthenticationOptions>(
                Cookies.CookieAuthenticationDefaults.AuthenticationScheme
            )
            .Configure<IDataProtectionProvider>(fun options protection ->
                options.SessionStore <-
                    OidcTicketStore(
                        configuration.Issuer,
                        configuration.AcceptedMethods,
                        TimeSpan.FromMinutes 30.,
                        TimeSpan.FromHours 8.,
                        storage,
                        SessionResults.providerSessionTag,
                        protection,
                        ignore
                    ))
        |> ignore)

    builder.Services.AddAuthorization() |> ignore

    builder.Services.AddAntiforgery(fun options -> options.HeaderName <- "X-ClaimGrind-Antiforgery")
    |> ignore

    RateLimits.configure limits builder.Services

let private authenticationRoutes (application: WebApplication) configuration =
    application.MapGet(
        "/auth/state",
        Func<HttpContext, IResult>(fun context ->
            if context.User.Identity |> Option.ofObj |> Option.exists _.IsAuthenticated then
                Results.NoContent()
            else
                Results.Unauthorized())
    )
    |> ignore

    application.MapGet(
        "/auth/bearer",
        Func<HttpContext, Task<IResult>>(fun context ->
            task {
                match! RequestGate.bearerActor configuration context with
                | Ok _ -> return Results.NoContent()
                | Error _ -> return Results.Unauthorized()
            })
    )
    |> ignore

type Host
    (
        configuration: OidcConfiguration,
        root: X509Certificate2,
        forActor,
        stage: string -> unit,
        ?handlers: ActorEndpoint -> ClaimGrind.Server.Route,
        ?installation: Guid,
        ?sessions: ISessionStore
    ) =
    let assets = Directory.CreateTempSubdirectory("claimgrind-oidc-host-").FullName
    do TestServerFixture.publishedInventory assets []
    let files = PublicAssets.Inventory assets

    let builder =
        stage "host builder"
        WebApplication.CreateBuilder(WebApplicationOptions(WebRootPath = assets))

    let idToken = ref None
    let sink = new StringWriter()

    do
        stage "host services"
        configure configuration root idToken sessions builder
        builder.Services.AddSingleton files |> ignore

    let application =
        stage "host build"
        builder.Build()

    do
        application.Use(
            Func<HttpContext, RequestDelegate, Task>(fun context next ->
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

        application.Use(Func<HttpContext, RequestDelegate, Task>(ApiRoutes.ingress))
        |> ignore

        HostRoutes.publicAssets files application |> ignore

        application.Use(Func<HttpContext, RequestDelegate, Task>(HostRoutes.publicDocument files))
        |> ignore

        RateLimits.authentication application
        application.UseRateLimiter() |> ignore
        application.UseAuthorization() |> ignore

        let web =
            { TestServerFixture.configuration with
                Oidc = Some configuration
                Digest = None
            }

        stage "host routes"

        HostRoutes.mapApplication
            web
            (defaultArg installation HandlerStub.operationId)
            None
            (defaultArg handlers ClaimGrind.Server.ApiRoutes.route)
            (fun principal _ _ action ->
                task { let! value = action (forActor principal) in return Ok value })
            application

        HostRoutes.mapDocuments files application
        authenticationRoutes application configuration
        stage "host start"
        application.StartAsync().GetAwaiter().GetResult()

    let client = application.GetTestClient()
    do client.BaseAddress <- origin
    member _.Client = client
    member _.IdToken = idToken.Value

    interface IDisposable with
        member _.Dispose() =
            client.Dispose()
            application.StopAsync().GetAwaiter().GetResult()
            application.DisposeAsync().AsTask().GetAwaiter().GetResult()
            sink.Dispose()
            Directory.Delete(assets, true)
