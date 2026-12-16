module ClaimGrind.Tests.Publication.PublicationTests

open ClaimGrind.CommandLine
open System
open System.IO
open System.Reflection
open System.Diagnostics
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading.Tasks
open ClaimGrind.Wire
open ClaimGrind.TestSupport
open Expecto

let private root = RepositoryRoot.find ()

let private publishedClosure () =
    let directory = Directory.CreateTempSubdirectory("claimgrind-client-closure-")

    try
        let dependencies = Path.Combine(directory.FullName, "claimgrind.deps.json")
        File.WriteAllText(dependencies, "{\"libraries\":{}}")

        let check () =
            ClaimGrind.TestSupport.PublishedClientClosure.violations directory.FullName

        Expect.isEmpty (check ()) "A clean synthetic deliverable is admitted"
        let source = typeof<ClaimGrind.Application.IBusinessCalendar>.Assembly.Location
        let target = Path.Combine(directory.FullName, Path.GetFileName source)
        File.Copy(source, target)

        Expect.equal
            (check ())
            [ "ClaimGrind.Application" ]
            "A real compiled server assembly is rejected"

        File.Delete target
        let records = Path.Combine(AppContext.BaseDirectory, "ClaimGrind.RecordFormat.dll")
        File.Copy(records, Path.Combine(directory.FullName, Path.GetFileName records))

        Expect.equal
            (check ())
            [ "ClaimGrind.RecordFormat" ]
            "A copied storage assembly is rejected"


    finally
        directory.Delete true

let private expectedRid =
    Environment.GetEnvironmentVariable "CLAIMGRIND_EXPECTED_RID" |> Option.ofObj

/// When CI names the qualified platform, the test runtime itself must be that native platform.
let private requireExpectedPlatform () =
    expectedRid
    |> Option.iter (fun rid ->
        let target = ReleaseTargets.find rid

        Expect.equal
            RuntimeInformation.RuntimeIdentifier
            rid
            "The qualifying .NET runtime is the expected RID"

        Expect.equal
            (string RuntimeInformation.ProcessArchitecture)
            target.Architecture
            "The qualifying process runs on the expected CPU"

        Expect.equal
            (string RuntimeInformation.OSArchitecture)
            target.Architecture
            "The operating system reports the expected native CPU")

[<NoComparison; NoEquality>]
type private Runner =
    {
        Directory: string
        Run:
            int
                -> Map<string, string>
                -> byte array option
                -> string
                -> string list
                -> BoundedProcessResult
    }

let private runner directory =
    let runIn expected (environment: Map<string, string>) input executable arguments =
        let start =
            ProcessStartInfo(
                executable,
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = Option.isSome input
            )

        CliProcessEnvironment.clearInherited start
        CliProcessEnvironment.isolateProfile start directory

        for argument in arguments do
            start.ArgumentList.Add argument

        for KeyValue(name, value) in environment do
            start.Environment[name] <- value

        let result =
            try
                BoundedProcess.run start input 1_048_576 120000
            with :? BoundedProcessFailure as failure ->
                File.WriteAllBytes(Path.Combine(directory, "last.stdout"), failure.StandardOutput)
                File.WriteAllBytes(Path.Combine(directory, "last.stderr"), failure.StandardError)
                reraise ()

        File.WriteAllBytes(Path.Combine(directory, "last.stdout"), result.StandardOutput)
        File.WriteAllBytes(Path.Combine(directory, "last.stderr"), result.StandardError)

        Expect.equal
            result.ExitCode
            expected
            ("Native CLI exit status: " + Encoding.UTF8.GetString result.StandardError)

        result

    { Directory = directory; Run = runIn }

let private privateDirectory parent name =
    Directory.CreateDirectory(
        Path.Combine(parent, name),
        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
    )
    |> ignore

    Path.Combine(parent, name)

