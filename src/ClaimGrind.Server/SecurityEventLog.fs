namespace ClaimGrind.Server

open System
open System.IO
open System.Text.Json
open ClaimGrind.Application
open ClaimGrind.Application.Contracts

/// Writes core security events as JSON lines. Each event kind writes at most one line per
/// interval; occurrences in between are counted and carried by the next line, so a flood of
/// planted rows cannot flood the log. Disposing the log writes what it still holds.
module internal SecurityEventLog =
    let interval = TimeSpan.FromMinutes 1.

    type private Window =
        {
            mutable LastWritten: DateTimeOffset option
            mutable Pending: int64
        }

    let private line event (count: int64) (correlation: Guid option) =
        // Closed union tokens, counts and internally generated GUIDs only.
        JsonSerializer.Serialize
            {|
                kind = "securityEvent"
                event = SecurityEvent.token event
                count = count
                correlation = correlation |> Option.toNullable
            |}

    let private write (writer: TextWriter) (text: string) =
        try
            writer.WriteLine text
        with _ ->
            ()

    let attach (clock: TimeProvider) (writer: TextWriter) =
        let windows = Collections.Concurrent.ConcurrentDictionary<SecurityEvent, Window>()

        let subscription =
            ClaimGrind.Application.Runtime.subscribeSecurityEvents (fun value ->
                let window =
                    windows.GetOrAdd(value.Event, fun _ -> { LastWritten = None; Pending = 0L })

                let due =
                    lock window (fun () ->
                        window.Pending <- window.Pending + int64 value.Count
                        let now = clock.GetUtcNow()

                        match window.LastWritten with
                        | Some last when now - last < interval -> None
                        | _ ->
                            let count = window.Pending
                            window.Pending <- 0L
                            window.LastWritten <- Some now
                            Some(line value.Event count value.RequestCorrelation))

                due |> Option.iter (write writer))

        { new IDisposable with
            member _.Dispose() =
                subscription.Dispose()

                for pair in windows do
                    let held =
                        lock pair.Value (fun () ->
                            let count = pair.Value.Pending
                            pair.Value.Pending <- 0L
                            count)

                    if held > 0L then
                        write writer (line pair.Key held None)
        }
