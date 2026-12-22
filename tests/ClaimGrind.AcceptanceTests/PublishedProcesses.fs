module internal ClaimGrind.AcceptanceTests.PublishedProcesses

open System
open ClaimGrind.TestSupport
open System.Diagnostics
open System.Collections.Generic
open System.IO
open System.Threading
open Expecto

let start executable arguments (environment: IReadOnlyDictionary<string, string>) =
    let value =
        ProcessStartInfo(
            executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    ClaimGrind.TestSupport.CliProcessEnvironment.clearInherited value

    for argument in arguments do
        value.ArgumentList.Add argument

    for pair in environment do
        value.Environment[pair.Key] <- pair.Value

    value.Environment["DOTNET_NOLOGO"] <- "1"
    value.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] <- "1"
    value

let run timeout value input =
    ClaimGrind.TestSupport.BoundedProcess.run value input 1_048_576 timeout

let private retainPublishFailure directory name stdout stderr =
    Directory.CreateDirectory(
        directory,
        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
    )
    |> ignore

    FixtureFiles.write directory ("publish-" + name + ".stdout") stdout |> ignore
    FixtureFiles.write directory ("publish-" + name + ".stderr") stderr |> ignore
    Console.Error.WriteLine("Publish diagnostics retained privately: " + directory)

/// The development publication form of each published project. The CLI keeps its native host;
/// the server matches the container payload, which `dotnet` starts without a native host.
let publication name : ThirdPartyNoticeAssets.Publication =
    {
        Rid = None
        Entry =
            if name = "ClaimGrind.Cli" then
                ThirdPartyNoticeAssets.Entry.AppHost
            else
                ThirdPartyNoticeAssets.Entry.ManagedOnly
    }

let publish root directory name =
    let output = Path.Combine(directory, name)

    let args =
        [
            "publish"
            Path.Combine(root, "src", name, name + ".fsproj")
            "--configuration"
            "Release"
            "--no-build"
            "--no-restore"
            "--output"
            output
            if (publication name).Entry = ThirdPartyNoticeAssets.Entry.ManagedOnly then
                "-p:UseAppHost=false"
        ]

    let result =
        try
            run 120_000 (start "dotnet" args (Dictionary<string, string>())) None
        with :? ClaimGrind.TestSupport.BoundedProcessFailure as failure ->
            ClaimGrind.TestSupport.FixtureDisposal.afterFailure
                failure
                [
                    fun () ->
                        retainPublishFailure
                            directory
                            name
                            failure.StandardOutput
                            failure.StandardError
                ]

            reraise ()

    try
        Expect.equal
            result.ExitCode
            0
            ("Publish "
             + name
             + "; build the current Release inputs first. Private failure diagnostics: "
             + directory)
    with failure ->
        ClaimGrind.TestSupport.FixtureDisposal.afterFailure
            failure
            [
                fun () ->
                    retainPublishFailure directory name result.StandardOutput result.StandardError
            ]

    ThirdPartyNotices.qualify root output name (publication name) |> ignore

    if name = "ClaimGrind.Cli" then
        Expect.isEmpty
            (ClaimGrind.TestSupport.PublishedClientClosure.violations output)
            "Published CLI excludes server assemblies and resolved dependencies"

    Path.Combine(output, ThirdPartyNoticeAssets.assemblyName root name + ".dll")

// Each fixture owns a writable copy because published-asset tests deliberately damage their copy.
let private fixturePayloads =
    lazy
        let root = RepositoryRoot.find ()
        let directory = FixtureFiles.directory ()

        let timer = Stopwatch.StartNew()
        let cli = publish root directory "ClaimGrind.Cli"
        let server = publish root directory "ClaimGrind.Server"
        Console.WriteLine($"Acceptance publication: {timer.Elapsed.TotalSeconds:F2}s")
        AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> Directory.Delete(directory, true))
        cli, server