/// Offline discovery and argument handling through the native executable.
let private offlineDiscovery (runner: Runner) executable =
    let runWithExit expected executable arguments =
        runner.Run expected Map.empty None executable arguments

    let run executable arguments =
        (runWithExit 0 executable arguments).StandardOutput

    use version =
        JsonDocument.Parse((run executable [ "version"; "--json" ]).AsMemory())

    Expect.equal
        (version.RootElement.GetProperty("product").GetString())
        "ClaimGrind"
        "The native apphost executes real version discovery"

    let help = run executable [ "help"; "case"; "open" ] |> Encoding.UTF8.GetString

    Expect.stringContains
        help
        "claimgrind case open"
        "Offline command help executes from the publication"

    let schema =
        run executable [ "schema"; "operation.execute"; "request" ]
        |> Encoding.UTF8.GetString

    use parsedSchema = JsonDocument.Parse schema

    Expect.equal
        parsedSchema.RootElement.ValueKind
        JsonValueKind.Object
        "The published schema is JSON"

    Expect.stringContains
        schema
        "\"operationId\""
        "The mutation schema retains its identity contract"

    let reminderHelp =
        run executable [ "help"; "reminder"; "list" ] |> Encoding.UTF8.GetString

    Expect.stringContains
        reminderHelp
        "[--case-id "
        "Published reminder syntax retains its optional named ID selector"

    use reminderJson =
        JsonDocument.Parse(
            (run executable [ "help"; "reminder"; "list"; "--format=json" ]).AsMemory()
        )

    let reminderOperation = reminderJson.RootElement.GetProperty("operations")[0]

    Expect.stringContains
        (reminderOperation.GetProperty("synopsis").GetString() |> nonNull)
        "[--case-id "
        "Published machine help includes the same selector"

    let reminderSchema =
        run executable [ "schema"; "reminder.list"; "request" ]
        |> Encoding.UTF8.GetString

    Expect.stringContains
        reminderSchema
        "\"caseId\""
        "Published request discovery still exposes the typed selector"

    for arguments, expected in
        [
            [ "--text"; "-h" ], "-h"
            [ "--text=-h" ], "-h"
            [ "--text=--help" ], "--help"
        ] do
        use literal =
            JsonDocument.Parse(
                (run executable ([ "people"; "list"; "--dry-run" ] @ arguments)).AsMemory()
            )

        Expect.equal
            (literal.RootElement.GetProperty("endpoint").GetString())
            "people.list"
            "Published executable help detection does not steal named values"

        Expect.equal
            (literal.RootElement.GetProperty("input").GetProperty("text").GetString())
            expected
            "The published actual command retains acquired data"

    for alias in [ "-h"; "--help" ] do
        let help = run executable [ "people"; "list"; alias ] |> Encoding.UTF8.GetString

        Expect.stringContains
            help
            "claimgrind people list"
            "Standalone help aliases remain offline discovery"

        let literal = runWithExit 64 executable [ "case"; "get"; "--dry-run"; "--"; alias ]

        Expect.isEmpty literal.StandardOutput "A malformed literal produces no command result"

        Expect.stringContains
            (Encoding.UTF8.GetString literal.StandardError)
            ("Invalid value " + alias + " for CASE-REFERENCE.")
            "The published terminator preserves the literal for reference validation"

    use selected =
        JsonDocument.Parse(
            (run executable [ "case"; "get"; "--dry-run"; "--"; "cc-0000-0000-0000-0000-98" ])
                .AsMemory()
        )

    Expect.equal
        (selected.RootElement
            .GetProperty("input")
            .GetProperty("target")
            .GetProperty("caseReference")
            .GetString())
        "cc-0000-0000-0000-0000-98"
        "The published argv boundary preserves a valid generated selector"

    use draft =
        JsonDocument.Parse(
            (run
                executable
                [
                    "note"
                    "add"
                    "--dry-run"
                    "--text=--urgent"
                    "--"
                    "CC-9972-G2K9-JWYG-ZP0E-72"
                ])
                .AsMemory()
        )

    let input = draft.RootElement.GetProperty("input")

    Expect.equal
        (input.GetProperty("binding").GetProperty("target").GetProperty("caseReference").GetString())
        "CC-9972-G2K9-JWYG-ZP0E-72"
        "Published offline preparation preserves the selected case"

    Expect.equal
        (input.GetProperty("inputs").GetProperty("input:noteText").GetString())
        "--urgent"
        "Published offline preparation preserves an assigned option-looking value"


