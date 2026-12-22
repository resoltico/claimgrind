namespace ClaimGrind.Server

open System
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Application.Contracts

/// A component owns one observation through provider cleanup. HTTP only reads the snapshot.
/// An observation names why its dependency is not ready; one that fails, runs past its budget
/// or grows stale names `absent`.
[<Sealed>]
type internal Readiness
    (
        probe: CancellationToken -> Task<ReadinessReason option>,
        absent: ReadinessReason,
        budget: TimeSpan,
        stopping: CancellationToken,
        clock: TimeProvider
    ) =
    let interval = TimeSpan.FromSeconds 2.
    let freshness = TimeSpan.FromSeconds 6.
    let sync = obj ()
    let mutable activeSince = None
    let mutable successfulAt = None
    let mutable observed = None
    let mutable completed = false

    /// Why the dependency is not ready, None when it is, and the age of the last observation.
    member _.Snapshot =
        lock sync (fun () ->
            let age = successfulAt |> Option.map clock.GetElapsedTime

            if stopping.IsCancellationRequested then
                Some ReadinessReason.Stopping, age
            elif
                Option.exists (fun elapsed -> elapsed < freshness) age
                && Option.forall (fun started -> clock.GetElapsedTime started < budget) activeSince
            then
                observed, age
            else
                Some absent, age)

    member this.Reason = fst this.Snapshot

    /// Whether one observation has completed, whatever it found.
    member _.Observed = lock sync (fun () -> completed)
    member this.IsReady = this.Reason.IsNone

    /// Observes a dependency that only answers or not.
    static member Checking
        (check: CancellationToken -> Task<bool>, absent, budget, stopping, clock)
        =
        Readiness(
            (fun token ->
                task {
                    let! ready = check token
                    return if ready then None else Some absent
                }),
            absent,
            budget,
            stopping,
            clock
        )

    member _.Observe() =
        task {
            let admitted =
                lock sync (fun () ->
                    if activeSince.IsSome || stopping.IsCancellationRequested then
                        None
                    else
                        let started = clock.GetTimestamp()
                        activeSince <- Some started
                        Some started)

            match admitted with
            | None -> ()
            | Some started ->
                use deadline = new CancellationTokenSource(budget, clock)

                use linked =
                    CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stopping)

                let! answer =
                    task {
                        try
                            let! reason = probe linked.Token
                            return Some reason
                        with _ ->
                            return None
                    }

                lock sync (fun () ->
                    match answer with
                    | Some reason when
                        not linked.IsCancellationRequested && clock.GetElapsedTime started < budget
                        ->
                        successfulAt <- Some(clock.GetTimestamp())
                        observed <- reason
                    | _ -> successfulAt <- None

                    completed <- true
                    activeSince <- None)
        }

    member this.Run() =
        task {
            try
                while not stopping.IsCancellationRequested do
                    do! this.Observe()
                    do! Task.Delay(interval, clock, stopping)
            with :? OperationCanceledException when stopping.IsCancellationRequested ->
                ()
        }

/// Writes one line whenever the writer's readiness or its reasons change, starting once its
/// dependencies were observed, so the log names why the writer stopped or resumed serving.
module internal ReadinessLog =
    let line (reasons: ReadinessReason list) =
        Text.Json.JsonSerializer.Serialize
            {|
                event = "READINESS_CHANGED"
                ready = List.isEmpty reasons
                reasons = reasons |> List.map ReadinessReason.token |> List.toArray
            |}

    let run
        (observed: unit -> bool)
        (reasons: unit -> ReadinessReason list)
        (sink: IO.TextWriter)
        (stopping: CancellationToken)
        =
        task {
            try
                let mutable last = None

                while not stopping.IsCancellationRequested do
                    if observed () then
                        let current = reasons ()

                        if last <> Some current then
                            last <- Some current

                            try
                                sink.WriteLine(line current)
                            with _ ->
                                ()

                    do! Task.Delay(TimeSpan.FromSeconds 1., stopping)
            with :? OperationCanceledException when stopping.IsCancellationRequested ->
                ()
        }
