module ClaimGrind.Tests.RuntimeProcessTests

open ClaimGrind.CommandLine

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text.Json
open System.Threading.Tasks
open Expecto
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Wire
open ClaimGrind.Server

let private invokeWith environment arguments =
    task {
        let assembly = Assembly.GetExecutingAssembly().Location

        let config =
            ProcessStartInfo(
                "dotnet",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        for argument in
            [
                "exec"
                "--runtimeconfig"
                (Path.ChangeExtension(assembly, ".runtimeconfig.json"))
                "--depsfile"
                (Path.ChangeExtension(assembly, ".deps.json"))
                typeof<WebStartupProblem>.Assembly.Location
            ]
            @ arguments do
            config.ArgumentList.Add argument

        for key in
            config.Environment.Keys
            |> Seq.filter (fun key -> key.StartsWith("CLAIMGRIND_", StringComparison.Ordinal))
            |> Seq.toList do
            config.Environment.Remove key |> ignore

        for key, value in environment do
            config.Environment[key] <- value

        use child =
            Process.Start(config)
            |> Option.ofObj
            |> Option.defaultWith (fun () -> failtest "Host process did not start")

        try
            let output = child.StandardOutput.ReadToEndAsync()
            let errors = child.StandardError.ReadToEndAsync()
            do! child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 20.)
            let! output = output
            let! errors = errors
            return child.ExitCode, output, errors
        finally
            if not child.HasExited then
                child.Kill(true)
    }

let private invoke =
    invokeWith [ "CLAIMGRIND_CONNECTION_FILE", "/private/missing-configuration-free-witness" ]

