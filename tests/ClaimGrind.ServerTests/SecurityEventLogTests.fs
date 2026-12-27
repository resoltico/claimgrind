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

type internal SetClock(start: DateTimeOffset) =
    inherit TimeProvider()
    member val Now = start with get, set
    override this.GetUtcNow() = this.Now
    member val Tick = ignore with get, set

    override this.CreateTimer(callback, state, _, _) =
        this.Tick <- fun () -> callback.Invoke state

        { new Threading.ITimer with
            member _.Change(_, _) = true
            member _.Dispose() = this.Tick <- ignore
            member _.DisposeAsync() = Threading.Tasks.ValueTask()
        }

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

            test "a held line counts every refused approval, names 100, and names every used one" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                let log = SecurityEventLog.attach clock writer
                let actor = Guid.Parse "10000000-0000-7000-8000-000000000001"
                let command = ClaimGrind.Domain.TaskId.ofLiteral "people.disable"

                let operation number =
                    Guid(number, 0s, 0x7000s, 0x80uy, 0uy, 0uy, 0uy, 0uy, 0uy, 0uy, 1uy)

                for number in 0..150 do
                    for event, problem in
                        [
                            SecurityEvent.ApprovalRefused, Some ApprovalProblem.OtherRequest
                            SecurityEvent.ApprovalUsed, None
                        ] do
                        SecurityEvents.reportWith
                            event
                            [
                                ClaimGrind.Application.SecurityEventDetail.Approval(
                                    ClaimGrind.Application.ApprovedRequest.Change(
                                        operation number,
                                        command
                                    ),
                                    actor,
                                    problem
                                )
                            ]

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
                                item.GetProperty("operation").GetGuid(),
                                item.GetProperty("actor").GetGuid(),
                                item.GetProperty("command").GetString(),
                                item.GetProperty("cause").GetString()
                        ])
                    |> Array.sortBy (fun (event, count, _) -> event, count)

                let refused number =
                    operation number, actor, "people.disable", "OTHER_REQUEST"

                let used number =
                    operation number, actor, "people.disable", null

                Expect.equal
                    written
                    [|
                        "APPROVAL_REFUSED", 1L, [ refused 0 ]
                        "APPROVAL_REFUSED", 150L, List.map refused [ 1..100 ]
                        "APPROVAL_USED", 1L, [ used 0 ]
                        "APPROVAL_USED", 150L, List.map used [ 1..150 ]
                    |]
                    "A flood of refused approvals cannot grow the line"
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

            test "a held gap line keeps a gap a later check no longer lists" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                let log = SecurityEventLog.attach clock writer

                let gap activation reason =
                    {
                        Activation = activation
                        ActivatedAt = DateTimeOffset(2026, 12, 20, 9, 30, 0, TimeSpan.Zero)
                        Reason = reason
                        Waived = None
                        WaivedDisclosures = 0L
                    }

                let kept = Guid.Parse "10000000-0000-7000-8000-00000000000b"
                let removed = Guid.Parse "10000000-0000-7000-8000-00000000000c"
                SecurityEvents.reportAcceptedGaps [ gap kept RestoreGapReason.WalUnavailable ]
                // Within the interval: a gap appears, then a check no longer lists it, and the
                // kept one changes its reason, which makes it another record.
                SecurityEvents.reportAcceptedGaps
                    [
                        gap kept RestoreGapReason.WalUnavailable
                        gap removed RestoreGapReason.WalUnavailable
                    ]

                SecurityEvents.reportAcceptedGaps [ gap kept RestoreGapReason.DiscontinuousHistory ]
                log.Dispose()

                let written =
                    writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun line ->
                        use document = JsonDocument.Parse line
                        let root = document.RootElement

                        root.GetProperty("count").GetInt64(),
                        [
                            for item in root.GetProperty("details").EnumerateArray() ->
                                item.GetProperty("activation").GetGuid(),
                                item.GetProperty("reason").GetString()
                        ])

                Expect.equal
                    written
                    [|
                        1L, [ kept, "WAL_UNAVAILABLE" ]
                        3L,
                        [
                            kept, "WAL_UNAVAILABLE"
                            removed, "WAL_UNAVAILABLE"
                            kept, "DISCONTINUOUS_HISTORY"
                        ]
                    |]
                    "The held line lists every gap its checks listed, each record once"
            }

            test "a held correction line keeps a correction a later check no longer lists" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                let log = SecurityEventLog.attach clock writer

                let correction number =
                    {
                        Correction = number
                        CorrectedAt = DateTimeOffset(2026, 12, 20, 9, 30, 0, TimeSpan.Zero)
                        Reason = "synthetic operator reason"
                        Waived =
                            ClaimGrind.Domain.LedgerPosition.create
                                (ClaimGrind.Domain.Sequence.create 5L |> Option.get)
                                (ClaimGrind.Domain.EntryHash.ofBytes (Array.create 32 0xabuy)
                                 |> Option.get)
                        WaivedDisclosures = 0L
                    }

                SecurityEvents.reportAnchorCorrections [ correction 1L ]
                SecurityEvents.reportAnchorCorrections [ correction 1L; correction 2L ]
                SecurityEvents.reportAnchorCorrections [ correction 1L ]
                log.Dispose()

                let written =
                    writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun line ->
                        use document = JsonDocument.Parse line
                        let root = document.RootElement

                        root.GetProperty("count").GetInt64(),
                        [
                            for item in root.GetProperty("details").EnumerateArray() ->
                                item.GetProperty("correction").GetInt64()
                        ])

                Expect.equal
                    written
                    [| 1L, [ 1L ]; 3L, [ 1L; 2L ] |]
                    "The held line lists the correction the last check no longer lists"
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

            test "an outage held back by an earlier one is written once the interval ends" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                use _log = SecurityEventLog.attach clock writer
                let unavailable = "securityEvent", "WITNESS_UNAVAILABLE", 1L
                let recovered = "securityEvent", "WITNESS_RECOVERED", 1L
                SecurityEvents.report SecurityEvent.WitnessUnavailable 1
                SecurityEvents.reportWitnessRecovered (TimeSpan.FromSeconds 2.) 3L

                Expect.equal
                    (lines writer)
                    [| unavailable; recovered |]
                    "An outage and its recovery are both written at once"

                // The second outage starts within the interval and does not end.
                SecurityEvents.report SecurityEvent.WitnessUnavailable 1
                clock.Tick()
                Expect.hasLength (lines writer) 2 "The interval still runs"
                clock.Now <- clock.Now + SecurityEventLog.interval
                clock.Tick()

                Expect.equal
                    (lines writer)
                    [| unavailable; recovered; unavailable |]
                    "It is written without waiting for another event"

                clock.Tick()
                Expect.hasLength (lines writer) 3 "Nothing is left to write"
            }

            test "one gauge follows the witness, and an answer outranks an older failure" {
                let events = Collections.Generic.List<SecurityEvent>()

                use _subscription = SecurityEvents.subscribe (fun value -> events.Add value.Event)

                let mutable gauge = -1L
                use listener = new Diagnostics.Metrics.MeterListener()

                listener.InstrumentPublished <-
                    Action<_, _>(fun instrument listener ->
                        if instrument.Name = "claimgrind.witness.available" then
                            listener.EnableMeasurementEvents instrument)

                listener.SetMeasurementEventCallback<int64>(fun _ value _ _ -> gauge <- value)
                listener.Start()

                let observed () =
                    listener.RecordObservableInstruments()
                    gauge

                let begun = Diagnostics.Stopwatch.GetTimestamp()
                let availability = WitnessAvailability()
                availability.Answered()
                availability.Failed begun
                Expect.equal (observed ()) 1L "A call begun before the last answer proves nothing"
                Expect.isEmpty events "And opens no outage"

                for _ in 1..3 do
                    availability.Failed(Diagnostics.Stopwatch.GetTimestamp())

                Expect.equal (observed ()) 0L "The gauge shows the outage"

                for _ in 1..3 do
                    availability.Answered()

                Expect.equal (observed ()) 1L "And its end"

                Expect.equal
                    (List.ofSeq events)
                    [ SecurityEvent.WitnessUnavailable; SecurityEvent.WitnessRecovered ]
                    "Each change is reported once"
            }

            test "recoveries held back together add up their outages" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                use _log = SecurityEventLog.attach clock writer

                for seconds, refused in [ 1., 10L; 2., 20L; 4., 40L ] do
                    SecurityEvents.reportWitnessRecovered (TimeSpan.FromSeconds seconds) refused

                clock.Now <- clock.Now + SecurityEventLog.interval
                clock.Tick()

                let written =
                    writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun line ->
                        use document = JsonDocument.Parse line
                        let root = document.RootElement
                        let outage = root.GetProperty("details")[0]

                        root.GetProperty("count").GetInt64(),
                        outage.GetProperty("durationMs").GetInt64(),
                        outage.GetProperty("refused").GetInt64())

                Expect.equal
                    written
                    [| 1L, 1000L, 10L; 2L, 6000L, 60L |]
                    "The held line covers both outages it counts"
            }

            test "a held identity trust line keeps every cause it counts" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                use _log = SecurityEventLog.attach clock writer

                let lost cause =
                    SecurityEvents.reportWith
                        SecurityEvent.IdentityTrustLost
                        [ ClaimGrind.Application.SecurityEventDetail.IdentityTrust cause ]

                // The first loss opens the window; the next two wait for it to end.
                lost IdentityTrustCause.KeysInvalid
                lost IdentityTrustCause.IssuerChanged
                lost IdentityTrustCause.DiscoveryNotFound
                clock.Now <- clock.Now + SecurityEventLog.interval
                clock.Tick()

                let written =
                    writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun line ->
                        use document = JsonDocument.Parse line
                        let root = document.RootElement

                        root.GetProperty("count").GetInt64(),
                        [
                            for detail in root.GetProperty("details").EnumerateArray() ->
                                detail.GetProperty("cause").GetString()
                        ])

                Expect.equal
                    written
                    [| 1L, [ "KEYS_INVALID" ]; 2L, [ "ISSUER_CHANGED"; "DISCOVERY_NOT_FOUND" ] |]
                    "A later cause does not hide an earlier one"
            }

            test "a lost identity trust names its cause" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                use _log = SecurityEventLog.attach clock writer

                SecurityEvents.reportWith
                    SecurityEvent.IdentityTrustLost
                    [
                        ClaimGrind.Application.SecurityEventDetail.IdentityTrust
                            IdentityTrustCause.IssuerChanged
                    ]

                Expect.equal
                    (writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                     |> Array.map _.TrimEnd())
                    [|
                        """{"correlation":null,"count":1,"details":[{"cause":"ISSUER_CHANGED"}],"event":"IDENTITY_TRUST_LOST","kind":"securityEvent"}"""
                    |]
                    "One line names the event and its cause"
            }

            test "an operation with nothing omitted reports nothing" {
                let clock = SetClock(DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                use writer = new StringWriter()
                use _log = SecurityEventLog.attach clock writer
                SecurityEvents.report SecurityEvent.AccessRequestUnverified 0
                Expect.isEmpty (lines writer) "No event"
            }
        ]
