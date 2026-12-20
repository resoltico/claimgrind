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

            test "an operation with nothing omitted reports nothing" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                use _log = SecurityEventLog.attach clock writer
                SecurityEvents.report SecurityEvent.AccessRequestUnverified 0
                Expect.isEmpty (lines writer) "No event"
            }
        ]