let private contextFrame =
    Encoding.UTF8.GetBytes "{\"endpoint\":\"context\",\"input\":{}}"

let private remoteSettings (remote: SyntheticRemote.Remote) mode =
    Map.ofList
        [
            "CLAIMGRIND_SERVICE_URL", remote.Service.AbsoluteUri
            "CLAIMGRIND_OIDC_ISSUER", remote.Issuer.AbsoluteUri
            "CLAIMGRIND_OIDC_CLIENT_ID", SyntheticRemote.clientId
            "CLAIMGRIND_CLI_AUTH_MODE", mode
            "CLAIMGRIND_CLI_OIDC_TRUST_ROOT_FILE", remote.TrustRoot
            "CLAIMGRIND_CLI_SERVICE_TRUST_ROOT_FILE", remote.TrustRoot
        ]
    |> if mode = "automation" then
           Map.add "CLAIMGRIND_OIDC_CLIENT_SECRET_FILE" remote.Secret
       else
           id

/// The local failure code of a `call` frame, during sign-in preparation or service delivery.
let private localFailure preparation (result: BoundedProcessResult) =
    use frame = JsonDocument.Parse(result.StandardOutput.AsMemory())
    let outcome = frame.RootElement.GetProperty("result")

    let failure =
        if preparation then
            outcome.GetProperty("preparationFailure").GetProperty("cause")
        else
            outcome

    failure.GetProperty("localFailure").GetProperty("code").GetString() |> nonNull

/// A refused connection never presents the access token to the service.
let private noNewServiceCalls (remote: SyntheticRemote.Remote) before reason =
    Expect.equal (remote.ServiceAuthorizations()).Length before reason