let fixturePayload directory =
    let copy (binary: string) =
        let source = Path.GetDirectoryName binary |> nonNull
        let target = Path.Combine(directory, Path.GetFileName source)
        Directory.CreateDirectory target |> ignore

        for file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories) do
            let destination = Path.Combine(target, Path.GetRelativePath(source, file))

            Directory.CreateDirectory(Path.GetDirectoryName destination |> nonNull)
            |> ignore

            File.Copy(file, destination)
            File.SetUnixFileMode(destination, File.GetUnixFileMode file)

        Path.Combine(target, Path.GetFileName binary)

    let cli, server = fixturePayloads.Value
    copy cli, copy server

let publicationFailure () =
    let directory = FixtureFiles.directory ()

    try
        Expect.throws
            (fun () ->
                publish (Path.Combine(directory, "missing-source")) directory "ClaimGrind.Missing"
                |> ignore)
            "The missing owned project cannot be published"

        let stdout = Path.Combine(directory, "publish-ClaimGrind.Missing.stdout")
        let stderr = Path.Combine(directory, "publish-ClaimGrind.Missing.stderr")
        let files = [ stdout; stderr ]

        for path in files do
            Expect.isTrue (File.Exists path) "Each bounded output stream is retained"

            Expect.isLessThanOrEqual
                (FileInfo(path).Length)
                1_048_576L
                "Existing process output bound remains in force"

            Expect.equal
                (File.GetUnixFileMode path)
                (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                "Publish diagnostics are private files"

        Expect.isGreaterThan
            (files |> List.sumBy (fun path -> FileInfo(path).Length))
            0L
            "The actual failed SDK invocation leaves actionable evidence"

        Expect.stringContains
            (files |> List.map File.ReadAllText |> String.concat "\n")
            "MSB1009"
            "The missing-project refusal is retained without requiring a database fixture"
    finally
        Directory.Delete(directory, true)

let serviceCaptureMetadata (captured: ClaimGrind.TestSupport.ServiceProcessSnapshot) =
    let metadata (log: ClaimGrind.TestSupport.ServiceLogSnapshot) =
        {|
            totalBytes = log.TotalBytes
            retainedBytes = log.Bytes.Length
            truncated = log.Truncated
            complete = log.Complete
        |}

    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes
        {|
            stdout = metadata captured.StandardOutput
            stderr = metadata captured.StandardError
            cleanupSucceeded = captured.CleanupSucceeded
        |}

[<System.Runtime.InteropServices.DllImport("libc", EntryPoint = "geteuid")>]
extern uint32 private effectiveUserId()

[<System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getegid")>]
extern uint32 private effectiveGroupId()

/// The front and writer run as this user in the fixture, so the writer admits it as its peer.
let currentUser () = effectiveUserId ()

/// The fixture front's group, which the writer requires with its user.
let currentGroup () = effectiveGroupId ()

/// One owned published service process and its captured logs.
type private Service(arguments, environment, directory, logPrefix: string) =
    let child =
        new ClaimGrind.TestSupport.OwnedServiceProcess(
            start "dotnet" arguments environment,
            8_388_608,
            1_048_576
        )

    member _.HasExited = child.HasExited
    member _.Id = child.Id
    /// What the process has written to standard error so far.
    member _.Errors = child.Errors.Bytes

    member _.Signal() =
        let signal =
            start "kill" [ "-TERM"; string child.Id ] (Dictionary<string, string>())

        let result = run 5000 signal None
        Expect.equal result.ExitCode 0 ("Signal only the owned published " + logPrefix + " process")

    member _.WaitForExit(deadline: CancellationToken) =
        task {
            do! child.WaitForExitAsync(deadline)
            return child.ExitCode
        }

    /// Writes the logs beside the fixture and returns what the process wrote to standard error.
    member _.Capture() =
        try
            let captured = child.Stop()

            FixtureFiles.write directory (logPrefix + ".stdout") captured.StandardOutput.Bytes
            |> ignore

            FixtureFiles.write directory (logPrefix + ".stderr") captured.StandardError.Bytes
            |> ignore

            let metadata = serviceCaptureMetadata captured

            metadata |> FixtureFiles.write directory (logPrefix + ".capture.json") |> ignore

            match Environment.GetEnvironmentVariable "CLAIMGRIND_TEST_REPORT_DIRECTORY" with
            | null -> ()
            | report ->
                let captures = Path.Combine(report, "service-captures")

                Directory.CreateDirectory(
                    captures,
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                )
                |> ignore

                FixtureFiles.write captures (Guid.NewGuid().ToString("N") + ".json") metadata
                |> ignore

            Expect.isTrue
                captured.CleanupSucceeded
                ("Owned published " + logPrefix + " shutdown completes within its cleanup bound")

            Expect.isTrue
                (captured.StandardOutput.Complete && captured.StandardError.Complete)
                ("Owned published " + logPrefix + " logs drain to EOF before capture completes")

            captured.StandardError.Bytes
        finally
            (child :> IDisposable).Dispose()

/// The published Web service as deployed: the writer (`serve-writer`) on a private Unix socket
/// and the HTTPS front (`serve`) relaying to it. Front logs use `logPrefix`; writer logs append
/// `-writer`.
type Web(binary, environment: IReadOnlyDictionary<string, string>, directory, ?logPrefix: string) =
    let logPrefix = defaultArg logPrefix "web"
    // Unix socket paths are short; each instance owns its socket directory.
    let socketDirectory = Directory.CreateTempSubdirectory "cgw-"
    let socket = Path.Combine(socketDirectory.FullName, "writer.sock")
    // The directory is the test user's alone (0700), as the private health socket requires.
    let healthSocket = Path.Combine(socketDirectory.FullName, "health.sock")

    let settings =
        let values = Dictionary<string, string>()

        for pair in environment do
            values[pair.Key] <- pair.Value

        values["CLAIMGRIND_WRITER_SOCKET"] <- socket
        values["CLAIMGRIND_WRITER_HEALTH_SOCKET"] <- healthSocket
        values["CLAIMGRIND_WRITER_PEER_UID"] <- string (currentUser ())
        values["CLAIMGRIND_WRITER_PEER_GID"] <- string (currentGroup ())
        values :> IReadOnlyDictionary<string, string>

    let writer =
        new Service([ binary; "serve-writer" ], settings, directory, logPrefix + "-writer")

    let listened =
        let deadline = Stopwatch.StartNew()

        while not (File.Exists socket || writer.HasExited)
              && deadline.Elapsed < TimeSpan.FromSeconds 60. do
            Thread.Sleep 50

        File.Exists socket

    let front = new Service([ binary; "serve" ], settings, directory, logPrefix)

    member _.WriterSocket = socket
    member _.HealthSocket = healthSocket
    member _.Settings = settings

    /// The fixture's front shares the writer's user, which the writer reports once it starts.
    /// Call once the service is ready.
    member _.RequireSharedUserReported() =
        let deadline = Stopwatch.StartNew()

        let reported () =
            (Text.Encoding.UTF8.GetString writer.Errors)
                .Contains("\"event\":\"PEER_SHARES_WRITER_USER\"", StringComparison.Ordinal)

        while not (reported ()) && deadline.Elapsed < TimeSpan.FromSeconds 5. do
            Thread.Sleep 50

        Expect.isTrue listened "The writer listened before it was ready"
        Expect.isTrue (reported ()) "A writer whose peer is its own user reports it"

    member _.HasExited = writer.HasExited || front.HasExited

    /// Run `probe` as the writer's container does, with the writer's settings: exit code and output.
    member _.Probe(target: string) =
        let result = run 60_000 (start "dotnet" [ binary; "probe"; target ] settings) None
        result.ExitCode, Text.Encoding.UTF8.GetString result.StandardOutput

    /// What the writer has written to standard error so far.
    member _.WriterErrors = Text.Encoding.UTF8.GetString writer.Errors

    /// Stop the writer first so it drains in-flight work while the front still relays replies.
    member _.RequestStop() = writer.Signal()

    member _.WaitForExit(bound: TimeSpan) =
        task {
            use deadline = new CancellationTokenSource(bound)
            let! written = writer.WaitForExit deadline.Token

            if not front.HasExited then
                front.Signal()

            let! relayed = front.WaitForExit deadline.Token
            return if written <> 0 then written else relayed
        }

    interface IDisposable with
        member _.Dispose() =
            try
                try
                    front.Capture() |> ignore
                finally
                    writer.Capture() |> ignore
            finally
                socketDirectory.Delete true
