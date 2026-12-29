module ClaimGrind.ServerTests.OidcStartupCancellationTests

open System
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Server

type private BlockedMetadata() =
    inherit HttpMessageHandler()

    let entered =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let complete =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable calls = 0

    member _.Entered = entered.Task
    member _.Release() = complete.TrySetResult() |> ignore
    member _.Calls = Volatile.Read(&calls)

    override _.SendAsync(_, ct) =
        task {
            Interlocked.Increment(&calls) |> ignore
            entered.TrySetResult() |> ignore
            do! complete.Task.WaitAsync ct
            return new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
        }

let private cancelsBlockedStartup () =
    use handler = new BlockedMetadata()
    use client = new HttpClient(handler, Timeout = TimeSpan.FromSeconds 10.)
    use stop = new CancellationTokenSource()

    let configuration =
        {
            Issuer = Uri("https://issuer.example.test")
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

    use issuer = new IssuerMetadata(configuration, client, TimeProvider.System)
    let pending = issuer.Get stop.Token
    handler.Entered.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()
    let observer = issuer.Get CancellationToken.None
    stop.Cancel()

    let cancelled =
        try
            pending.GetAwaiter().GetResult() |> ignore
            false
        with :? OperationCanceledException ->
            true

    Expect.isTrue cancelled "Cancellation applies to the first observer"

    Expect.isFalse observer.IsCompleted "The shared request remains active for the other observer"
    Expect.equal handler.Calls 1 "Concurrent observers make one discovery request"
    handler.Release()

    let result = observer.WaitAsync(TimeSpan.FromSeconds 2.).GetAwaiter().GetResult()

    Expect.equal
        (Result.map ignore result)
        (Error OidcDependencyFailure.Unavailable)
        "The second observer sees the issuer's actual failure"

[<Tests>]
let tests =
    testCase
        "cancelling the first OIDC observer preserves a shared discovery attempt"
        cancelsBlockedStartup