/// Real HTTPS, certificate validation, OIDC discovery, client-credential token acquisition,
/// bearer service delivery and interactive callback-state refusal through the native executable.
let private remoteAccess (runner: Runner) executable =
    let work = privateDirectory runner.Directory "remote"

    (SyntheticRemote.run work (fun remote ->
        task {
            let automation = remoteSettings remote "automation"
            let reply = runner.Run 3 automation (Some contextFrame) executable [ "call" ]

            use frame = JsonDocument.Parse(reply.StandardOutput.AsMemory())

            Expect.equal
                (frame.RootElement.GetProperty("delivery").GetString())
                "DELIVERED"
                "The authenticated request reached the service"

            let failure = frame.RootElement.GetProperty("result").GetProperty("hostFailure")

            Expect.equal
                (failure.GetProperty("code").GetString())
                (HostFailureReason.code SyntheticRemote.serviceFailure)
                "The authenticated service reply reaches the packaged client"

            Expect.isGreaterThanOrEqual
                (remote.TokenRequests())
                1
                "The client-credential grant uses the discovered token endpoint"

            let calls = remote.ServiceAuthorizations()
            Expect.isNonEmpty calls "The packaged client calls the service"

            Expect.allEqual
                calls
                ("Bearer " + SyntheticRemote.accessToken)
                "Every service request carries the acquired access token"

            let tokens = remote.TokenRequests()

            let untrusted =
                automation
                |> Map.add "CLAIMGRIND_CLI_OIDC_TRUST_ROOT_FILE" remote.UnrelatedRoot
                |> Map.add "CLAIMGRIND_CLI_SERVICE_TRUST_ROOT_FILE" remote.UnrelatedRoot

            let refused = runner.Run 3 untrusted (Some contextFrame) executable [ "call" ]

            Expect.equal
                (localFailure true refused)
                "IDENTITY_PROVIDER_UNAVAILABLE"
                "An untrusted issuer certificate is refused"

            Expect.equal (remote.TokenRequests()) tokens "An untrusted issuer receives no secret"
            noNewServiceCalls remote calls.Length "An untrusted issuer yields no service call"

            let wrongHost =
                automation
                |> Map.add
                    "CLAIMGRIND_SERVICE_URL"
                    (UriBuilder(remote.Service, Host = "unlisted.localhost").Uri.AbsoluteUri)

            let mismatched = runner.Run 3 wrongHost (Some contextFrame) executable [ "call" ]

            Expect.equal
                (localFailure false mismatched)
                "SERVICE_UNAVAILABLE"
                "A service certificate for other names is refused"

            noNewServiceCalls remote calls.Length "A certificate for other hosts is refused"
            // The trusted issuer still grants a token; only the service connection is refused.
            let tokens = remote.TokenRequests()

            // A stand-in browser records the sign-in address instead of opening a desktop.
            let browser = privateDirectory work "browser"
            let capture = Path.Combine(work, "sign-in-address")

            for launcher in [ "xdg-open"; "open" ] do
                let script = Path.Combine(browser, launcher)

                File.WriteAllText(
                    script,
                    "#!/bin/sh\nprintf '%s' \"$1\" > \"$SYNTHETIC_BROWSER_CAPTURE\"\n"
                )

                File.SetUnixFileMode(
                    script,
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                )

            let interactive =
                remoteSettings remote "interactive"
                |> Map.add "PATH" browser
                |> Map.add "SYNTHETIC_BROWSER_CAPTURE" capture

            let signIn =
                Task.Run(fun () ->
                    runner.Run 3 interactive (Some contextFrame) executable [ "call" ])

            let deadline = Diagnostics.Stopwatch.StartNew()

            while not (File.Exists capture && FileInfo(capture).Length > 0L)
                  && not signIn.IsCompleted
                  && deadline.Elapsed < TimeSpan.FromSeconds 60. do
                do! Task.Delay 100

            Expect.isTrue
                (File.Exists capture)
                "The packaged client hands the sign-in address to the browser"

            let address = Uri(File.ReadAllText capture)

            Expect.stringStarts
                address.AbsoluteUri
                (remote.Issuer.AbsoluteUri + "/protocol/openid-connect/auth")
                "The sign-in address uses the discovered authorization endpoint"

            let query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery address.Query
            let callback = Uri(string query["redirect_uri"])
            Expect.isTrue callback.IsLoopback "The callback listens on loopback"
            Expect.isNonEmpty (string query["state"]) "The request carries state"

            use client = new Net.Http.HttpClient()

            let! _ =
                client.GetAsync(
                    Uri(callback, "?code=synthetic-code&state=forged-" + string query["state"])
                )

            let! completed = signIn

            Expect.equal
                (localFailure true completed)
                "AUTHENTICATION_FAILED"
                "A forged callback state fails sign-in"

            Expect.equal (remote.TokenRequests()) tokens "A forged callback state redeems no code"
            noNewServiceCalls remote calls.Length "A forged callback state yields no service call"
        }))
        .GetAwaiter()
        .GetResult()

/// Every qualification of a native CLI executable runs the same offline and connected checks.
let private exercise (runner: Runner) executable =
    offlineDiscovery runner executable
    remoteAccess runner executable

let private nativePublication () =
    let rid = RuntimeInformation.RuntimeIdentifier
    requireExpectedPlatform ()

    let directory =
        privateDirectory
            (Path.Combine(root, "artifacts", "verification"))
            ("native-cli-" + Guid.NewGuid().ToString("N"))

    let mutable passed = false
    let runner = runner directory

    try
        let configuration =
            typeof<ClaimGrind.Cli.RemoteConfiguration>
                .Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()
            |> nonNull
            |> _.Configuration

        let output = Path.Combine(directory, "publish")

        runner.Run
            0
            Map.empty
            None
            "dotnet"
            [
                "publish"
                Path.Combine(root, "src", "ClaimGrind.Cli", "ClaimGrind.Cli.fsproj")
                "--configuration"
                configuration
                "--no-build"
                "--no-restore"
                "--output"
                output
            ]
        |> ignore

        Expect.isEmpty
            (PublishedClientClosure.violations output)
            "The actual publication contains no server dependencies"

        ThirdPartyNotices.qualify
            root
            output
            "ClaimGrind.Cli"
            {
                Rid = None
                Entry = ThirdPartyNoticeAssets.Entry.AppHost
            }
        |> ignore

        exercise runner (Path.Combine(output, "claimgrind"))

        printfn
            "Native CLI publication: RID=%s; configuration=%s; apphost/help/schema/HTTPS/OIDC/notices/source/closure passed."
            rid
            configuration

        passed <- true
    finally
        if passed then
            Directory.Delete(directory, true)
        else
            Console.Error.WriteLine("Native CLI publication evidence retained: " + directory)

