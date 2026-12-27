module internal ClaimGrind.IntegrationTests.SessionHosts

open ClaimGrind.CommandLine

open ClaimGrind.TestSupport

open System
open System.IO
open System.Net
open System.Net.Http
open System.Security.Claims
open System.Threading.Tasks
open Expecto
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Server
open Microsoft.AspNetCore.Antiforgery
open Microsoft.Extensions.DependencyInjection
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.Logging

let private issue (context: HttpContext) =
    task {
        let principal =
            ClaimsPrincipal(ClaimsIdentity([ Claim("sub", "synthetic-human") ], "Cookies"))

        context.User <- principal
        do! context.SignInAsync("Cookies", principal)
        let protection = context.RequestServices.GetRequiredService<IAntiforgery>()
        let tokens = protection.GetAndStoreTokens context
        do! context.Response.WriteAsync(nonNull tokens.RequestToken)
    }
    :> Task

let private check (context: HttpContext) =
    task {
        try
            let protection = context.RequestServices.GetRequiredService<IAntiforgery>()
            do! protection.ValidateRequestAsync context
            context.Response.StatusCode <- 204
        with :? AntiforgeryValidationException ->
            context.Response.StatusCode <- 400
    }
    :> Task

let private routes (app: WebApplication) =
    app.MapGet("/issue", Func<HttpContext, Task>(issue)) |> ignore

    app.MapGet(
        "/state",
        Func<HttpContext, IResult>(fun context ->
            if context.User.Identity |> Option.ofObj |> Option.exists _.IsAuthenticated then
                Results.NoContent()
            else
                Results.Unauthorized())
    )
    |> ignore

    app.MapPost("/logout", Func<HttpContext, Task>(fun context -> context.SignOutAsync("Cookies")))
    |> ignore

    app.MapPost("/check", Func<HttpContext, Task>(check)) |> ignore


let private issued =
    System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal)

/// The cookie key of the newest session a test host created for a principal. Rows keep only digests.
let issuedKey principalKey = issued[principalKey]

type private RecordingStore(inner: ISessionStore) =
    interface ISessionStore with
        member _.StartFlow token = inner.StartFlow token

        member _.Create(principal, login, protect, expiry, idle, absolute, token) =
            task {
                let! changes =
                    inner.Create(principal, login, protect, expiry, idle, absolute, token)

                issued[PrincipalKey.naturalKey principal] <- changes.Value
                return changes
            }

        member _.Retrieve(key, idleFor, token) = inner.Retrieve(key, idleFor, token)

        member _.Renew(key, principal, protect, validate, token) =
            inner.Renew(key, principal, protect, validate, token)

        member _.EndFromProvider(signOut, token) =

            inner.EndFromProvider(signOut, token)


        member _.Remove(key, reason, token) = inner.Remove(key, reason, token)

let host directory (database: PostgresFixture.Database) extraRoutes =
    task {
        let builder = WebApplication.CreateBuilder()
        builder.Logging.ClearProviders() |> ignore
        builder.WebHost.UseTestServer() |> ignore

        SessionKeys.configure
            (SessionKeys.admit directory)
            (KeyRingSeal(database.Cipher.SealKeyRing, database.Cipher.OpenKeyRing))
            (Uri "https://issuer.example/")
            ClaimGrind.TestSupport.SyntheticMethod.accepted
            (TimeSpan.FromMinutes 30.)
            (RecordingStore(SessionStore(database.RuntimeSource, database.Installation)))
            SessionResults.providerSessionTag
            builder.Services

        AuthMiddleware.configure
            {
                Issuer = Uri "https://issuer.example/"
                TrustRoot = None
                ClientId = "synthetic-web"
                ClientSecret = "synthetic-secret"
                ApiAudience = "synthetic-api"
                CliClientId = "synthetic-cli"
                CliApprovalClientId = "synthetic-cli-approval"
                WebApprovalClientId = "synthetic-web-approval"
                WebApprovalClientSecret = "synthetic"
                AcceptedMethods = ClaimGrind.TestSupport.SyntheticMethod.accepted
                ServiceClientIds = Set.singleton "service"
            }
            (TimeSpan.FromHours 8.)
            builder.Services

        builder.Services.AddAntiforgery(fun options ->
            options.HeaderName <- "X-ClaimGrind-Antiforgery")
        |> ignore

        let app = builder.Build()
        app.UseAuthentication() |> ignore

        routes app
        extraRoutes app

        do! app.StartAsync()
        return app
    }

let request (client: HttpClient) (cookie: string) method path =
    task {
        use message = new HttpRequestMessage(method, "https://localhost" + path)
        message.Headers.Add("Cookie", cookie)
        use! response = client.SendAsync message
        return response.StatusCode
    }

let private verifyAntiforgery (client: HttpClient) (cookie: string) (token: string) =
    task {
        use message = new HttpRequestMessage(HttpMethod.Post, "https://localhost/check")
        message.Headers.Add("Cookie", cookie)
        message.Headers.Add("X-ClaimGrind-Antiforgery", token)
        use! response = client.SendAsync message

        Expect.equal
            response.StatusCode
            HttpStatusCode.NoContent
            "Antiforgery proof survives host replacement with the same key ring"
    }

let directory () =
    let temporary = Path.GetTempPath()

    let physical =
        if
            OperatingSystem.IsMacOS()
            && (temporary.StartsWith("/var/", StringComparison.Ordinal)
                || temporary.StartsWith("/tmp/", StringComparison.Ordinal))
        then
            "/private" + temporary
        else
            temporary

    let directory =
        Path.Combine(physical, "claimgrind-session-hosts-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory(
        directory,
        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
    )
    |> ignore

    directory

