module ClaimGrind.ServerTests.RequestAdmissionTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.Domain
open ClaimGrind.Server

let private principal name =
    PrincipalKey.human "https://issuer.example/" name
    |> Result.defaultWith (string >> failtest)

let private admitted taskValue =
    task {
        let! value = taskValue in

        return
            (match value with
             | Some lease -> lease
             | None -> failtest "Expected admission")
    }

let private require =
    function
    | Some lease -> lease
    | None -> failtest "Expected admission"

let private acquire (admission: PrincipalAdmission) name workload =
    admission.Acquire(principal name, workload, CancellationToken.None)

let private isolation () =
    task {
        use admission = new PrincipalAdmission(4, 8)
        use! first = acquire admission "noisy" RequestWorkload.Read |> admitted
        use! _second = acquire admission "noisy" RequestWorkload.Read |> admitted
        let queued = acquire admission "noisy" RequestWorkload.Read
        Expect.isFalse queued.IsCompleted "A third read waits in its principal FIFO"
        use! _normal = acquire admission "normal" RequestWorkload.Read |> admitted
        first.Dispose()
        use! _promoted = queued |> admitted
        use! writer = acquire admission "normal" RequestWorkload.Write |> admitted
        let nextWriter = acquire admission "normal" RequestWorkload.Write
        Expect.isFalse nextWriter.IsCompleted "A second write waits for its principal's permit"
        use! _independent = acquire admission "other" RequestWorkload.Write |> admitted
        writer.Dispose()
        use! _promotedWriter = nextWriter |> admitted
        ()
    }

/// The Web renews an open review by reading it again. The person's own change needs the write place.
let private changeBesideReads () =
    task {
        use admission = new PrincipalAdmission(2, 8)
        use! _first = acquire admission "person" RequestWorkload.Read |> admitted
        use! _second = acquire admission "person" RequestWorkload.Read |> admitted
        let waiting = [| for _ in 1..8 -> acquire admission "person" RequestWorkload.Read |]

        Expect.isTrue
            (waiting |> Array.forall (fun pending -> not pending.IsCompleted))
            "Every place for this person's reads is taken"

        let change = acquire admission "person" RequestWorkload.Write
        Expect.isTrue change.IsCompleted "The change does not wait for a read"
        use! _change = change |> admitted
        ()
    }

let private principalWriteQueue () =
    task {
        use admission = new PrincipalAdmission(2, 8)
        use! holder = acquire admission "shared" RequestWorkload.Write |> admitted

        let queued = [| for _ in 1..4 -> acquire admission "shared" RequestWorkload.Write |]

        Expect.isTrue
            (queued |> Array.forall (fun pending -> not pending.IsCompleted))
            "Four writes can wait"

        let! excess = acquire admission "shared" RequestWorkload.Write
        Expect.isNone excess "A fifth waiting write exceeds the principal queue"
        use! _other = acquire admission "other" RequestWorkload.Write |> admitted
        holder.Dispose()

        for index in 0 .. queued.Length - 1 do
            use! _next = queued[index] |> admitted

            for later in index + 1 .. queued.Length - 1 do
                Expect.isFalse queued[later].IsCompleted "Later writes wait for the oldest"
    }