/// The exact release directory: checksums, source and one archive per supported target.
let private releaseFiles =
    "SHA256SUMS"
    :: "SOURCE.tar.gz"
    :: (ReleaseTargets.cli |> List.map (_.Rid >> ReleaseTargets.archiveName))
    |> Set.ofList

let private sha256 path =
    use file = File.OpenRead path
    Convert.ToHexStringLower(Security.Cryptography.SHA256.HashData file)

let private requireReleaseSet directory =
    let present =
        Directory.EnumerateFileSystemEntries directory
        |> Seq.map Path.GetFileName
        |> Set.ofSeq

    Expect.equal present releaseFiles "The release directory holds exactly the supported files"

    let listed =
        File.ReadAllLines(Path.Combine(directory, "SHA256SUMS"))
        |> Array.map (fun line ->
            let parts = line.Split("  ")
            Expect.equal parts.Length 2 ("Checksum line format: " + line)
            Expect.isMatch parts[0] "^[0-9a-f]{64}$" "SHA-256 digest"
            parts[1], parts[0])

    let names = listed |> Array.map fst

    Expect.equal
        (Set.ofArray names)
        (Set.remove "SHA256SUMS" releaseFiles)
        "SHA256SUMS lists exactly every published file"

    Expect.equal names.Length (Set.ofArray names).Count "Each file is listed once"

    for name, digest in listed do
        Expect.equal (sha256 (Path.Combine(directory, name))) digest ("Checksum of " + name)

/// Extract regular files and directories only, keeping their recorded modes.
let private extract archive target =
    Directory.CreateDirectory target |> ignore
    use input = File.OpenRead archive

    use gzip =
        new IO.Compression.GZipStream(input, IO.Compression.CompressionMode.Decompress)

    use reader = new Formats.Tar.TarReader(gzip)

    let modes =
        Collections.Generic.Dictionary<string, UnixFileMode>(StringComparer.Ordinal)

    let mutable entry = reader.GetNextEntry()

    while not (isNull entry) do
        let item = nonNull entry
        let name = item.Name.TrimEnd('/')

        let name =
            if name.StartsWith("./", StringComparison.Ordinal) then
                name.Substring 2
            else
                name

        Expect.isFalse
            (Path.IsPathRooted name
             || name.Split('/') |> Array.contains ".."
             || name.Contains '\\')
            ("Archive member stays inside the publication: " + item.Name)

        match item.EntryType with
        | Formats.Tar.TarEntryType.Directory ->
            Directory.CreateDirectory(Path.Combine(target, name)) |> ignore
        | Formats.Tar.TarEntryType.RegularFile
        | Formats.Tar.TarEntryType.V7RegularFile ->
            Expect.isTrue (modes.TryAdd(name, item.Mode)) ("Archive member is unique: " + name)
            let path = Path.Combine(target, name)
            Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore

            use output =
                new FileStream(
                    path,
                    FileStreamOptions(
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        UnixCreateMode = item.Mode
                    )
                )

            (nonNull item.DataStream).CopyTo output
        | other -> failtestf "Archive member %s has unsupported type %A" item.Name other

        entry <- reader.GetNextEntry()

    modes

let private releaseContract rid : ThirdPartyNoticeAssets.Publication =
    {
        Rid = Some rid
        Entry = ThirdPartyNoticeAssets.Entry.AppHost
    }

