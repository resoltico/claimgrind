/// The writer logs core security events at most once per event and interval, carrying the
/// occurrences it held back on the next line.
module ClaimGrind.ServerTests.SecurityEventLogTests

open System
open System.IO
open System.Text.Json
open Expecto
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Server

type private SetClock(start: DateTimeOffset) =
    inherit TimeProvider()
    member val Now = start with get, set
    override this.GetUtcNow() = this.Now

let private lines (writer: StringWriter) =
    writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
    |> Array.map (fun line ->
        use document = JsonDocument.Parse line
        let root = document.RootElement

        root.GetProperty("kind").GetString(),
        root.GetProperty("event").GetString(),
        root.GetProperty("count").GetInt64())

[<Tests>]
let tests =
    // Security events have one process-wide channel, so these cases must not overlap.
    testSequenced
    <| testList
        "security event log"
        [
            test "a flood writes one line per interval and carries the held-back count" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                use _log = SecurityEventLog.attach clock writer
                let first, reports, rowsPerReport, next = 3, 1000, 50, 1
                SecurityEvents.report SecurityEvent.AccessRequestUnverified first

                for _ in 1..reports do
                    SecurityEvents.report SecurityEvent.AccessRequestUnverified rowsPerReport

                Expect.equal
                    (lines writer)
                    [| "securityEvent", "ACCESS_REQUEST_UNVERIFIED", int64 first |]
                    "The first occurrence is written at once; the flood is held back"

                clock.Now <- clock.Now + SecurityEventLog.interval
                SecurityEvents.report SecurityEvent.AccessRequestUnverified next

                Expect.equal
                    (lines writer)
                    [|
                        "securityEvent", "ACCESS_REQUEST_UNVERIFIED", int64 first
                        "securityEvent",
                        "ACCESS_REQUEST_UNVERIFIED",
                        int64 (reports * rowsPerReport + next)
                    |]
                    "The next interval's line counts every omitted row held back, plus its own"
            }

            test "what is held back at shutdown is written" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                let log = SecurityEventLog.attach clock writer
                SecurityEvents.report SecurityEvent.AccessRequestUnverified 2
                SecurityEvents.report SecurityEvent.AccessRequestUnverified 5
                SecurityEvents.report SecurityEvent.AccessRequestUnverified 7
                log.Dispose()
                SecurityEvents.report SecurityEvent.AccessRequestUnverified 11

                Expect.equal
                    (lines writer)
                    [|
                        "securityEvent", "ACCESS_REQUEST_UNVERIFIED", 2L
                        "securityEvent", "ACCESS_REQUEST_UNVERIFIED", 5L + 7L
                    |]
                    "The burst before the stop is flushed, and nothing is logged after it"
            }

            test "an accepted history gap is logged with its activation and waived anchor" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                let log = SecurityEventLog.attach clock writer

                let waived =
                    ClaimGrind.Domain.LedgerPosition.create
                        (ClaimGrind.Domain.Sequence.create 5L |> Option.get)
                        (ClaimGrind.Domain.EntryHash.ofBytes (Array.create 32 0xabuy) |> Option.get)

                let gap activation =
                    {
                        Activation = activation
                        ActivatedAt = DateTimeOffset(2026, 12, 20, 9, 30, 0, TimeSpan.Zero)
                        Reason = RestoreGapReason.WalUnavailable
                        Waived = Some waived
                        WaivedDisclosures = 3L
                    }

                let first = Guid.Parse "10000000-0000-7000-8000-000000000009"
                let second = Guid.Parse "10000000-0000-7000-8000-00000000000a"
                SecurityEvents.reportAcceptedGaps [ gap first ]
                // A second check within the interval is held back with its details.
                SecurityEvents.reportAcceptedGaps [ gap first; gap second ]
                log.Dispose()

                let written =
                    writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun line ->
                        use document = JsonDocument.Parse line
                        let root = document.RootElement

                        root.GetProperty("event").GetString(),
                        root.GetProperty("count").GetInt64(),
                        [
                            for item in root.GetProperty("details").EnumerateArray() ->
                                item.GetProperty("activation").GetGuid(),
                                item.GetProperty("reason").GetString(),
                                item.GetProperty("waivedSequence").GetInt64(),
                                item.GetProperty("waivedHash").GetString(),
                                item.GetProperty("waivedDisclosures").GetInt64()
                        ])

                let hash = String.replicate 32 "ab"

                Expect.equal
                    written
                    [|
                        "HISTORY_GAP_ACCEPTED", 1L, [ first, "WAL_UNAVAILABLE", 5L, hash, 3L ]
                        "HISTORY_GAP_ACCEPTED",
                        2L,
                        [
                            first, "WAL_UNAVAILABLE", 5L, hash, 3L
                            second, "WAL_UNAVAILABLE", 5L, hash, 3L
                        ]
                    |]
                    "The first check is written at once; the held-back one carries its gaps at shutdown"
            }

            test "an anchor correction is logged with what it waived but not the operator's reason" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                let log = SecurityEventLog.attach clock writer

                SecurityEvents.reportAnchorCorrections
                    [
                        {
                            Correction = 4L
                            CorrectedAt = DateTimeOffset(2026, 12, 20, 9, 30, 0, TimeSpan.Zero)
                            Reason = "synthetic operator reason"
                            Waived =
                                ClaimGrind.Domain.LedgerPosition.create
                                    (ClaimGrind.Domain.Sequence.create 5L |> Option.get)
                                    (ClaimGrind.Domain.EntryHash.ofBytes (Array.create 32 0xabuy)
                                     |> Option.get)
                            WaivedDisclosures = 6L
                        }
                    ]

                log.Dispose()
                let written = writer.ToString()
                use document = JsonDocument.Parse written
                let root = document.RootElement
                let item = root.GetProperty("details")[0]

                Expect.equal
                    (root.GetProperty("event").GetString(),
                     root.GetProperty("count").GetInt64(),
                     item.GetProperty("correction").GetInt64(),
                     item.GetProperty("waivedSequence").GetInt64(),
                     item.GetProperty("waivedHash").GetString(),
                     item.GetProperty("waivedDisclosures").GetInt64())
                    ("ANCHOR_CORRECTED", 1L, 4L, 5L, String.replicate 32 "ab", 6L)
                    "The correction and what it waived are logged"

                Expect.isFalse
                    (written.Contains "synthetic operator reason")
                    "The operator's free text stays out of the log"
            }

            test "an operation with nothing omitted reports nothing" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                use _log = SecurityEventLog.attach clock writer
                SecurityEvents.report SecurityEvent.AccessRequestUnverified 0
                Expect.isEmpty (lines writer) "No event"
            }
        ]
