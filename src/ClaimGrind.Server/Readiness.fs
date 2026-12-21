namespace ClaimGrind.Server

open System
open System.Threading
open System.Threading.Tasks

/// A component owns one observation through provider cleanup. HTTP only reads the snapshot.
[<Sealed>]
type internal Readiness
    (
        probe: CancellationToken -> Task<bool>,
        budget: TimeSpan,
        stopping: CancellationToken,
        clock: TimeProvider
    ) =
    let interval = TimeSpan.FromSeconds 2.
    let freshness = TimeSpan.FromSeconds 6.
    let sync = obj ()
    let mutable activeSince = None
    let mutable successfulAt = None

    member _.Snapshot =
        lock sync (fun () ->
            let age = successfulAt |> Option.map clock.GetElapsedTime

            not stopping.IsCancellationRequested
            && Option.exists (fun elapsed -> elapsed < freshness) age
            && Option.forall (fun started -> clock.GetElapsedTime started < budget) activeSince,
            age)

    member this.IsReady = fst this.Snapshot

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

                let! succeeded =
                    task {
                        try
                            return! probe linked.Token
                        with _ ->
                            return false
                    }

                lock sync (fun () ->
                    successfulAt <-
                        if
                            succeeded
                            && not linked.IsCancellationRequested
                            && clock.GetElapsedTime started < budget
                        then
                            Some(clock.GetTimestamp())
                        else
                            None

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