let run (database: PostgresFixture.Database) =
    task {
        let directory = directory ()

        try
            use! first = host directory database (fun _ -> ())
            use firstClient = first.GetTestClient()
            use! issued = firstClient.GetAsync "https://localhost/issue"
            issued.EnsureSuccessStatusCode() |> ignore

            let cookie =
                issued.Headers.GetValues("Set-Cookie")
                |> Seq.map (fun value -> value.Split(';')[0])
                |> String.concat "; "

            let! token = issued.Content.ReadAsStringAsync()
            use! second = host directory database (fun _ -> ())
            use secondClient = second.GetTestClient()
            let! shared = request secondClient cookie HttpMethod.Get "/state"

            Expect.equal
                shared
                HttpStatusCode.NoContent
                "Second Web host uses the shared committed session"

            let! rejected = request secondClient cookie HttpMethod.Post "/check"
            Expect.equal rejected HttpStatusCode.BadRequest "Missing antiforgery proof refuses"
            do! verifyAntiforgery secondClient cookie token
            do! first.StopAsync()
            use! restarted = host directory database (fun _ -> ())
            use restartedClient = restarted.GetTestClient()
            let! restored = request restartedClient cookie HttpMethod.Get "/state"

            Expect.equal
                restored
                HttpStatusCode.NoContent
                "Restart with the same key ring retains the database session"

            do! verifyAntiforgery restartedClient cookie token
            let! _ = request secondClient cookie HttpMethod.Post "/logout"
            let! removed = request restartedClient cookie HttpMethod.Get "/state"

            Expect.equal
                removed
                HttpStatusCode.Unauthorized
                "Logout on one Web host revokes another host's later retrieval"

            use! fresh = restartedClient.GetAsync "https://localhost/issue"

            let restoredCookie =
                fresh.Headers.GetValues("Set-Cookie")
                |> Seq.map (fun value -> value.Split(';')[0])
                |> String.concat "; "

            let exec arguments =
                task {
                    let! result = database.Container.ExecAsync arguments

                    Expect.equal
                        result.ExitCode
                        (Nullable 0L)
                        "Owned session backup/restore succeeds"
                }

            do! second.StopAsync()
            do! restarted.StopAsync()
            let cancellation = System.Threading.CancellationToken.None

            let! maintenance =
                MaintenanceChanges.change
                    database.AdminSource
                    database.MasterKey
                    (MaintenanceChange.Acquire(
                        0L,
                        System.Guid.Parse "10000000-0000-4000-8000-000000000099"
                    ))
                    cancellation

            Expect.isTrue
                maintenance.State.Active
                "Traffic is stopped and maintenance is active for restore admission"

            let! trusted =
                LedgerAdministration.head database.AdminSource database.MasterKey cancellation

            do!
                exec
                    [|
                        "pg_dump"
                        "-U"
                        "postgres"
                        "-d"
                        "postgres"
                        "-n"
                        "claimgrind"
                        "-f"
                        "/tmp/foundation-sessions.sql"
                    |]

            let! admitted =
                RestoreAdmission.admit
                    database.AdminSource
                    database.MasterKey
                    trusted
                    (MaintenanceHandle.create
                        1L
                        (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                     |> Option.get)
                    cancellation

            let admitted =
                admitted
                |> Result.defaultWith (fun failure -> failtestf "Restore admission: %A" failure)

            Expect.equal admitted.InvalidatedSessions 1L "Admission invalidates the one new session"
            use! admittedHost = host directory database (fun _ -> ())
            use admittedClient = admittedHost.GetTestClient()
            let! invalidated = request admittedClient restoredCookie HttpMethod.Get "/state"

            Expect.equal
                invalidated
                HttpStatusCode.Unauthorized
                "Admission rejects an existing cookie"

            do! admittedHost.StopAsync()

            use! owner = database.OwnerSource.OpenConnectionAsync()

            let! _ =
                DatabaseSession.execute
                    owner
                    "DROP SCHEMA claimgrind CASCADE"
                    [||]
                    System.Threading.CancellationToken.None

            do!
                exec
                    [|
                        "psql"
                        "-U"
                        "postgres"
                        "-d"
                        "postgres"
                        "-v"
                        "ON_ERROR_STOP=1"
                        "-f"
                        "/tmp/foundation-sessions.sql"
                    |]

            // Deliberately exercise the omitted-admission failure in this isolated fixture only.
            use! unsafeRestoredHost = host directory database (fun _ -> ())
            use unsafeRestoredClient = unsafeRestoredHost.GetTestClient()

            let! resurrected =
                request unsafeRestoredClient restoredCookie HttpMethod.Get "/state"

            Expect.equal
                resurrected
                HttpStatusCode.NoContent
                "Negative control: restoring the backup resurrects a session without admission"

            do! unsafeRestoredHost.StopAsync()

            let! restoredAdmission =
                RestoreAdmission.admit
                    database.AdminSource
                    database.MasterKey
                    trusted
                    (MaintenanceHandle.create
                        1L
                        (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                     |> Option.get)
                    cancellation

            let restoredAdmission =
                restoredAdmission
                |> Result.defaultWith (fun failure -> failtestf "Restored admission: %A" failure)

            Expect.equal
                restoredAdmission.InvalidatedSessions
                1L
                "The restored session is invalidated atomically"

            use! restoredHost = host directory database (fun _ -> ())
            use restoredClient = restoredHost.GetTestClient()
            let! refusedRestore = request restoredClient restoredCookie HttpMethod.Get "/state"

            Expect.equal
                refusedRestore
                HttpStatusCode.Unauthorized
                "The pre-restore cookie cannot authenticate after checkpoint admission"

        finally
            Directory.Delete(directory, true)
    }
