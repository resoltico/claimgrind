module ClaimGrind.AcceptanceTests.PublishedDiagnosticTests

open System
open System.IO
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Npgsql
open ClaimGrind.Wire
open Expecto

let private qualify () =
    task {
        use fixture = new PublishedFixture.Fixture()
        do! fixture.Start()
        let canary = "private-storage-" + Guid.NewGuid().ToString("N").Substring(0, 16)

        let connectionString =
            File.ReadAllText(Path.Combine(fixture.Directory, "owner.connection"))

        use source = NpgsqlDataSource.Create connectionString
        use! connection = source.OpenConnectionAsync()

        use identity =
            new NpgsqlCommand("SELECT installation_id FROM claimgrind.installation", connection)

        let! installation = identity.ExecuteScalarAsync()
        let installation = unbox<Guid> installation

        let sql value =
            task {
                use command = new NpgsqlCommand(value, connection) in
                let! _ = command.ExecuteNonQueryAsync() in
                return ()
            }

        let! token = fixture.ServiceToken()

        do!
            sql
                $"""ALTER TABLE claimgrind.baseline_identity RENAME TO diagnostic_identity; CREATE FUNCTION claimgrind.diagnostic_failure() RETURNS text LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION '{canary}' USING DETAIL='provider-{canary}',HINT='path-{canary}',ERRCODE='XX000'; END; $$; CREATE VIEW claimgrind.baseline_identity AS SELECT claimgrind.diagnostic_failure() AS identifier,script_sha256 FROM claimgrind.diagnostic_identity; GRANT SELECT ON claimgrind.baseline_identity TO claimgrind_runtime; GRANT EXECUTE ON FUNCTION claimgrind.diagnostic_failure() TO claimgrind_runtime"""

        let call () =
            task {
                use request =
                    new HttpRequestMessage(HttpMethod.Post, fixture.Origin + "/api/case.get")

                request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", token)
                request.Headers.Add("ClaimGrind-Contract", ContractIdentity.value)
                request.Headers.Add("ClaimGrind-Representation", "DATA")
                request.Headers.Add("ClaimGrind-Installation", installation.ToString("D"))
                request.Headers.Add("X-Correlation-Id", canary)

                let body =
                    JsonSerializer.Serialize
                        {|
                            target =
                                {|
                                    kind = "REFERENCE"
                                    caseReference = canary
                                |}
                        |}

                request.Content <- new StringContent(body, Encoding.UTF8, "application/json")
                use! response = fixture.Http.SendAsync request
                let! body = response.Content.ReadAsStringAsync()

                Expect.equal
                    (int response.StatusCode)
                    503
                    "A definite temporary store failure uses the declared status"

                use document = JsonDocument.Parse body
                let outcome = document.RootElement.GetProperty "outcome"

                Expect.equal
                    (outcome.GetProperty("kind").GetString())
                    "FAILED"
                    "The fault is definite"

                Expect.equal
                    (outcome.GetProperty("fault").GetProperty("code").GetString())
                    "CORE_STORE_UNAVAILABLE"
                    "The published client can distinguish the typed application fault"

                Expect.isFalse
                    (body.Contains canary)
                    "Provider detail and submitted values never enter the reply"
            }

        let! _ = Task.WhenAll(call (), call ())

        do!
            sql
                "DROP VIEW claimgrind.baseline_identity; ALTER TABLE claimgrind.diagnostic_identity RENAME TO baseline_identity; DROP FUNCTION claimgrind.diagnostic_failure()"

        // The writer checks the target itself: only one of these is a health route as sent.
        let! exact = fixture.WriterStatus "/health/live"
        let! encoded = fixture.WriterStatus "/health/%6cive"

        Expect.equal
            (exact, encoded)
            ("200", "404")
            "The published writer serves exact targets only"

        // The response can arrive before request middleware writes its final log record.
        do! fixture.StopAndCaptureWeb(TimeSpan.FromSeconds 30.)

        let read name =
            File.ReadAllText(Path.Combine(fixture.Directory, name))

        // The writer records requests with actors and storage failures.
        let errors = read "web-writer.stderr"

        let outputs =
            [ "web.stderr"; "web.stdout"; "web-writer.stderr"; "web-writer.stdout" ]
            |> List.map read

        for secret in [ canary; token; connectionString; fixture.Directory ] do
            Expect.isFalse
                (outputs |> List.exists (fun text -> text.Contains secret))
                "No private canary in published front or writer output"

        let entries =
            errors.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            |> Array.map JsonDocument.Parse

        try
            Expect.exists
                entries
                (fun value ->
                    let found, gate = value.RootElement.TryGetProperty("gate") in
                    found && gate.GetString() = "TARGET_REJECTED")
                "The refused target is logged with its cause"

            let requests =
                entries
                |> Array.filter (fun value ->
                    let found, endpoint = value.RootElement.TryGetProperty("endpoint") in
                    found && endpoint.GetString() = "case.get")

            Expect.equal requests.Length 2 "Both concurrent reads have owned log records"

            let correlations =
                requests
                |> Array.map (fun value -> value.RootElement.GetProperty("correlation").GetGuid())
                |> Set.ofArray

            Expect.equal
                correlations.Count
                2
                "Concurrent requests have isolated internal correlations"

            let storage =
                entries
                |> Array.filter (fun value ->
                    let found, kind = value.RootElement.TryGetProperty("kind") in

                    found
                    && kind.GetString() = "storageFailure"
                    && Set.contains
                        (value.RootElement.GetProperty("correlation").GetGuid())
                        correlations)

            Expect.equal
                storage.Length
                2
                "One primary event per failed published attempt, without test subscribers"

            let attempts =
                storage
                |> Array.map (fun value -> value.RootElement.GetProperty("attempt").GetGuid())
                |> Set.ofArray

            Expect.equal attempts.Count 2 "Storage attempt identities are distinct"

            for event in storage do
                let value = event.RootElement

                Expect.equal
                    (value.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq)
                    (set
                        [
                            "kind"
                            "phase"
                            "elapsedMs"
                            "classification"
                            "attempt"
                            "correlation"
                            "dependency"
                        ])
                    "Closed production diagnostic fields"

                Expect.equal
                    (value.GetProperty("dependency").GetString())
                    "Register"
                    "Register failure"

                Expect.equal
                    (value.GetProperty("phase").GetString())
                    "Read"
                    "Original provider phase"

                Expect.equal
                    (value.GetProperty("classification").GetString())
                    "Provider"
                    "Original provider class"

                Expect.contains
                    correlations
                    (value.GetProperty("correlation").GetGuid())
                    "Diagnostic joins its request"
        finally
            entries |> Array.iter _.Dispose()

        fixture.Complete()
    }

[<Tests>]
let tests =
    testCaseAsync
        "published production storage diagnostics are correlated bounded and secret-free"
        (async { do! qualify () |> Async.AwaitTask })

[<Tests>]
let readiness =
    testCaseAsync
        "published readiness retries a canceled individual health probe"
        (async {
            let mutable calls = 0

            use transport =
                { new HttpMessageHandler() with
                    override _.SendAsync(_, _) =
                        calls <- calls + 1

                        if calls = 1 then
                            Task.FromCanceled<HttpResponseMessage>(
                                System.Threading.CancellationToken(true)
                            )
                        else
                            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK))
                }

            use client = new HttpClient(transport, false)

            do!
                PublishedFixture.awaitReady client "https://synthetic.example" (fun () -> false)
                |> Async.AwaitTask

            Expect.equal calls 2 "A failed probe does not consume the whole readiness deadline"
        })
