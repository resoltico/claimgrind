module ClaimGrind.Tests.ReminderDigestTests

open System
open ClaimGrind.Domain
open Expecto

let private emailBoundaries () =
    let accepts value =
        Expect.equal
            (EmailAddress.parse value |> Result.map EmailAddress.format)
            (Ok value)
            "Admitted addresses preserve spelling"

    accepts "example+digest@sample.test"
    accepts (String.replicate 64 "x" + "@sample.test")
    let label = String.replicate 63 "b"

    let address tail =
        String.replicate 64 "x" + "@" + label + "." + label + "." + tail

    accepts (address (String.replicate 61 "c"))

    for value in
        [
            "@sample.test"
            "a@@sample.test"
            "a@sample"
            "one two@sample.test"
            "a@sample.test\r\n"
            "a\u0000@sample.test"
            String.replicate 65 "x" + "@sample.test"
            address (String.replicate 62 "c")
            "<a@b.c>"
            "a@."
            "a@b..c"
            "a@-b.c"
            "a@b-.c"
            "a@b_c.d"
            "a..b@sample.test"
            "a.@sample.test"
            ".a@sample.test"
            "a@" + String.replicate 64 "b" + ".c"
            "a\u202e@sample.test"
        ] do
        Expect.equal
            (EmailAddress.parse value)
            (Error Violation.EmailAddressInvalid)
            "Reject invalid address shape"

let private counts () =
    let today = DateOnly(2026, 11, 18)

    let rows =
        [
            ReminderKind.Deadline, DateOnly(2026, 11, 17)
            ReminderKind.Deadline, DateOnly(2026, 11, 18)
            ReminderKind.Deadline, DateOnly(2026, 11, 19)
            ReminderKind.Deadline, DateOnly(2026, 11, 25)
            ReminderKind.Deadline, DateOnly(2026, 11, 26)
            ReminderKind.FollowUp, DateOnly(2026, 11, 10)
            ReminderKind.FollowUp, DateOnly(2026, 11, 18)
            ReminderKind.FollowUp, DateOnly(2026, 11, 19)
        ]

    Expect.equal
        (ReminderDigest.counts today rows)
        (Map.ofList
            [
                DigestCountKind.OverdueDeadlines, 1L
                DigestCountKind.DeadlinesDueToday, 1L
                DigestCountKind.UpcomingDeadlines, 2L
                DigestCountKind.OverdueFollowUps, 1L
                DigestCountKind.FollowUpsDueToday, 1L
            ])
        "The seventh day is included only for deadlines"

let private occurrences () =
    let utc year month day hour minute =
        DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero)

    let locate zone hour minute year month day =
        BusinessTime.occurrence zone (TimeOnly(hour, minute)) (DateOnly(year, month, day))
        |> Option.map _.ScheduledAt

    let zone id =
        TimeZoneInfo.FindSystemTimeZoneById id
        |> ClaimGrind.Application.Storage.BusinessCalendar.civilTime

    let utcZone =
        ClaimGrind.Application.Storage.BusinessCalendar.civilTime TimeZoneInfo.Utc

    let riga = zone "Europe/Riga"
    let apia = zone "Pacific/Apia"

    Expect.equal
        (locate riga 3 30 2026 3 29)
        (Some(utc 2026 3 29 1 0))
        "The gap opens at its first valid instant"

    Expect.equal
        (locate riga 3 30 2026 10 25)
        (Some(utc 2026 10 25 0 30))
        "A fold selects the earlier UTC instant"

    let latest zone time observed =
        BusinessTime.latestOccurrence zone time observed
        |> Option.map (fun occurrence -> occurrence.ScheduledDate, occurrence.ScheduledAt)

    Expect.equal
        (latest riga (TimeOnly(3, 30)) (utc 2026 10 25 1 0))
        (Some(DateOnly(2026, 10, 25), utc 2026 10 25 0 30))
        "The window stays open even after the displayed clock falls back"

    Expect.isNone (locate apia 7 0 2011 12 30) "The skipped civil date has no occurrence"

    Expect.equal
        (latest apia (TimeOnly(7, 0)) (utc 2011 12 30 11 0))
        (Some(DateOnly(2011, 12, 29), utc 2011 12 29 17 0))
        "Before the next occurrence, the latest actual occurrence precedes the skipped day"

    Expect.equal
        (latest riga (TimeOnly(23, 59)) (utc 2027 10 30 21 3))
        (Some(DateOnly(2027, 10, 30), utc 2027 10 30 20 59))
        "A wakeup after midnight finds the prior day's occurrence"

    let gooseBay = zone "America/Goose_Bay"
    let midnightFold = utc 1987 10 25 3 30

    Expect.equal
        (latest gooseBay TimeOnly.MinValue midnightFold)
        (Some(DateOnly(1987, 10, 25), utc 1987 10 25 3 0))
        "The latest occurrence can have been reached before the civil date rolled back"

    Expect.isNone
        (BusinessTime.digestOpportunity gooseBay TimeOnly.MinValue midnightFold)
        "Authorization waits until the business date reaches the occurrence date again"

    Expect.isNone
        (latest utcZone TimeOnly.MaxValue DateTimeOffset.MinValue)
        "The minimum instant cannot step to an earlier day"

    Expect.equal
        (latest utcZone TimeOnly.MaxValue DateTimeOffset.MaxValue)
        (Some(DateOnly.MaxValue, DateTimeOffset.MaxValue))
        "The maximum instant resolves without overflowing"

[<Tests>]
let tests =
    testList
        "daily reminder digest domain"
        [
            testCase
                "profile email admits bounded mailbox shapes without whitespace or controls"
                emailBoundaries
            testCase
                "civil occurrences resolve gaps, folds, skipped days and calendar limits"
                occurrences
            testCase "the five configured digest categories use exact business-date windows" counts
        ]
