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
            /// The latest details reported while a line was held back.
            mutable Details: SecurityEventDetail list
        }

    let private detail =
        function
        | SecurityEventDetail.AcceptedGap gap ->
            {|
                activation = gap.Activation
                activatedAt =
                    gap.ActivatedAt.UtcDateTime.ToString(
                        "O",
                        Globalization.CultureInfo.InvariantCulture
                    )
                reason = RestoreGapReason.token gap.Reason
                waivedSequence =
                    gap.Waived
                    |> Option.map (fun position ->
                        ClaimGrind.Domain.Sequence.value position.Sequence)
                    |> Option.toNullable
                waivedHash =
                    gap.Waived
                    |> Option.map (fun position ->
                        Convert.ToHexStringLower(
                            ClaimGrind.Domain.EntryHash.toBytes position.EntryHash
                        ))
                    |> Option.toObj
            |}

    let private line event (count: int64) (correlation: Guid option) details =
        // Closed union tokens, counts, internally generated GUIDs, instants and ledger hashes only.
        match details with
        | [] ->
            JsonSerializer.Serialize
                {|
                    kind = "securityEvent"
                    event = SecurityEvent.token event
                    count = count
                    correlation = correlation |> Option.toNullable
                |}
        | details ->
            JsonSerializer.Serialize
                {|
                    kind = "securityEvent"
                    event = SecurityEvent.token event
                    count = count
                    correlation = correlation |> Option.toNullable
                    details = details |> List.map detail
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
                    windows.GetOrAdd(
                        value.Event,
                        fun _ ->
                            {
                                LastWritten = None
                                Pending = 0L
                                Details = []
                            }
                    )

                let due =
                    lock window (fun () ->
                        window.Pending <- window.Pending + int64 value.Count

                        if not value.Details.IsEmpty then
                            window.Details <- value.Details

                        let now = clock.GetUtcNow()

                        match window.LastWritten with
                        | Some last when now - last < interval -> None
                        | _ ->
                            let count = window.Pending
                            let details = window.Details
                            window.Pending <- 0L
                            window.Details <- []
                            window.LastWritten <- Some now
                            Some(line value.Event count value.RequestCorrelation details))

                due |> Option.iter (write writer))

        { new IDisposable with
            member _.Dispose() =
                subscription.Dispose()

                for pair in windows do
                    let held, details =
                        lock pair.Value (fun () ->
                            let count = pair.Value.Pending
                            let details = pair.Value.Details
                            pair.Value.Pending <- 0L
                            pair.Value.Details <- []
                            count, details)

                    if held > 0L then
                        write writer (line pair.Key held None details)
        }