let private boundedQueue () =
    task {
        use admission = new PrincipalAdmission(4, 8)

        let! initial =
            [| for n in 1..4 -> acquire admission (string n) RequestWorkload.Write |]
            |> Task.WhenAll

        let owners = Array.map require initial
        use cancellation = new CancellationTokenSource()

        let cancelled =
            admission.Acquire(principal "cancelled", RequestWorkload.Write, cancellation.Token)

        let queued =
            [| for n in 5..11 -> acquire admission (string n) RequestWorkload.Write |]

        try
            let! excess = acquire admission "excess" RequestWorkload.Write
            Expect.isNone excess "Four holders plus eight queued requests is a hard bound"

            Expect.equal
                admission.QueuedWriters
                8L
                "The provider queue contains exactly the admitted bound"

            Expect.equal
                admission.ActivePartitions
                12
                "Only current holders and queued writers own partitions"

            cancellation.Cancel()

            let! cancelledAsExpected =
                task {
                    try
                        let! _ = cancelled in return false
                    with :? OperationCanceledException ->
                        return true
                }

            Expect.isTrue cancelledAsExpected "A queued disconnect cannot reach the action"
            use! read = acquire admission "reader" RequestWorkload.Read |> admitted

            for owner in owners do
                owner.Dispose()

            for pending in queued do
                let! owner = pending
                (require owner).Dispose()

            read.Dispose()

            Expect.equal
                admission.ActivePartitions
                0
                "Queues and partitions are released after actual completion"
        finally
            for owner in owners do
                owner.Dispose()
    }

let private providerLifetime () =
    task {
        use admission = new PrincipalAdmission(1, 0)
        use cancelled = new CancellationTokenSource()

        let entered =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let cleanup =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let action =
            task {
                let! accepted =
                    admission.Acquire(principal "held", RequestWorkload.Write, cancelled.Token)

                use _lease = require accepted
                entered.SetResult()
                // A provider can ignore cancellation while it finishes transaction cleanup.
                do! cleanup.Task
            }

        do! entered.Task
        cancelled.Cancel()
        let! stillHeld = acquire admission "held" RequestWorkload.Write
        Expect.isNone stillHeld "Cancellation alone cannot release provider capacity"
        cleanup.SetResult()
        do! action
        use! _next = acquire admission "held" RequestWorkload.Write |> admitted
        Expect.equal admission.ActivePartitions 1 "Capacity is reusable after cleanup"
    }

let private identities () =
    task {
        use admission = new PrincipalAdmission(4, 0)

        for n in 1..2048 do
            let! accepted = acquire admission (string n) RequestWorkload.Read
            use _lease = require accepted

            Expect.equal
                admission.ActivePartitions
                1
                "Completed identities do not accumulate cache entries"

        Expect.equal admission.ActivePartitions 0 "No completed identity remains resident"
    }

let private responseLifetime () =
    task {
        use admission = new PrincipalAdmission(1, 0)
        let services = ServiceCollection()
        services.AddScoped<RequestCapacity>() |> ignore
        use provider = services.BuildServiceProvider()
        let scope = provider.CreateScope()

        try
            let! lease = acquire admission "response" RequestWorkload.Write
            scope.ServiceProvider.GetRequiredService<RequestCapacity>().Own(require lease)
            let! whileWriting = acquire admission "response" RequestWorkload.Write

            Expect.isNone
                whileWriting
                "Returning a handler result does not release the request's deferred response capacity"
        finally
            scope.Dispose()

        use! _next = acquire admission "response" RequestWorkload.Write |> admitted
        Expect.equal admission.ActivePartitions 1 "Scope cleanup makes response capacity reusable"
    }

let private readQueue () =
    task {
        use admission = new PrincipalAdmission(4, 8)
        use! first = acquire admission "queued-reader" RequestWorkload.Read |> admitted
        use! second = acquire admission "queued-reader" RequestWorkload.Read |> admitted
        use cancellation = new CancellationTokenSource()

        let pending =
            [|
                for index in 0..7 ->
                    admission.Acquire(
                        principal "queued-reader",
                        RequestWorkload.Read,
                        if index = 4 then
                            cancellation.Token
                        else
                            CancellationToken.None
                    )
            |]

        let! excess = acquire admission "queued-reader" RequestWorkload.Read
        Expect.isNone excess "Eight queued reads is the principal bound"

        Expect.isTrue
            (pending |> Array.forall (fun request -> not request.IsCompleted))
            "Both active reads retain the queue"

        use! other = acquire admission "other-reader" RequestWorkload.Read |> admitted
        first.Dispose()
        use! promoted = pending[0] |> admitted
        Expect.isFalse pending[1].IsCompleted "One released permit promotes only the oldest request"
        cancellation.Cancel()

        let! cancelled =
            task {
                try
                    let! _ = pending[4]
                    return false
                with :? OperationCanceledException ->
                    return true
            }

        Expect.isTrue cancelled "Queued disconnects are removed without dispatch"
        promoted.Dispose()

        for index in [ 1; 2; 3; 5; 6; 7 ] do
            use! next = pending[index] |> admitted

            for later in index + 1 .. 7 do
                if later <> 4 then
                    Expect.isFalse
                        pending[later].IsCompleted
                        "Queue processing remains FIFO after cancellation"

            next.Dispose()

        second.Dispose()
        other.Dispose()
        Expect.equal admission.ActivePartitions 0 "Active and queued owner references are released"
    }

