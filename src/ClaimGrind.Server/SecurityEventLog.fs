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
        | SecurityEventDetail.Person actor -> box {| actor = actor |}
        | SecurityEventDetail.EndedByProvider(sessions, actors) ->
            box
                {|
                    sessions = sessions
                    actors = actors
                |}
        | SecurityEventDetail.SignOutRefused problem ->
            box
                {|
                    cause = SignOutProblem.token problem
                |}
        | SecurityEventDetail.Approval(request, actor, problem) ->
            // An operation is a change; an approval names itself where nothing is recorded.
            let operation, approval, command =
                match request with
                | ApprovedRequest.Change(operation, command) ->
                    Some operation, None, ClaimGrind.Domain.TaskId.token command
                | ApprovedRequest.Read(approval, query) -> None, approval, QueryTaskId.key query

            box
                {|
                    operation = Option.toNullable operation
                    approval = Option.toNullable approval
                    actor = actor
                    command = command
                    cause = problem |> Option.map ApprovalProblem.token |> Option.toObj
                |}

    /// How many refused approvals a held line names. Someone with a session can cause any number of
    /// them, and the line counts them all; a used one needs a sign-in, so all are named.
    let private maximumRefusedApprovals = 100

    let private refusedApproval =
        function
        | SecurityEventDetail.Approval(_, _, Some _) -> true
        | _ -> false

    /// Each outage is reported once, so held ones add up. Every other detail names something a
    /// check or an observation found, so a held line keeps each distinct one, by its whole record,
    /// in the order first seen: what a later report no longer lists, such as an accepted gap
    /// removed between two checks or an earlier cause of lost identity trust, stays visible. The
    /// union never exceeds what the reports in one interval listed, which without this log's rate
    /// limit would each have been written in full. Refused approvals alone have a limit of their own.
    let private combine held reported =
        match held, reported with
        | held, [] -> held
        | held, [ detail ] when
            refusedApproval detail
            && (held |> List.filter refusedApproval |> List.length) >= maximumRefusedApprovals
            ->
            held
        | [ SecurityEventDetail.WitnessOutage(earlier, refused) ],
          [ SecurityEventDetail.WitnessOutage(later, more) ] ->
            [ SecurityEventDetail.WitnessOutage(earlier + later, refused + more) ]
        | held, reported ->
            held @ (reported |> List.filter (fun detail -> not (List.contains detail held)))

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
