namespace ClaimGrind.Server

open System
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks

/// Stop is registered before startup I/O; signal callbacks never run request callbacks inline.
[<Sealed>]
type internal ProcessLifetime() =
    let cancellation = new CancellationTokenSource()

    let stopped =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let stop () =
        stopped.TrySetResult() |> ignore

        try
            cancellation.CancelAsync() |> ignore
        with :? ObjectDisposedException ->
            ()

    let interrupt =
        ConsoleCancelEventHandler(fun _ event ->
            event.Cancel <- true
            stop ())

    let registrations =
        if OperatingSystem.IsWindows() then
            []
        else
            [ PosixSignal.SIGTERM; PosixSignal.SIGINT ]
            |> List.map (fun signal ->
                PosixSignalRegistration.Create(
                    signal,
                    Action<PosixSignalContext>(fun context ->
                        context.Cancel <- true
                        stop ())
                ))

    do Console.CancelKeyPress.AddHandler(interrupt)

    member _.Token = cancellation.Token

    /// Completes when a stop is requested. Unlike the token's callbacks, which run one after
    /// another, it never waits behind a callback that blocks.
    member _.Stopped = stopped.Task

    interface IDisposable with
        member _.Dispose() =
            Console.CancelKeyPress.RemoveHandler(interrupt)
            registrations |> List.iter _.Dispose()
            cancellation.Dispose()
