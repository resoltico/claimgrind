namespace ClaimGrind.Domain

open System

[<RequireQualifiedAccess>]
type DigestOutcome =
    | RelayAccepted
    | FailedBeforeAcceptance
    | Unknown

module DigestOutcome =
    let vocabulary =
        Vocabulary.ofUnion<DigestOutcome> "digestOutcome" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

/// A relay acknowledgement states acceptance by that relay, independent of final delivery.
[<RequireQualifiedAccess>]
type DigestRelayResult =
    | Accepted
    | Refused
    | Uncertain

type DigestRunSummary =
    {
        InFlight: int64
        OldestUnsettledAge: TimeSpan option
        Expired: int64
        Terminal: Map<DigestOutcome, int64>
    }

[<RequireQualifiedAccess>]
type DigestCountKind =
    | OverdueDeadlines
    | DeadlinesDueToday
    | UpcomingDeadlines
    | OverdueFollowUps
    | FollowUpsDueToday

module DigestCountKind =
    let vocabulary =
        Vocabulary.ofUnion<DigestCountKind> "digestCount" TokenCasing.ScreamingSnake None

module ReminderDigest =
    let selection = ReminderView.plan ReminderView.Mine
    let attemptDuration = TimeSpan.FromMinutes 1.

    [<Literal>]
    let UpcomingDays = 7

    [<Literal>]
    let RetentionDays = 30

    let retainFrom (today: DateOnly) =
        DateOnly.FromDayNumber(max DateOnly.MinValue.DayNumber (today.DayNumber - RetentionDays))

    // Inclusive offsets from the business date.
    let private categories =
        [
            DigestCountKind.OverdueDeadlines, ReminderKind.Deadline, None, -1
            DigestCountKind.DeadlinesDueToday, ReminderKind.Deadline, Some 0, 0
            DigestCountKind.UpcomingDeadlines, ReminderKind.Deadline, Some 1, UpcomingDays
            DigestCountKind.OverdueFollowUps, ReminderKind.FollowUp, None, -1
            DigestCountKind.FollowUpsDueToday, ReminderKind.FollowUp, Some 0, 0
        ]

    let windows (today: DateOnly) =
        categories
        |> List.choose (fun (category, kind, from, through) ->
            let first = from |> Option.map ((+) today.DayNumber) |> Option.defaultValue 0
            let last = min DateOnly.MaxValue.DayNumber (today.DayNumber + through)

            if first > last then
                None
            else
                Some(category, kind, DateOnly.FromDayNumber first, DateOnly.FromDayNumber last))

    let counts (today: DateOnly) reminders =
        let windows = windows today

        reminders
        |> Seq.choose (fun (kind, due: DateOnly) ->
            windows
            |> List.tryPick (fun (category, expected, first, last) ->
                if kind = expected && first <= due && due <= last then
                    Some category
                else
                    None))
        |> Seq.countBy id
        |> Seq.map (fun (kind, count) -> kind, int64 count)
        |> Map.ofSeq

type DigestOccurrence =
    {
        ScheduledDate: DateOnly
        ScheduledAt: DateTimeOffset
    }

module BusinessTime =
    [<NoEquality; NoComparison>]
    type Zone =
        {
            OffsetAt: DateTimeOffset -> TimeSpan
            WallOffsets: DateTime -> TimeSpan array
        }

    let dateAt zone (instant: DateTimeOffset) =
        let ticks = instant.UtcTicks + (zone.OffsetAt instant).Ticks

        let local =
            DateTime(Math.Clamp(ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks))

        DateOnly.FromDateTime local

    let private instantAt zone (wall: DateTime) =
        zone.WallOffsets wall
        |> Array.choose (fun offset ->
            let ticks = wall.Ticks - offset.Ticks

            if ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks then
                None
            else
                let instant = DateTimeOffset(ticks, TimeSpan.Zero)
                // The round trip also catches full-date skips and avoids clamped local values.
                if ticks + (zone.OffsetAt instant).Ticks = wall.Ticks then
                    Some instant
                else
                    None)
        |> Array.sort
        |> Array.tryHead

    let occurrence zone (time: TimeOnly) (date: DateOnly) =
        let starting = date.ToDateTime time

        let instant =
            match instantAt zone starting with
            | Some instant -> Some instant
            | None ->
                let endOfDay = date.ToDateTime TimeOnly.MaxValue

                // On the maximum date a negative offset can put the end of
                // the civil day beyond the last representable UTC instant.
                let lastValid =
                    if date = DateOnly.MaxValue then
                        let latest = DateTimeOffset.MaxValue
                        let wallTicks = latest.UtcTicks + (zone.OffsetAt latest).Ticks
                        DateTime(min endOfDay.Ticks wallTicks)
                    else
                        endOfDay

                if lastValid < starting || (instantAt zone lastValid).IsNone then
                    None
                else
                    let rec firstValid low high =
                        if high - low <= 1L then
                            instantAt zone (DateTime high)
                        else
                            let middle = low + (high - low) / 2L

                            match instantAt zone (DateTime middle) with
                            | Some _ -> firstValid low middle
                            | None -> firstValid middle high

                    firstValid starting.Ticks lastValid.Ticks

        instant
        |> Option.map (fun value ->
            {
                ScheduledDate = date
                ScheduledAt = value
            })

    let latestOccurrence zone time observed =
        let today = dateAt zone observed

        let rec search (date: DateOnly) =
            match occurrence zone time date with
            | Some occurrence when occurrence.ScheduledAt <= observed -> Some occurrence
            | _ when date > DateOnly.MinValue -> search (date.AddDays -1)
            | _ -> None

        // A fold can move the displayed date back across midnight even
        // after the next date's scheduled instant has already occurred.
        if today < DateOnly.MaxValue then
            occurrence zone time (today.AddDays 1)
            |> Option.filter (fun occurrence -> occurrence.ScheduledAt <= observed)
            |> Option.orElseWith (fun () -> search today)
        else
            search today

    let digestOpportunity zone time observed =
        let today = dateAt zone observed

        latestOccurrence zone time observed
        |> Option.filter (fun occurrence -> occurrence.ScheduledDate <= today)
        |> Option.map (fun occurrence -> occurrence, today)