let private processReadQueue () =
    task {
        use admission = new PrincipalAdmission(1, 0)
        use! holder = acquire admission "holder" RequestWorkload.Read |> admitted

        let queued =
            [| for index in 1..6 -> acquire admission (string index) RequestWorkload.Read |]

        Expect.isTrue
            (queued |> Array.forall (fun reader -> not reader.IsCompleted))
            "Distinct principals wait when all process read permits are in use"

        holder.Dispose()

        for index in 0 .. queued.Length - 1 do
            use! _reader = queued[index] |> admitted

            for later in index + 1 .. queued.Length - 1 do
                Expect.isFalse queued[later].IsCompleted "The process read queue promotes FIFO"

        Expect.equal admission.ActivePartitions 0 "All queued principals release their partitions"
    }

let private readTimeout () =
    task {
        use admission = new PrincipalAdmission(1, 0)
        use! _holder = acquire admission "holder" RequestWorkload.Read |> admitted
        let elapsed = Diagnostics.Stopwatch.StartNew()
        let! timedOut = acquire admission "waiting" RequestWorkload.Read
        Expect.isNone timedOut "The five-second acquire deadline refuses a blocked read"
        Expect.isTrue (elapsed.Elapsed >= TimeSpan.FromSeconds 4.5) "The reader waited for capacity"
        Expect.equal admission.ActiveReads 1L "A timed-out read never acquires a storage permit"
        Expect.equal admission.ActivePartitions 1 "A timed-out reader releases its partition"
    }

/// The budget's figures, from the per-case limits: one full case (268,435,456 bytes) plus one
/// maximum file (26,214,400 bytes) at once, refilled at ten cases (2,684,354,560 bytes) an hour.
let private uploadBudget () =
    let mutable now = TimeSpan.Zero
    let budget = UploadBudget(fun () -> now)
    let owner = principal "uploader"
    let other = principal "other-uploader"

    Expect.equal
        (budget.TryCharge(owner, 294_649_856L))
        (Ok())
        "A full budget holds one case and one file"
    // 26,214,400 bytes at 745,654.04 bytes a second take 35.2 seconds.
    Expect.equal
        (budget.TryCharge(owner, 26_214_400L))
        (Error 36L)
        "An empty budget names when a file fits"

    Expect.equal
        (budget.SecondsUntil(owner, 26_214_400L))
        (Some 36L)
        "The wait is the one a refused charge names"

    Expect.equal
        (budget.SecondsUntil(other, 294_649_856L))
        None
        "Asking how long to wait charges nothing"

    Expect.equal (budget.TryCharge(other, 26_214_400L)) (Ok()) "Each principal has its own budget"
    now <- TimeSpan.FromSeconds 100.
    // 100 seconds refill 74,565,404.4 bytes.
    Expect.equal
        (budget.TryCharge(owner, 74_565_404L))
        (Ok())
        "The budget refills at the declared rate"

    Expect.equal
        (budget.TryCharge(owner, 1L))
        (Error 1L)
        "No more than the declared rate is refilled"

    // The other budget spent 26,214,400 bytes and refilled 74,565,404 since: full again.
    Expect.equal budget.Retained 1 "Only budgets that are not full are retained"
    // The emptiest budget is full again after 294,649,856 / 745,654.04 = 395.2 seconds.
    now <- TimeSpan.FromSeconds 600.
    Expect.equal (budget.TryCharge(other, 0L)) (Ok()) "A zero charge is admitted"
    Expect.equal budget.Retained 0 "Full budgets are forgotten"

    Expect.equal
        (budget.TryCharge(owner, 294_649_856L))
        (Ok())
        "A refilled budget holds no more than its burst"

    Expect.equal (budget.TryCharge(owner, 1L)) (Error 1L) "The burst caps the refill"

    Expect.throws
        (fun () -> budget.TryCharge(owner, 294_649_857L) |> ignore)
        "A charge beyond one budget is refused"

