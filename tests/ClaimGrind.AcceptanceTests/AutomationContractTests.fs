module ClaimGrind.AcceptanceTests.AutomationContractTests

open System
open System.IO
open System.Text
open System.Text.Json
open Expecto

let private qualify python =
    task {
        use fixture = new PublishedFixture.Fixture()
        do! fixture.Start()
        CliCalls.setup fixture
        let! token = fixture.ServiceToken()

        let descriptor =
            {|
                root = fixture.Root
                origin = fixture.Origin
                backend = fixture.Backend
                directory = fixture.Directory
                cli = fixture.Cli
                environment = fixture.Environment
                token = token
                outsider = CliCalls.interactiveEnvironment fixture "synthetic-outsider" "valid"
                editor = CliCalls.interactiveEnvironment fixture "synthetic-editor" "valid"
                steward = CliCalls.interactiveEnvironment fixture "synthetic-steward" "valid"
            |}

        let consumer =
            Path.Combine(
                fixture.Root,
                "tests",
                "ClaimGrind.AcceptanceTests",
                "AutomationContract",
                "consumer.py"
            )

        let start = PublishedProcesses.start python [ "-I"; consumer ] fixture.Environment
        start.RedirectStandardInput <- true

        let report (stdout: byte array) (stderr: byte array) =
            if stdout.Length > 0 then
                Console.Write(Encoding.UTF8.GetString stdout)

            if stderr.Length > 0 then
                Console.Error.Write(Encoding.UTF8.GetString stderr)

        let result =
            try
                PublishedProcesses.run
                    240_000
                    start
                    (Some(JsonSerializer.SerializeToUtf8Bytes descriptor))
            with :? ClaimGrind.TestSupport.BoundedProcessFailure as failure ->
                report failure.StandardOutput failure.StandardError
                reraise ()

        report result.StandardOutput result.StandardError
        Expect.equal result.ExitCode 0 "Independent consumer completed against the published build"
        fixture.Complete()
    }

[<Tests>]
let tests =
    match Environment.GetEnvironmentVariable "CLAIMGRIND_AUTOMATION_CONSUMER_PYTHON" with
    | null -> testList "independent automation contract" []
    | python ->
        testCaseAsync
            "published independent automation contract"
            (async { do! qualify python |> Async.AwaitTask })
