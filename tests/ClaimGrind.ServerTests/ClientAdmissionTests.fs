module ClaimGrind.ServerTests.ClientAdmissionTests

open System
open System.Collections.Concurrent
open System.Net
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open ClaimGrind.Server

let private limits loginPermits =
    {
        CorePermitLimit = 1
        CoreQueueLimit = 0
        LoginPermitLimit = loginPermits
    }

let private partitions () =
    let partition (text: string) =
        ClientAddress.partition (IPAddress.Parse text)

    Expect.equal (partition "192.0.2.1") "192.0.2.1" "An IPv4 client is its own address"

    Expect.equal
        (partition "::ffff:192.0.2.1")
        "192.0.2.1"
        "An IPv4 client reached over IPv6 is the same client"

    Expect.equal
        (partition "2001:db8:1:2::5")
        (partition "2001:db8:1:2:ffff:ffff:ffff:9")
        "One IPv6 /64 is one client"

    Expect.notEqual
        (partition "2001:db8:1:2::5")
        (partition "2001:db8:1:3::5")
        "Another IPv6 /64 is another client"

    Expect.notEqual (partition "192.0.2.1") (partition "192.0.2.2") "Each IPv4 address is its own"
    Expect.equal (ClientAddress.partition null) "none" "A request without an address is counted"

/// Sends a request from a client address through the in-memory server.
let private send (server: TestServer) (client: string) path =
    server.SendAsync(fun context ->
        context.Connection.RemoteIpAddress <- IPAddress.Parse client
        context.Request.Method <- HttpMethods.Get
        context.Request.Path <- PathString path)

/// One host opening more requests than ingress admits, each held open as a slow body would hold
/// it, takes only its own share: another client is still served.
let private oneHostCannotHoldIngress () =
    task {
        let builder = WebApplication.CreateBuilder()
        builder.WebHost.UseTestServer() |> ignore
        RateLimits.configure (limits 60) builder.Services
        use application = builder.Build()

        let release =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let entered = ConcurrentQueue<string>()

        application.Use(Func<HttpContext, RequestDelegate, Task>(RateLimits.ingress))
        |> ignore

        application.Run(
            RequestDelegate(fun context ->
                task {
                    entered.Enqueue(string context.Connection.RemoteIpAddress)

                    do! release.Task
                    context.Response.StatusCode <- StatusCodes.Status200OK
                }
                :> Task)
        )

        do! application.StartAsync()

        try
            let server = application.GetTestServer()
            let attacker = "192.0.2.66"
            let attempts = AdmissionPolicy.ingress + 44

            let attack =
                [ for _ in 1..attempts -> send server attacker "/api/operation.execute" ]

            let refusedCount = attempts - AdmissionPolicy.perClient
            let deadline = Diagnostics.Stopwatch.StartNew()

            while (attack |> List.filter _.IsCompleted |> List.length) < refusedCount
                  && deadline.Elapsed < TimeSpan.FromSeconds 10. do
                do! Task.Delay 20

            let refused = attack |> List.filter _.IsCompleted

            Expect.equal
                refused.Length
                refusedCount
                "The attacking host holds exactly its share and nothing more"

            for response in refused do
                Expect.equal
                    response.Result.Response.StatusCode
                    StatusCodes.Status429TooManyRequests
                    "Requests beyond the host's share are refused at once as busy"

            let legitimate = send server "198.51.100.7" "/api/session"
            let deadline = Diagnostics.Stopwatch.StartNew()

            while not (Seq.contains "198.51.100.7" entered)
                  && deadline.Elapsed < TimeSpan.FromSeconds 5. do
                do! Task.Delay 20

            Expect.contains
                entered
                "198.51.100.7"
                "Another client is served while the attacking host holds its share"

            release.SetResult()
            let! answer = legitimate

            Expect.equal
                answer.Response.StatusCode
                StatusCodes.Status200OK
                "The other client is answered"

            let! _ = Task.WhenAll attack

            Expect.equal
                (application.Services.GetService(typeof<ClientRequests>) |> nonNull
                :?> ClientRequests)
                    .Clients
                0
                "Every slot is returned"
        finally
            release.TrySetResult() |> ignore
            application.StopAsync().GetAwaiter().GetResult()
    }

/// One client spending its sign-in budget does not spend another's.
let private signInBudgetPerClient () =
    task {
        let builder = WebApplication.CreateBuilder()
        builder.WebHost.UseTestServer() |> ignore
        RateLimits.configure (limits 1) builder.Services
        use application = builder.Build()
        application.UseRateLimiter() |> ignore

        application
            .MapGet(HostPaths.login.Path, Func<string>(fun () -> "login admitted"))
            .RequireRateLimiting("login")
        |> ignore

        do! application.StartAsync()

        try
            let server = application.GetTestServer()
            let! first = send server "192.0.2.66" HostPaths.login.Path
            let! second = send server "192.0.2.66" HostPaths.login.Path
            let! other = send server "198.51.100.7" HostPaths.login.Path
            Expect.equal first.Response.StatusCode 200 "A client's first sign-in is admitted"
            Expect.equal second.Response.StatusCode 429 "The same client's budget is spent"
            Expect.equal other.Response.StatusCode 200 "Another client keeps its own budget"
        finally
            application.StopAsync().GetAwaiter().GetResult()
    }

[<Tests>]
let tests =
    testList
        "client admission"
        [
            testCase "requests are counted per IPv4 address and IPv6 /64" partitions
            testCaseAsync
                "one host cannot hold every ingress slot"
                (async { do! oneHostCannotHoldIngress () |> Async.AwaitTask })
            testCaseAsync
                "each client has its own sign-in budget"
                (async { do! signInBudgetPerClient () |> Async.AwaitTask })
        ]
