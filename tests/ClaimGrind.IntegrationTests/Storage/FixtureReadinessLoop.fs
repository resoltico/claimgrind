module ClaimGrind.IntegrationTests.FixtureReadinessLoop

open System
open System.Threading.Tasks
open Expecto
open ClaimGrind.TestSupport

/// Starts the fixture PostgreSQL container repeatedly, as every integration test starts it, and
/// requires every start to become ready. Prints each container replaced for a stalled host
/// forward, with its attempts. Explicitly excluded from verification stages; run by name with
/// CLAIMGRIND_READINESS_STARTS=<count> and optionally CLAIMGRIND_READINESS_PARALLEL=<workers>.
[<Tests>]
let tests =
    testTask "opt-in fixture readiness loop" {
        match Environment.GetEnvironmentVariable "CLAIMGRIND_READINESS_STARTS" with
        | null -> skiptest "Set CLAIMGRIND_READINESS_STARTS to run the fixture readiness loop."
        | starts ->
            let starts = Int32.Parse(starts, Globalization.CultureInfo.InvariantCulture)

            let workers =
                match Environment.GetEnvironmentVariable "CLAIMGRIND_READINESS_PARALLEL" with
                | null -> 2
                | value -> Int32.Parse(value, Globalization.CultureInfo.InvariantCulture)

            let results = Collections.Concurrent.ConcurrentQueue()
            let mutable next = 0

            let worker () =
                task {
                    while Threading.Interlocked.Increment(&next) <= starts do
                        let! result = PostgresFixture.readinessProbe ()
                        results.Enqueue result
                }

            do! Task.WhenAll(Array.init workers (fun _ -> worker ()))
            let all = List.ofSeq results

            for elapsed: TimeSpan, started in all do
                match started with
                | Error category ->
                    printfn "readiness failed after %.0f ms: %s" elapsed.TotalMilliseconds category
                | Ok replaced ->
                    for id: string, attempts: string list in replaced do
                        printfn
                            "replaced container %s, ready after %.0f ms:"
                            id
                            elapsed.TotalMilliseconds

                        for attempt in attempts do
                            printfn "  %s" attempt

            let seconds =
                all
                |> List.map (fun (elapsed: TimeSpan, _) -> elapsed.TotalSeconds)
                |> List.sort

            let replacements =
                all
                |> List.sumBy (fun (_, started) ->
                    match started with
                    | Ok replaced -> List.length replaced
                    | Error _ -> 0)

            printfn
                "readiness loop: starts=%d workers=%d failed=%d replaced=%d median=%.2fs max=%.2fs"
                all.Length
                workers
                (all |> List.filter (fun (_, started) -> Result.isError started) |> List.length)
                replacements
                seconds[seconds.Length / 2]
                (List.last seconds)

            Expect.all
                all
                (fun (_, started) -> Result.isOk started)
                "Every fixture start became ready"
    }