[<Tests>]
let tests =
    testList
        "host metadata and typed diagnostics"
        [
            testCaseAsync
                "actual host discovery remains configuration-free after runtime wrapper removal"
                (async {
                    let! version, output, errors = invoke [ "version" ] |> Async.AwaitTask
                    Expect.equal version 0 "Version opens no configured runtime"
                    Expect.equal errors "" "No startup/private input diagnostics"
                    use json = JsonDocument.Parse output

                    Expect.equal
                        (json.RootElement.GetProperty("version").GetString())
                        BuildIdentity.current.Version
                        "Compiled authoritative version"

                    let! help, output, errors = invoke [ "help" ] |> Async.AwaitTask
                    Expect.equal help 0 "Help opens no configured runtime"
                    Expect.equal errors "" "Help needs no provider"

                    Expect.stringContains output "serve" "Supported invocation is documented"

                    Expect.isFalse
                        (output.Contains "missing-configuration-free-witness")
                        "Private configuration values are not read or displayed"
                })
            testCaseAsync
                "host router and both help forms use the declared commands and probes"
                (async {
                    let declarations =
                        ClaimGrind.Server.Program.commands
                        |> List.filter (fun command -> not command.Internal)

                    let expected = declarations |> List.map _.Name
                    let! status, text, errors = invoke [ "help" ] |> Async.AwaitTask
                    Expect.equal (status, errors) (0, "") "Human help succeeds on stdout"

                    let names =
                        text.Split('\n')
                        |> Array.filter (fun line ->
                            line.StartsWith("  claimgrind-server ", StringComparison.Ordinal))
                        |> Array.map (fun line -> line.Trim().Split(' ')[1])
                        |> Array.toList

                    Expect.equal names expected "Text help contains exactly the public declarations"
                    let! status, json, errors = invoke [ "help"; "--json" ] |> Async.AwaitTask
                    Expect.equal (status, errors) (0, "") "JSON help succeeds on stdout"
                    use help = JsonDocument.Parse json

                    let names =
                        help.RootElement.GetProperty("commands").EnumerateArray()
                        |> Seq.map (fun command ->
                            command.GetProperty("name").GetString() |> nonNull)
                        |> List.ofSeq

                    Expect.equal names expected "JSON help contains exactly the public declarations"
                    let expectedProbes = HostPaths.health |> List.map _.Name

                    let probes =
                        help.RootElement.GetProperty("probes").EnumerateArray()
                        |> Seq.map (fun probe -> probe.GetProperty("name").GetString() |> nonNull)
                        |> List.ofSeq

                    Expect.equal probes expectedProbes "JSON help names every probe"
                    let! _, serve, _ = invoke [ "serve"; "--help" ] |> Async.AwaitTask
                    Expect.equal serve text "Serve and general help share the same probe list"

                    for declaration in declarations do
                        Expect.equal
                            (ClaimGrind.Server.Program.tryCommand declaration.Name
                             |> Option.map _.Target)
                            (Some declaration.Target)
                            "Every declaration resolves through the router"

                    let! exit, response, _ = invoke [ "undeclared-probe" ] |> Async.AwaitTask
                    Expect.equal exit 64 "The router rejects an undeclared command"
                    use usage = JsonDocument.Parse response

                    Expect.equal
                        (usage.RootElement.GetProperty("issue").GetProperty("kind").GetString())
                        "UNKNOWN_COMMAND"
                        "Undeclared commands use structured usage"
                })
            testCaseAsync
                "empty serve environment reports every required setting"
                (async {
                    let! status, output, errors = invokeWith [] [ "serve" ] |> Async.AwaitTask

                    Expect.equal
                        (status, output)
                        (78, "")
                        "Configuration failure is sent exclusively to stderr"

                    use fault = JsonDocument.Parse errors

                    Expect.equal
                        (fault.RootElement.GetProperty("kind").GetString())
                        "STARTUP_FAILURE"
                        "Declared envelope"

                    let problems =
                        fault.RootElement.GetProperty("problems").EnumerateArray()
                        |> Seq.map (fun problem ->
                            problem.GetProperty("setting").GetString() |> nonNull,
                            problem.GetProperty("code").GetString())
                        |> List.ofSeq

                    Expect.equal
                        (Set.ofList problems)
                        (WebSettings.required
                         |> List.map (fun setting -> WebSettings.token setting, "SETTING_REQUIRED")
                         |> Set.ofList)
                        "Every missing setting is present"

                    Expect.equal
                        problems.Length
                        WebSettings.required.Length
                        "Each missing setting occurs once"
                })
            testCaseAsync
                "serve accumulates relative certificate path with malformed binding settings"
                (async {
                    let! status, stdout, stderr =
                        invokeWith
                            [
                                "CLAIMGRIND_WEB_CERTIFICATE_PATH", "relative.pfx"
                                "CLAIMGRIND_WEB_ORIGIN", "not-an-origin"
                                "CLAIMGRIND_WEB_LISTEN_PORT", "invalid"
                            ]
                            [ "serve" ]
                        |> Async.AwaitTask

                    Expect.equal (status, stdout) (78, "") "Startup problems use stderr"
                    use fault = JsonDocument.Parse stderr

                    let problems =
                        fault.RootElement.GetProperty("problems").EnumerateArray()
                        |> Seq.map (fun issue ->
                            issue.GetProperty("setting").GetString(),
                            issue.GetProperty("code").GetString())
                        |> Set.ofSeq

                    for problem in
                        [
                            "CLAIMGRIND_WEB_CERTIFICATE_PATH", "SETTING_INVALID"
                            "CLAIMGRIND_WEB_ORIGIN", "ORIGIN_INVALID"
                            "CLAIMGRIND_WEB_LISTEN_PORT", "SETTING_INVALID"
                        ] do
                        Expect.contains
                            problems
                            problem
                            "Independent path and binding errors are accumulated"
                })
            testCase "every host path has exactly one route and a nonempty log name" (fun () ->
                let paths = HostPaths.all |> List.map _.Path
                Expect.equal (Set.ofList paths |> Set.count) paths.Length "Route paths are unique"

                for path in HostPaths.all do
                    Expect.isFalse
                        (String.IsNullOrWhiteSpace path.LogName)
                        "A declared path must be named in logs"

                    Expect.equal
                        (HostPaths.logName path.Path)
                        (Some path.LogName)
                        "The logger uses the same declaration")
            testCase "server setting literals occur only at declaration sites" (fun () ->
                let root = ClaimGrind.TestSupport.RepositoryRoot.find ()
                let source = Path.Combine(root, "src", "ClaimGrind.Server")
                let declarations = set [ "StartupDiagnostics.fs"; "Inputs.fs" ]

                let literal =
                    System.Text.RegularExpressions.Regex("\"" + "CLAIMGRIND_[A-Z0-9_]+" + "\"")

                for path in Directory.EnumerateFiles(source, "*.fs", SearchOption.AllDirectories) do
                    let lines = File.ReadAllLines path

                    for line in lines do
                        if literal.IsMatch(line) then
                            Expect.isTrue
                                (declarations.Contains(Path.GetFileName path)
                                 && not (
                                     line.Contains(
                                         "GetEnvironmentVariable",
                                         StringComparison.Ordinal
                                     )
                                 ))
                                $"Setting names must be declared once: {Path.GetFileName path}")
            testCase "runtime open faults remain typed and encode bounded operator codes" (fun () ->
                let expected =
                    [
                        RuntimeOpenFault.InvalidTransport, "RUNTIME_INVALID_TRANSPORT"
                        RuntimeOpenFault.UnsupportedServer, "RUNTIME_UNSUPPORTED_SERVER"
                        RuntimeOpenFault.UnsupportedDatabase, "RUNTIME_UNSUPPORTED_DATABASE"
                        RuntimeOpenFault.UnsafeRole, "RUNTIME_UNSAFE_ROLE"
                        RuntimeOpenFault.SchemaMismatch, "RUNTIME_SCHEMA_MISMATCH"
                        RuntimeOpenFault.WitnessMismatch, "RUNTIME_WITNESS_MISMATCH"
                        RuntimeOpenFault.InstallationInvalid, "RUNTIME_INSTALLATION_INVALID"
                        RuntimeOpenFault.DataKeyInvalid, "RUNTIME_DATA_KEY_INVALID"
                        RuntimeOpenFault.HeadMismatch, "RUNTIME_HEAD_MISMATCH"
                        RuntimeOpenFault.Unavailable, "RUNTIME_UNAVAILABLE"
                        RuntimeOpenFault.Cancelled, "RUNTIME_CANCELLED"
                    ]

                for fault, code in expected do
                    use json =
                        JsonDocument.Parse(
                            WebStartupDiagnostics.encode [ WebStartupProblem.RuntimeOpen fault ]
                        )

                    Expect.equal
                        (json.RootElement
                            .GetProperty("problems")
                            .[0].GetProperty("code")
                            .GetString())
                        code
                        "No string conversion or string dispatch at the boundary"

                    Expect.equal
                        (json.RootElement.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq)
                        (set [ "kind"; "problems" ])
                        "No provider exception or input fields")
        ]
