/// How many lines requests can write in a minute depends on the server's routes and result codes,
/// never on what or how much a client sends.
module ClaimGrind.ServerTests.BoundedLogTests

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Expecto
open ClaimGrind.Wire
open ClaimGrind.Server
open ClaimGrind.ServerTests.SecurityEventLogTests

let private clock () =
    SetClock(DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero))

let private parsed (writer: StringWriter) =
    writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
    |> Array.map (fun line ->
        use document = JsonDocument.Parse line
        document.RootElement.Clone())

let private isCount (line: JsonElement) = line.TryGetProperty("count") |> fst

let private counted lines =
    lines
    |> Array.filter isCount
    |> Array.sumBy (fun line -> line.GetProperty("count").GetInt64())

let private send log path (handle: HttpContext -> unit) =
    let context = DefaultHttpContext()
    context.Request.Path <- PathString path
    context.Response.Body <- Stream.Null

    RequestLog.middlewareWith
        RequestLog.Upstream.Edge
        (fun _ -> None)
        log
        context
        (RequestDelegate(fun current ->
            handle current
            Task.CompletedTask))
    |> _.GetAwaiter().GetResult()

let private refuse reason gate context =
    RequestLog.hostReason reason context
    gate |> Option.iter (fun gate -> RequestLog.gate gate context)

let private anonymous (context: HttpContext) = context.Response.StatusCode <- 200

let private signedIn tag context =
    RequestLog.principal tag context
    anonymous context

let private refusals =
    [
        for reason in HostFailureReason.all do
            reason, None

        for gate in
            [
                GateFailure.OriginRejected
                GateFailure.BearerInvalid
                GateFailure.SessionInvalid
                GateFailure.TargetRejected
            ] do
            HostFailureReason.OriginRejected, Some gate
    ]

[<Tests>]
let tests =
    testList
        "bounded request log"
        [
            test "a flood of one refusal writes one line and one count" {
                let clock = clock ()
                use writer = new StringWriter()
                use log = new BoundedLog(clock, writer)

                let flood =
                    refuse HostFailureReason.OriginRejected (Some GateFailure.OriginRejected)

                for _ in 1..5000 do
                    send log "/api/context" flood

                let before = parsed writer
                Expect.equal before.Length 1 "Only the first is written at once"
                Expect.isFalse (isCount before[0]) "The first line is written in full"
                clock.Tick()
                let after = parsed writer
                Expect.equal after.Length 2 "The minute ends with one count"
                Expect.equal (counted after) 4999L "Every other refusal is counted"
                let line = after[1]

                Expect.equal
                    (line.GetProperty("kind").GetString(),
                     line.GetProperty("endpoint").GetString(),
                     line.GetProperty("gate").GetString())
                    ("repeatedRequest", "context", "ORIGIN_REJECTED")
                    "The count names what was refused"

                clock.Tick()
                Expect.equal (parsed writer).Length 2 "A quiet minute writes nothing"
                send log "/api/context" flood
                Expect.equal (parsed writer).Length 3 "The next minute starts with a full line"
            }

            test "what a stranger sends cannot raise the number of lines" {
                let clock = clock ()
                use writer = new StringWriter()
                use log = new BoundedLog(clock, writer)

                let flood rounds =
                    for round in 1..rounds do
                        for reason, gate in refusals do
                            send log $"/api/{Guid.NewGuid()}" (refuse reason gate)
                            send log $"/api/case.get/{round}" (refuse reason gate)
                            send log "/api/case.get" (refuse reason gate)

                    clock.Tick()
                    let lines = (parsed writer).Length
                    writer.GetStringBuilder().Clear() |> ignore
                    lines

                // Every made-up path is the one endpoint "unknown", so two endpoints are refused.
                let bound = 2 * 2 * refusals.Length
                let first, second = flood 5, flood 50
                Expect.isGreaterThan first refusals.Length "Each kind is visible"
                Expect.isLessThanOrEqual first bound "One line and one count for each kind"
                Expect.equal second first "Ten times the requests write as many lines"
            }

            test "a signed-in flood is limited however many endpoints and people it uses" {
                let clock = clock ()
                use writer = new StringWriter()
                use log = new BoundedLog(clock, writer)
                let endpoints = ApiRouting.routes |> List.map (fun (path, _, _) -> path)
                let requests = 200

                for number in 1..requests do
                    for path in endpoints do
                        send log path (signedIn $"tag-{number}")

                Expect.equal (parsed writer).Length BoundedLog.PerGroup "The group's full lines"
                clock.Tick()
                let lines = parsed writer

                Expect.isLessThanOrEqual
                    lines.Length
                    (BoundedLog.PerGroup + endpoints.Length)
                    "Then at most one count for each endpoint"

                Expect.equal
                    (counted lines + int64 BoundedLog.PerGroup)
                    (int64 (requests * endpoints.Length))
                    "Every request is written or counted"
            }

            test "one busy endpoint leaves full lines for the others" {
                use writer = new StringWriter()
                use log = new BoundedLog(clock (), writer)

                for _ in 1..1000 do
                    send log "/api/case.list" (signedIn "tag")

                Expect.equal (parsed writer).Length BoundedLog.PerKind "One kind's full lines"
                send log "/api/case.get" (signedIn "tag")
                Expect.equal (parsed writer).Length (BoundedLog.PerKind + 1) "Another is written"
            }

            test "requests without a sign-in cannot use up the lines of signed-in people" {
                use writer = new StringWriter()
                use log = new BoundedLog(clock (), writer)

                for path, _, _ in ApiRouting.routes do
                    for _ in 1..100 do
                        send log path anonymous

                let before = (parsed writer).Length
                Expect.equal before BoundedLog.PerGroup "The anonymous lines are used up"
                send log "/api/case.get" (signedIn "tag")
                let last = parsed writer |> Array.last

                Expect.equal
                    ((parsed writer).Length, last.GetProperty("principalTag").GetString())
                    (before + 1, "tag")
                    "The signed-in request is still written in full"
            }

            test "a repeated exception is counted by its type and method" {
                use writer = new StringWriter()

                do
                    use log = new BoundedLog(clock (), writer)

                    for number in 1..500 do
                        try
                            raise (InvalidOperationException $"private {number}")
                        with error ->
                            RequestLog.reportRequestException log error

                let lines = parsed writer
                Expect.equal lines.Length (BoundedLog.PerKind + 1) "Full lines, then one count"

                Expect.equal
                    (counted lines)
                    (int64 (500 - BoundedLog.PerKind))
                    "Closing the log writes the held count"

                Expect.isFalse (writer.ToString().Contains "private") "No message is written"
            }
        ]
