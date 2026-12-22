module ClaimGrind.ServerTests.ReadinessTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Server
open ClaimGrind.Application.Contracts
open Microsoft.AspNetCore.Http

let private response ready path =
    task {
        let context = DefaultHttpContext()
        context.Request.Method <- "GET"
        context.Request.Path <- PathString path
        let route = HostPaths.health |> List.find (fun route -> route.Route.Path = path)
        let live = route.Target = HealthTarget.Live

        do!
            HostRoutes.health
                route.Route.Path
                live
                (fun () -> live || ready ())
                context
                (RequestDelegate(fun _ -> Task.CompletedTask))

        return context.Response.StatusCode
    }

type private Clock() =
    inherit TimeProvider()
    let mutable timestamp = 0L
    override _.TimestampFrequency = 1000L
    override _.GetTimestamp() = timestamp
    member _.Advance milliseconds = timestamp <- timestamp + milliseconds

let private overdueRefresh () =
    task {
        let clock = Clock()

        let pending =
            TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

        let mutable calls = 0

        let observation =
            Readiness.Checking(
                (fun _ ->
                    calls <- calls + 1
                    if calls = 2 then pending.Task else Task.FromResult true),
                ReadinessReason.RegisterUnavailable,
                TimeSpan.FromSeconds 2.,
                CancellationToken.None,
                clock
            )

        do! observation.Observe()
        Expect.isTrue observation.IsReady "Initial success establishes a green snapshot"
        let refresh = observation.Observe()
        clock.Advance 1999L
        Expect.isTrue observation.IsReady "An in-budget observation preserves the fresh success"
        clock.Advance 1L

        Expect.isFalse
            observation.IsReady
            "A hung observation expires before the previous success ages out"

        do! observation.Observe()
        Expect.equal calls 2 "The expired provider retains its reservation"
        pending.SetResult true
        do! refresh
        Expect.isFalse observation.IsReady "The expired success cannot restore readiness"
        do! observation.Observe()
        Expect.isTrue observation.IsReady "A fresh provider can recover after cleanup"
    }

