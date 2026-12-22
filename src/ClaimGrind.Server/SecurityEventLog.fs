namespace ClaimGrind.Server

open System
open System.IO
open System.Text.Json
open ClaimGrind.Application
open ClaimGrind.Application.Contracts

/// Writes core security events as JSON lines. Each event kind writes at most one line per
/// interval; occurrences in between are counted and written by one line once the interval ends, so
/// a flood of planted rows cannot flood the log and no event waits for another to be seen.
/// Disposing the log writes what it still holds.
module internal SecurityEventLog =
    let interval = TimeSpan.FromMinutes 1.
    let private flushPeriod = TimeSpan.FromSeconds 5.

    type private Window =
        {
            mutable LastWritten: DateTimeOffset option
            mutable Pending: int64
            /// Details reported while a line was held back: the latest list, or one combined outage.
            mutable Details: SecurityEventDetail list
        }

    let private instant (value: DateTimeOffset) =
        value.UtcDateTime.ToString("O", Globalization.CultureInfo.InvariantCulture)

    let private hash (position: ClaimGrind.Domain.LedgerPosition) =
        Convert.ToHexStringLower(ClaimGrind.Domain.EntryHash.toBytes position.EntryHash)

    let private detail: SecurityEventDetail -> objnull =
        function
        | SecurityEventDetail.AcceptedGap gap ->
            box
                {|
                    activation = gap.Activation
                    activatedAt = instant gap.ActivatedAt
                    reason = RestoreGapReason.token gap.Reason
                    waivedSequence =
                        gap.Waived
                        |> Option.map (fun position ->
                            ClaimGrind.Domain.Sequence.value position.Sequence)
                        |> Option.toNullable
                    waivedHash = gap.Waived |> Option.map hash |> Option.toObj
                    waivedDisclosures = gap.WaivedDisclosures
                |}
        // The owner's free-text reason stays out of the log; verify reports it.
        | SecurityEventDetail.AnchorCorrection correction ->
            box
                {|
                    correction = correction.Correction
                    correctedAt = instant correction.CorrectedAt
                    waivedSequence = ClaimGrind.Domain.Sequence.value correction.Waived.Sequence
                    waivedHash = hash correction.Waived
                    waivedDisclosures = correction.WaivedDisclosures
                |}

        | SecurityEventDetail.WitnessOutage(duration, refused) ->
            box
                {|
                    durationMs = int64 duration.TotalMilliseconds
                    refused = refused
                |}
        | SecurityEventDetail.IdentityTrust cause ->
            box
                {|
                    cause = IdentityTrustCause.token cause
                |}

    /// A check lists everything it knows each time, so its latest details replace earlier ones.
    /// Each outage is reported once, so held ones add up. Each loss of identity trust names its
    /// own cause, so a held line keeps every distinct cause in the order first seen: a later cause
    /// must not hide an earlier one, such as a changed issuer followed by a missing one.
    let private combine held reported =
        let identityTrust =
            List.forall (function
                | SecurityEventDetail.IdentityTrust _ -> true
                | _ -> false)

        match held, reported with
        | held, [] -> held
        | held, reported when identityTrust held && identityTrust reported ->
            held @ (reported |> List.filter (fun detail -> not (List.contains detail held)))
        | [ SecurityEventDetail.WitnessOutage(earlier, refused) ],
          [ SecurityEventDetail.WitnessOutage(later, more) ] ->
            [ SecurityEventDetail.WitnessOutage(earlier + later, refused + more) ]
        | _, reported -> reported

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

        /// Takes what a window holds, unless its interval still runs.
        let take window now =
            match window.LastWritten with
            | _ when window.Pending = 0L -> None
            | Some last when now - last < interval -> None
            | _ ->
                let held = window.Pending, window.Details
                window.Pending <- 0L
                window.Details <- []
                window.LastWritten <- Some now
                Some held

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

                        window.Details <- combine window.Details value.Details

                        take window (clock.GetUtcNow())
                        |> Option.map (fun (count, details) ->
                            line value.Event count value.RequestCorrelation details))

                due |> Option.iter (write writer))

        let flush _ =
            for pair in windows do
                lock pair.Value (fun () -> take pair.Value (clock.GetUtcNow()))
                |> Option.iter (fun (count, details) ->
                    write writer (line pair.Key count None details))

        let timer =
            clock.CreateTimer(Threading.TimerCallback flush, null, flushPeriod, flushPeriod)

        { new IDisposable with
            member _.Dispose() =
                timer.Dispose()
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