/// 64 MiB (67,108,864 bytes) an hour, 8 MiB (8,388,608 bytes) at once, at least 8,192 bytes each.
let private changeBudget () =
    let mutable now = TimeSpan.Zero
    let budget = ChangeBudget(fun () -> now)
    let owner = principal "editor"

    // The largest request body is 65,536 bytes: 128 of them are the whole budget.
    for _ in 1..128 do
        Expect.equal (budget.TryCharge(owner, 65_536L)) (Ok()) "A full budget holds 128 largest"

    // 65,536 bytes at 18,641.35 bytes a second take 3.52 seconds.
    Expect.equal
        (budget.TryCharge(owner, 65_536L))
        (Error 4L)
        "Even the largest change waits less than the five seconds clients wait before a resend"

    Expect.equal
        (budget.TryCharge(principal "other-editor", 65_536L))
        (Ok())
        "Each principal has its own budget"

    now <- TimeSpan.FromSeconds 4.
    Expect.equal (budget.TryCharge(owner, 65_536L)) (Ok()) "The change fits after the named wait"
    // Refilled in full, the budget holds 1,024 changes of the minimum charge, however small.
    now <- TimeSpan.FromHours 1.

    let admitted =
        Seq.initInfinite (fun _ -> budget.TryCharge(owner, 1L))
        |> Seq.takeWhile Result.isOk
        |> Seq.length

    Expect.equal admitted 1_024 "A one-byte change costs the minimum charge"

[<Tests>]
let tests =
    testList
        "request admission"
        [
            testCase
                "charges each principal's changes by size, and small ones the minimum"
                changeBudget
            testCase
                "charges each principal's uploads against its own refilling byte budget"
                uploadBudget
            testCaseAsync
                "queues eight reads FIFO and cancels queued disconnects"
                (async { do! readQueue () |> Async.AwaitTask })
            testCaseAsync
                "queues distinct principals FIFO at the process read gate"
                (async { do! processReadQueue () |> Async.AwaitTask })
            testCaseAsync
                "expires process read waiters after five seconds"
                (async { do! readTimeout () |> Async.AwaitTask })
            testCaseAsync
                "isolates a noisy canonical principal across work classes"
                (async { do! isolation () |> Async.AwaitTask })
            testCaseAsync
                "bounds queued writers while preserving read capacity"
                (async { do! boundedQueue () |> Async.AwaitTask })
            testCaseAsync
                "admits a person's change while their reads fill every place"
                (async { do! changeBesideReads () |> Async.AwaitTask })
            testCaseAsync
                "queues four writes FIFO per principal while another principal writes"
                (async { do! principalWriteQueue () |> Async.AwaitTask })
            testCaseAsync
                "holds a cancellation-ignoring provider through cleanup"
                (async { do! providerLifetime () |> Async.AwaitTask })
            testCaseAsync
                "discards completed principal partitions"
                (async { do! identities () |> Async.AwaitTask })
            testCaseAsync
                "owns workload capacity through deferred response writing"
                (async { do! responseLifetime () |> Async.AwaitTask })
        ]