[<Tests>]
let tests =
    testList
        "bounded readiness"
        [
            testCaseTask
                "overdue observation invalidates a still-fresh previous success"
                overdueRefresh
            testCaseAsync
                "expired observation holds ownership without blocking HTTP and late success stays red"
                (async {
                    let completion =
                        TaskCompletionSource<bool>(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        )

                    let cancellation =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let mutable calls = 0

                    let readiness =
                        Readiness.Checking(
                            (fun token ->
                                calls <- calls + 1

                                if calls = 1 then
                                    token.Register(fun () -> cancellation.TrySetResult() |> ignore)
                                    |> ignore

                                    completion.Task
                                else
                                    Task.FromResult true),
                            ReadinessReason.RegisterUnavailable,
                            TimeSpan.FromSeconds 2.,
                            CancellationToken.None,
                            TimeProvider.System
                        )

                    let observe = readiness.Observe()
                    do! cancellation.Task.WaitAsync(TimeSpan.FromSeconds 5.) |> Async.AwaitTask
                    do! readiness.Observe() |> Async.AwaitTask
                    Expect.equal calls 1 "An expired provider still owns observation capacity"

                    let! ready =
                        (response (fun () -> readiness.IsReady) "/health/ready")
                            .WaitAsync(TimeSpan.FromMilliseconds 300.)
                        |> Async.AwaitTask

                    let! live =
                        response (fun () -> readiness.IsReady) "/health/live" |> Async.AwaitTask

                    Expect.equal
                        ready
                        503
                        "The snapshot answers even while provider work is still active"

                    Expect.equal live 200 "Liveness is independent"
                    completion.SetResult true
                    do! observe |> Async.AwaitTask

                    Expect.isFalse
                        readiness.IsReady
                        "Late success does not make the expired observation green"

                    do! readiness.Observe() |> Async.AwaitTask

                    Expect.isTrue
                        readiness.IsReady
                        "A new successful observation restores readiness"
                })
            testCaseAsync
                "an error and process shutdown independently withhold a positive snapshot"
                (async {
                    use stopping = new CancellationTokenSource()
                    let mutable available = true
                    let mutable calls = 0

                    let readiness =
                        Readiness.Checking(
                            (fun _ ->
                                calls <- calls + 1

                                if available then
                                    Task.FromResult true
                                else
                                    Task.FromException<bool>(InvalidOperationException())),
                            ReadinessReason.RegisterUnavailable,
                            TimeSpan.FromSeconds 2.,
                            stopping.Token,
                            TimeProvider.System
                        )

                    Expect.isFalse readiness.IsReady "A new component has no positive evidence"
                    do! readiness.Observe() |> Async.AwaitTask
                    Expect.isTrue readiness.IsReady "Successful observation is fresh"
                    available <- false
                    do! readiness.Observe() |> Async.AwaitTask
                    Expect.isFalse readiness.IsReady "Failure replaces a prior success"
                    available <- true
                    do! readiness.Observe() |> Async.AwaitTask
                    stopping.Cancel()

                    Expect.isFalse
                        readiness.IsReady
                        "Shutdown invalidates a prior success immediately"

                    do! readiness.Observe() |> Async.AwaitTask
                    Expect.equal calls 3 "Stopped components start no new provider work"
                })
            testCaseAsync
                "an observed reason is reported while fresh and the absent reason after"
                (async {
                    let clock = Clock()
                    let mutable reason = Some ReadinessReason.RegisterPaused

                    let readiness =
                        Readiness(
                            (fun _ -> Task.FromResult reason),
                            ReadinessReason.RegisterUnavailable,
                            TimeSpan.FromSeconds 2.,
                            CancellationToken.None,
                            clock
                        )

                    Expect.equal
                        readiness.Reason
                        (Some ReadinessReason.RegisterUnavailable)
                        "Nothing observed yet names the absent dependency"

                    do! readiness.Observe() |> Async.AwaitTask

                    Expect.equal
                        readiness.Reason
                        (Some ReadinessReason.RegisterPaused)
                        "An answered probe reports its own reason"

                    reason <- None
                    do! readiness.Observe() |> Async.AwaitTask
                    Expect.equal readiness.Reason None "A clear answer is ready"
                    clock.Advance 6001L

                    Expect.equal
                        readiness.Reason
                        (Some ReadinessReason.RegisterUnavailable)
                        "A stale answer names the absent dependency"
                })
            testCaseAsync
                "the private health route answers only on a health connection, with every reason"
                (async {
                    let reasons =
                        function
                        | HealthTarget.Ready ->
                            [ ReadinessReason.RegisterPaused; ReadinessReason.WitnessUnavailable ]
                        | _ -> []

                    let call marked path =
                        task {
                            let context = DefaultHttpContext()
                            context.Request.Method <- "GET"
                            context.Request.Path <- PathString path
                            context.Response.Body <- new IO.MemoryStream()

                            if marked then
                                let items = Collections.Generic.Dictionary<obj, objnull>()
                                items.Add(HealthConnection.key :> obj, true :> objnull)

                                context.Features.Set<
                                    Microsoft.AspNetCore.Connections.Features.IConnectionItemsFeature
                                 >(
                                    { new Microsoft.AspNetCore.Connections.Features.IConnectionItemsFeature with
                                        member _.Items
                                            with get () = items
                                            and set _ = ()
                                    }
                                )

                            let mutable passed = false

                            do!
                                HostRoutes.privateHealth
                                    reasons
                                    context
                                    (RequestDelegate(fun _ ->
                                        passed <- true
                                        Task.CompletedTask))

                            let body =
                                Text.Encoding.UTF8.GetString(
                                    (context.Response.Body :?> IO.MemoryStream).ToArray()
                                )

                            return context.Response.StatusCode, body, passed
                        }

                    let! status, body, passed = call true "/health/ready" |> Async.AwaitTask
                    Expect.equal status 503 "Reasons make the target fail"

                    Expect.equal
                        body
                        """{"ready":false,"reasons":["REGISTER_PAUSED","WITNESS_UNAVAILABLE"]}"""
                        "Every reason is named"

                    Expect.isFalse passed "The health connection answers itself"
                    let! status, body, _ = call true "/health/started" |> Async.AwaitTask
                    Expect.equal (status, body) (200, """{"ready":true,"reasons":[]}""") "Started"
                    let! status, _, passed = call true "/api/session" |> Async.AwaitTask
                    Expect.equal (status, passed) (404, false) "Nothing else is answered"
                    let! _, body, passed = call false "/health/ready" |> Async.AwaitTask
                    Expect.equal (body, passed) ("", true) "Front connections pass on"
                })
            test "the readiness log names every reason" {
                Expect.equal
                    (ReadinessLog.line [ ReadinessReason.Stopping ])
                    """{"event":"READINESS_CHANGED","ready":false,"reasons":["STOPPING"]}"""
                    "Changed readiness"

                Expect.equal
                    (ReadinessLog.line [])
                    """{"event":"READINESS_CHANGED","ready":true,"reasons":[]}"""
                    "Ready"
            }
        ]
