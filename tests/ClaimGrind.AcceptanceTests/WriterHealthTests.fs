module ClaimGrind.AcceptanceTests.WriterHealthTests

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json.Nodes
open System.Threading.Tasks
open Expecto

let private pauseId = "10000000-0000-4000-8000-000000000177"

let private administer (fixture: PublishedFixture.Fixture) arguments =
    let result = fixture.Administration arguments
    Expect.equal result.ExitCode 0 ("Published operator command exit for " + List.head arguments)

/// Probes until the answer matches, for at most 20 seconds: observations refresh every two.
let private probeUntil (fixture: PublishedFixture.Fixture) target expected =
    task {
        let deadline = Stopwatch.StartNew()
        let mutable answer = fixture.WriterProbe target

        while answer <> expected && deadline.Elapsed < TimeSpan.FromSeconds 20. do
            do! Task.Delay 500
            answer <- fixture.WriterProbe target

        return answer
    }

let private status (fixture: PublishedFixture.Fixture) path =
    task {
        use! response = fixture.Http.GetAsync(fixture.Origin + path)
        let! body = response.Content.ReadAsByteArrayAsync()
        return int response.StatusCode, body.Length
    }

/// One case opening, as the examples submit it, with a fresh operation.
let private opening (fixture: PublishedFixture.Fixture) =
    let source =
        JsonNode.Parse(File.ReadAllBytes(Path.Combine(fixture.Root, "examples/01-open.json")))
        |> nonNull

    (source["input"] |> nonNull)["operationId"] <- JsonValue.Create(CliCalls.id ())
    Encoding.UTF8.GetBytes(source.ToJsonString())

let private readyWithReasons reasons =
    let tokens = reasons |> List.map (sprintf "\"%s\"") |> String.concat ","
    let ready = if List.isEmpty reasons then "true" else "false"
    (if List.isEmpty reasons then 0 else 3), $"{{\"ready\":{ready},\"reasons\":[{tokens}]}}\n"

let private pausedWriter () =
    task {
        use fixture = new PublishedFixture.Fixture()
        do! fixture.Start()
        CliCalls.setup fixture
        let ready = readyWithReasons []

        let! started = probeUntil fixture "started" ready
        Expect.equal started ready "The started writer answers on its private socket"
        let! open' = probeUntil fixture "ready" ready
        Expect.equal open' ready "An open register is ready"

        for path in [ "/health/started"; "/health/primary"; "/health/recovery"; "/health/identity" ] do
            let! code, _ = status fixture path
            Expect.equal code 404 $"{path} is not public"

        administer fixture [ "maintenance"; "acquire"; "0"; pauseId ]
        let paused = readyWithReasons [ "REGISTER_PAUSED" ]
        let! observed = probeUntil fixture "ready" paused
        Expect.equal observed paused "The private answer names the owner pause"
        let! primary = probeUntil fixture "primary" paused
        Expect.equal primary paused "The register's own target names the pause"
        Expect.equal (fixture.WriterProbe "started") ready "A paused writer stays started"
        let! code, length = status fixture "/health/ready"
        Expect.equal (code, length) (503, 0) "The public answer has a status and no detail"

        // The log names a change within a second of the observation that made it.
        let logged =
            """{"event":"READINESS_CHANGED","ready":false,"reasons":["REGISTER_PAUSED"]}"""

        let deadline = Stopwatch.StartNew()

        while not (fixture.WriterErrors.Contains(logged, StringComparison.Ordinal))
              && deadline.Elapsed < TimeSpan.FromSeconds 5. do
            do! Task.Delay 200

        Expect.stringContains
            fixture.WriterErrors
            logged
            "The writer logs the reason once it changes"

        // A paused register does not keep the writer or the front from starting.
        // Public readiness fails while paused, so wait for the front's own liveness.
        do! fixture.RestartWebUntil "/health/live"
        let! restarted = probeUntil fixture "ready" paused
        Expect.equal restarted paused "A restarted writer starts and names the pause"
        let! live = status fixture "/health/live"
        Expect.equal live (200, 0) "The restarted front answers"

        // The point of a started writer: a write reaches it and gets the paused refusal.
        let refused =
            CliCalls.run fixture fixture.Environment (opening fixture) 2
            |> CliCalls.require "REJECTED"

        Expect.equal
            (refused.GetProperty("code").GetString())
            "REGISTER_MAINTENANCE"
            "A write while paused gets the paused refusal"

        administer fixture [ "maintenance"; "resume"; "1"; pauseId ]
        let! resumed = probeUntil fixture "ready" ready
        Expect.equal resumed ready "Resuming clears the reason"
        let! code, _ = status fixture "/health/ready"
        Expect.equal code 200 "The public answer follows"

        CliCalls.run fixture fixture.Environment (opening fixture) 0
        |> CliCalls.require "ACCEPTED"
        |> ignore

        fixture.Complete()
    }

[<Tests>]
let tests =
    testList
        "writer health"
        [
            testCaseAsync
                "a paused writer starts, stays started and names the pause privately"
                (async { do! pausedWriter () |> Async.AwaitTask })
        ]