/// Qualify the actual release archive for the platform this process runs on, then execute it.
let private releaseDistribution distribution () =
    let rid =
        expectedRid
        |> Option.defaultWith (fun () ->
            failtest "CLAIMGRIND_EXPECTED_RID names the native target to qualify")

    requireExpectedPlatform ()
    requireReleaseSet distribution
    ThirdPartyNoticeManifest.sourceComplete root (Path.Combine(distribution, "SOURCE.tar.gz"))

    let directory =
        privateDirectory
            (Path.Combine(root, "artifacts", "verification"))
            ("release-cli-" + Guid.NewGuid().ToString("N"))

    let mutable passed = false

    try
        let archive = Path.Combine(distribution, ReleaseTargets.archiveName rid)
        let output = Path.Combine(directory, "release")
        let modes = extract archive output
        let executable = Path.Combine(output, "claimgrind")

        Expect.isTrue
            (modes["claimgrind"] &&& UnixFileMode.UserExecute = UnixFileMode.UserExecute)
            "The archive records the native host as executable"

        let readable =
            UnixFileMode.UserRead ||| UnixFileMode.GroupRead ||| UnixFileMode.OtherRead

        Expect.isEmpty
            [
                for KeyValue(name, mode) in modes do
                    if mode &&& readable <> readable then
                        name
            ]
            "Every delivered file is readable by every user of a shared installation"

        Expect.isEmpty
            (PublishedClientClosure.violations output)
            "The release contains no server dependencies"

        ThirdPartyNotices.qualify root output "ClaimGrind.Cli" (releaseContract rid)
        |> ignore

        // The other targets' real archives, renamed to this target, must not qualify as it.
        for other in ReleaseTargets.cli |> List.filter (fun target -> target.Rid <> rid) do
            let foreign = Path.Combine(directory, other.Rid)

            extract (Path.Combine(distribution, ReleaseTargets.archiveName other.Rid)) foreign
            |> ignore

            Expect.throws
                (fun () ->
                    ThirdPartyNotices.qualify root foreign "ClaimGrind.Cli" (releaseContract rid)
                    |> ignore)
                (other.Rid + " cannot qualify as " + rid)

            // Even with this target's dependency graph, the foreign native host is refused.
            File.Copy(
                Path.Combine(output, "claimgrind.deps.json"),
                Path.Combine(foreign, "claimgrind.deps.json"),
                true
            )

            Expect.throws
                (fun () ->
                    ThirdPartyNotices.qualify root foreign "ClaimGrind.Cli" (releaseContract rid)
                    |> ignore)
                (other.Rid + " native host cannot qualify as " + rid)

        let damaged = Path.Combine(directory, "damaged")
        extract archive damaged |> ignore
        let host = Path.Combine(damaged, "claimgrind")
        File.WriteAllBytes(host, File.ReadAllBytes host |> Array.take 16)

        Expect.throws
            (fun () ->
                ThirdPartyNotices.qualify root damaged "ClaimGrind.Cli" (releaseContract rid)
                |> ignore)
            "A truncated native host is refused"

        exercise (runner directory) executable

        printfn
            "Release CLI distribution: RID=%s; OS=%s; CPU=%s; runtime=%s; archive SHA-256=%s; archive/notices/source/apphost/HTTPS/OIDC passed."
            rid
            RuntimeInformation.OSDescription
            (string RuntimeInformation.ProcessArchitecture)
            RuntimeInformation.FrameworkDescription
            (sha256 archive)

        passed <- true
    finally
        if passed then
            Directory.Delete(directory, true)
        else
            Console.Error.WriteLine("Release CLI evidence retained: " + directory)

[<Tests>]
let tests =
    testList
        "publication"
        [
            testCase
                "published client closure rejects compiled server dependencies"
                publishedClosure
            testCase
                ("published CLI executes and qualifies its deliverable ("
                 + RuntimeInformation.RuntimeIdentifier
                 + ")")
                nativePublication
        ]

/// Registered only by `eng/verify.sh distribution`, which supplies the built release directory
/// and requires this case by name in its completed results.
[<Tests>]
let distribution =
    match Environment.GetEnvironmentVariable "CLAIMGRIND_DISTRIBUTION_DIRECTORY" with
    | null -> testList "release distribution" []
    | directory ->
        testList
            "release distribution"
            [
                testCase
                    "release archive qualifies and executes on its native platform"
                    (releaseDistribution (Path.GetFullPath directory))
            ]
