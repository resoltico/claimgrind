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

let private principals (line: JsonElement) =
    [
        for entry in line.GetProperty("principals").EnumerateArray() ->
            entry.GetProperty("principalTag").GetString() |> string,
            entry.GetProperty("count").GetInt64()
    ]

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

            test "signed-in requests are limited however many people and endpoints there are" {
                let clock = clock ()
                use writer = new StringWriter()
                use log = new BoundedLog(clock, writer)
                let endpoints = ApiRouting.routes |> List.map (fun (path, _, _) -> path)
                let people = 1000

                for number in 1..people do
                    for path in endpoints do
                        send log path (signedIn $"tag-{number}")

                Expect.equal (parsed writer).Length BoundedLog.PerSignedIn "All full lines"
                clock.Tick()
                let counts = parsed writer |> Array.filter isCount

                Expect.isLessThanOrEqual
                    counts.Length
                    endpoints.Length
                    "Then at most one count for each endpoint"

                Expect.equal
                    (counted counts + int64 BoundedLog.PerSignedIn)
                    (int64 (people * endpoints.Length))
                    "Every request is written or counted"

                let sum name =
                    counts |> Array.sumBy (fun line -> line.GetProperty(name: string).GetInt64())

                let listed = counts |> Array.sumBy (fun line -> (principals line).Length)

                Expect.all
                    counts
                    (fun line -> (principals line).Length <= BoundedLog.NamesPerLine)
                    "A line names few people"

                Expect.equal
                    (int64 listed + sum "otherPrincipals")
                    (int64 BoundedLog.Names)
                    "Only so many people and kinds are counted apart"

                Expect.equal
                    (counted counts - sum "unattributed")
                    (int64 BoundedLog.Names)
                    "The rest is stated as unattributed"
            }

            test "a signed-in flood names its person and leaves the others their lines" {
                let clock = clock ()
                use writer = new StringWriter()
                use log = new BoundedLog(clock, writer)
                let endpoints = ApiRouting.routes |> List.map (fun (path, _, _) -> path)

                let refused tag context =
                    signedIn tag context
                    refuse HostFailureReason.RateLimited None context

                for _ in 1..1000 do
                    for path in endpoints do
                        send log path (refused "flooder")

                let flooded = parsed writer
                Expect.equal flooded.Length BoundedLog.PerPerson "One person's full lines"

                for _ in 1..3 do
                    send log "/api/case.list" (refused "other")

                let others =
                    parsed writer
                    |> Array.skip flooded.Length
                    |> Array.map (fun line ->
                        line.GetProperty("endpoint").GetString(),
                        line.GetProperty("hostCode").GetString(),
                        line.GetProperty("principalTag").GetString())

                Expect.equal
                    others
                    (Array.replicate 3 ("case.list", "RATE_LIMITED", "other"))
                    "The other person's refusals are written in full"

                clock.Tick()
                let counts = parsed writer |> Array.filter isCount
                Expect.equal counts.Length endpoints.Length "Each flooded endpoint has a count"

                for line in counts do
                    Expect.equal
                        (principals line)
                        [ "flooder", line.GetProperty("count").GetInt64() ]
                        "Every counted request names the person who made it"
            }

            test "a count names the ten people with the most requests" {
                let clock = clock ()
                use writer = new StringWriter()
                use log = new BoundedLog(clock, writer)

                for number in 1..12 do
                    for _ in 1 .. BoundedLog.PerPersonKind + number do
                        send log "/api/case.get" (signedIn $"tag-{number:D2}")

                clock.Tick()
                let line = parsed writer |> Array.filter isCount |> Array.exactlyOne

                Expect.equal
                    (principals line)
                    [ for number in 12..-1..3 -> $"tag-{number:D2}", int64 number ]
                    "Largest first"

                Expect.equal (line.GetProperty("otherPrincipals").GetInt32()) 2 "The others"
                Expect.equal (line.GetProperty("count").GetInt64()) 78L "All are in the total"
            }

            test "one busy endpoint leaves a person full lines for the others" {
                use writer = new StringWriter()
                use log = new BoundedLog(clock (), writer)

                for _ in 1..1000 do
                    send log "/api/case.list" (signedIn "tag")

                Expect.equal (parsed writer).Length BoundedLog.PerPersonKind "One kind's lines"
                send log "/api/case.get" (signedIn "tag")
                Expect.equal (parsed writer).Length (BoundedLog.PerPersonKind + 1) "Another"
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
