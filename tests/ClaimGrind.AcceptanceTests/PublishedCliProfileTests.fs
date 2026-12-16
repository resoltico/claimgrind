module ClaimGrind.AcceptanceTests.PublishedCliProfileTests

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Cli
open ClaimGrind.Domain
open ClaimGrind.TestSupport
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Logging

let private privateMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

let private withCli action () =
    let directory = Directory.CreateTempSubdirectory("claimgrind-cli-profile-")

    try
        let root = RepositoryRoot.find ()
        let cli = PublishedProcesses.publish root directory.FullName "ClaimGrind.Cli"
        action root directory.FullName cli
    finally
        directory.Delete true

let private configurationArguments =
    [
        "configure"
        "--service-url"
        "https://claims.example.test/"
        "--issuer"
        "https://identity.example.test/realm"
        "--client-id"
        "synthetic-cli"
        "--auth-mode"
        "interactive"
    ]

let private invoke cli environment arguments =
    ProcessRunner.dotnet 8000 cli arguments environment (Some [||])

let private profile directory cli =
    let environment = Dictionary<string, string>()
    let home = Directory.CreateDirectory(Path.Combine(directory, "home")).FullName
    let config = Directory.CreateDirectory(Path.Combine(directory, "config")).FullName
    environment["HOME"] <- home
    environment["XDG_CONFIG_HOME"] <- config
    let path = Path.Combine(config, "claimgrind", "profile.json")
    let initial = invoke cli environment configurationArguments
    Expect.equal initial.ExitCode 0 "Published configure writes public settings"
    Expect.isEmpty initial.StandardOutput "Successful write has no token or secret output"

    Expect.stringContains
        (Encoding.UTF8.GetString initial.StandardError)
        path
        "Successful guidance identifies the written profile on stderr"

    Expect.equal (File.GetUnixFileMode path) privateMode "Published writer creates 0600 profile"

    Expect.equal
        (File.GetUnixFileMode((Path.GetDirectoryName path |> nonNull)))
        (privateMode ||| UnixFileMode.UserExecute)
        "Published writer creates 0700 directory"

    let original = File.ReadAllBytes path

    let invalid =
        invoke cli environment [ "configure"; "--service-url"; "http://claims.example.test/" ]

    Expect.equal invalid.ExitCode 78 "Insecure URL is refused"
    Expect.sequenceEqual (File.ReadAllBytes path) original "Refused write preserves prior profile"
    let secret = Path.Combine(directory, "secret")
    File.WriteAllText(secret, "SECRET-CONTENT-MUST-NOT-APPEAR")
    File.SetUnixFileMode(secret, UnixFileMode.None)
    environment["CLAIMGRIND_OIDC_CLIENT_SECRET_FILE"] <- secret
    environment["CLAIMGRIND_SERVICE_URL"] <- "https://override.example.test/"
    let text = invoke cli environment [ "configure"; "--show" ]
    Expect.equal text.ExitCode 0 "Default text display succeeds"
    let rendered = Encoding.UTF8.GetString text.StandardOutput

    Expect.stringContains
        rendered
        "CLAIMGRIND_LANGUAGE\ten\tdefault"
        "Text reports the effective language and its source"


    Expect.stringContains
        rendered
        "CLAIMGRIND_SERVICE_URL\thttps://override.example.test/\tenvironment"
        "Text identifies effective settings and their sources"

    Expect.stringContains
        rendered
        "CLAIMGRIND_OIDC_CLIENT_SECRET_FILE\tpresent\tenvironment"
        "Text reports secret file presence and its source"

    Expect.isFalse (rendered.Contains secret) "Text never exposes the secret-file path"
    let shown = invoke cli environment [ "configure"; "--show"; "--format"; "json" ]
    Expect.equal shown.ExitCode 0 "Published show needs neither network nor secret-file read"
    let source = Encoding.UTF8.GetString shown.StandardOutput
    Expect.isFalse (source.Contains "SECRET-CONTENT-MUST-NOT-APPEAR") "No secret content in show"
    Expect.isFalse (source.Contains secret) "Secret-file setting shows presence instead of path"
    use document = JsonDocument.Parse(ReadOnlyMemory shown.StandardOutput)
    let settings = document.RootElement.GetProperty "settings"

    let setting (key: string) (field: string) =
        settings.GetProperty(key).GetProperty(field).GetString()

    Expect.equal (setting "CLAIMGRIND_SERVICE_URL" "source") "environment" "Source follows override"

    Expect.equal
        (setting "CLAIMGRIND_SERVICE_URL" "value")
        "https://override.example.test/"
        "Effective service override"

    Expect.equal
        (setting "CLAIMGRIND_OIDC_ISSUER" "source")
        "profile"
        "Unchanged issuer comes from profile"

    for mode in
        [
            privateMode ||| UnixFileMode.GroupWrite
            privateMode ||| UnixFileMode.OtherWrite
        ] do
        File.SetUnixFileMode(path, mode)
        let result = invoke cli environment [ "configure"; "--show"; "--format"; "json" ]
        Expect.equal result.ExitCode 78 "Writable profile is refused by published reader"
        Expect.isOk (Frames.decode result.StandardOutput) "Closed safe configuration failure"

    File.SetUnixFileMode(path, privateMode)
    File.WriteAllText(path, "{\"clientSecret\":\"FORBIDDEN-PROFILE-CONTENT\"}")
    environment["CLAIMGRIND_OIDC_ISSUER"] <- "https://identity.example.test/realm"
    environment["CLAIMGRIND_OIDC_CLIENT_ID"] <- "synthetic-cli"
    environment["CLAIMGRIND_CLI_AUTH_MODE"] <- "interactive"
    let rejected = invoke cli environment [ "configure"; "--show"; "--format"; "json" ]
    Expect.equal rejected.ExitCode 78 "Complete environment cannot bypass refused profile members"

    Expect.isFalse
        (Encoding.UTF8.GetString(rejected.StandardOutput).Contains "FORBIDDEN-PROFILE-CONTENT")
        "Refusal never echoes profile content"

    let help = invoke cli environment [ "help"; "configuration" ]
    Expect.equal help.ExitCode 0 "The repair help is available when the profile is unreadable"
    Expect.isEmpty help.StandardError "Offline repair help does not read remote configuration"
    let helpText = Encoding.UTF8.GetString help.StandardOutput
    Expect.stringContains helpText path "Repair help shows the effective profile location"

    Expect.isFalse
        (helpText.Contains "FORBIDDEN-PROFILE-CONTENT")
        "Repair help shows no file contents"

    let syntax =
        invoke cli environment [ "configure"; "--client-secret"; "SECRET-ARGV-CANARY" ]

    Expect.equal syntax.ExitCode 64 "Secret option is not part of configure grammar"
    Expect.isEmpty syntax.StandardOutput "Secret option does not produce a saved configuration"

    Expect.isFalse
        (Encoding.UTF8.GetString(syntax.StandardError).Contains "SECRET-ARGV-CANARY")
        "Secret-looking option value is not echoed"

    Expect.isEmpty
        (Directory.GetFileSystemEntries home)
        "Configure writes only to its explicit XDG location"

let private terminal root directory cli =
    let home = Directory.CreateDirectory(Path.Combine(directory, "home")).FullName

    let start =
        ProcessStartInfo(
            "python3",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    start.ArgumentList.Add(
        Path.Combine(root, "tests/ClaimGrind.AcceptanceTests/ShellTerminalProbe.py")
    )

    start.ArgumentList.Add cli
    start.ArgumentList.Add home
    start.Environment["PYTHONDONTWRITEBYTECODE"] <- "1"
    let result = BoundedProcess.run start None 1048576 60000

    if result.ExitCode <> 0 then
        // The probe uses synthetic public settings and no network; its traceback identifies the failed terminal step.
        Console.Error.WriteLine(Encoding.UTF8.GetString result.StandardError)

    Expect.equal result.ExitCode 0 "Real native terminal scenarios complete"
    use document = JsonDocument.Parse(ReadOnlyMemory result.StandardOutput)

    for name in
        [
            "history"
            "literalMetacharacters"
            "terminalDataEscaped"
            "quoting"
            "inheritedInterrupt"
            "startupLanguage"
            "exit"
            "eof"
            "sigterm"
            "automationRefused"
            "redirectedReviewRefused"
            "homeUnchanged"
        ] do
        Expect.isTrue
            (document.RootElement.GetProperty(name).GetBoolean())
            "Required terminal scenario passed"

    Expect.isEmpty
        (Directory.GetFileSystemEntries home)
        "Independent parent check finds no history or other files"

    let environment = Dictionary<string, string>()
    environment["HOME"] <- home
    let refused = invoke cli environment [ "shell" ]
    Expect.equal refused.ExitCode 64 "Non-terminal stdin is a usage error before sign-in"
    Expect.isEmpty refused.StandardOutput "Shell misuse does not emit a JSON frame"

    Expect.stringContains
        (Encoding.UTF8.GetString refused.StandardError)
        "Use batch for piped requests."
        "The usage error offers the piped interface"

    let assertGermanAdmission arguments =
        let reply = invoke cli environment arguments
        Expect.equal reply.ExitCode 64 "Redirected shell fails as usage"
        Expect.isEmpty reply.StandardOutput "Shell admission leaves stdout empty"

        Expect.stringContains
            (Encoding.UTF8.GetString reply.StandardError)
            "shell benötigt ein interaktives Terminal"
            "Shell admission uses the selected language"

    environment["CLAIMGRIND_LANGUAGE"] <- "en"
    assertGermanAdmission [ "shell"; "--language"; "de" ]
    environment["CLAIMGRIND_LANGUAGE"] <- "de"
    assertGermanAdmission [ "shell" ]

let private streams directory cli =
    let home = Directory.CreateDirectory(Path.Combine(directory, "empty-home")).FullName
    let environment = Dictionary<string, string>()
    environment["HOME"] <- home
    environment["XDG_CONFIG_HOME"] <- home
    let run arguments = invoke cli environment arguments

    for format in [ "text"; "json"; "csv" ] do
        let formatted command = command @ [ "--format"; format ]
        let configuration = run (formatted [ "case"; "list" ])
        Expect.equal configuration.ExitCode 78 $"Configuration exit in {format}"

        if format = "json" then
            Expect.isEmpty configuration.StandardError "JSON frames use stdout"
            let frame = Frames.decode configuration.StandardOutput
            Expect.isOk frame "JSON failure is a valid reply frame"
        else
            Expect.isEmpty
                configuration.StandardOutput
                "Text and CSV failures must leave stdout empty"

            Expect.stringContains
                (Encoding.UTF8.GetString configuration.StandardError)
                "CLAIMGRIND_SERVICE_URL is required."
                "Failure sentence uses stderr"

            Expect.stringContains
                (Encoding.UTF8.GetString configuration.StandardError)
                "claimgrind configure"
                "Repair command uses stderr"

        let usage = run (formatted [ "case"; "list"; "--limit"; "invalid" ])
        Expect.equal usage.ExitCode 64 $"Usage exit in {format}"
        Expect.isEmpty usage.StandardOutput "Usage never writes data"
        Expect.isNonEmpty usage.StandardError "Usage goes to stderr"

        let offline =
            if format = "csv" then
                run (formatted [ "case"; "list"; "--dry-run" ])
            else
                run (formatted [ "help"; "exit-codes" ])

        Expect.equal offline.ExitCode 0 $"Offline success in {format}"
        Expect.isNonEmpty offline.StandardOutput "Offline output goes to stdout"
        Expect.isEmpty offline.StandardError "Offline success needs no diagnostic"

    for language, sentence in
        [
            "de", "CLAIMGRIND_SERVICE_URL muss gesetzt sein."
            "ja", "CLAIMGRIND_SERVICE_URL は必須です。"
        ] do
        let response = run [ "case"; "list"; "--language"; language ]
        Expect.equal response.ExitCode 78 "Localized configuration exit"
        Expect.isEmpty response.StandardOutput "Localized failure uses stderr"

        Expect.stringContains
            (Encoding.UTF8.GetString response.StandardError)
            sentence
            "Translated sentence"

    let saved =
        run (
            configurationArguments
            |> List.map (function
                | "https://claims.example.test/" -> "HTTPS://Claims.Example.Test"
                | value -> value)
        )

    Expect.equal saved.ExitCode 0 "Mixed case origin without a slash is accepted"
    let text = run [ "configure"; "--show"; "--format"; "text" ]
    Expect.equal text.ExitCode 0 "Explicit text listing"

    Expect.stringContains
        (Encoding.UTF8.GetString text.StandardOutput)
        "https://claims.example.test/"
        "Canonical origin is displayed"

    let invalid =
        run
            [
                "configure"
                "--service-url"
                "https://claims.example.test/x"
                "--format"
                "text"
            ]

    Expect.equal invalid.ExitCode 78 "Path is refused"
    Expect.isEmpty invalid.StandardOutput "Refused text save leaves stdout empty"

    Expect.stringContains
        (Encoding.UTF8.GetString invalid.StandardError)
        "--service-url must be an HTTPS origin with no path."
        "Names the authored flag and rule"

let private commandFromDiagnostic (text: string) =
    text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
    |> Array.find (fun line -> line.StartsWith("Run `", StringComparison.Ordinal))
    |> fun line -> line[5 .. line.LastIndexOf('`') - 1]

let private repairSources directory cli =
    let home =
        Directory.CreateDirectory(Path.Combine(directory, "repair-home")).FullName

    let environment = Dictionary<string, string>()
    environment["HOME"] <- home
    environment["XDG_CONFIG_HOME"] <- home
    let run arguments = invoke cli environment arguments
    let save = run configurationArguments
    Expect.equal save.ExitCode 0 "The process saved a private profile"

    let error (result: ProcessRunner.Result) =
        Expect.equal result.ExitCode 78 "Configuration failed before dispatch"
        Expect.isEmpty result.StandardOutput "Text failure leaves stdout empty"
        Encoding.UTF8.GetString result.StandardError

    environment["CLAIMGRIND_SERVICE_URL"] <- "http://claims.example.invalid"
    let overrideFailure = run [ "case"; "list" ] |> error

    Expect.stringContains
        overrideFailure
        "CLAIMGRIND_SERVICE_URL must be an absolute HTTPS URL."
        "The bad override is named"

    Expect.stringContains
        overrideFailure
        "unset CLAIMGRIND_SERVICE_URL"
        "The command clears the effective override"

    environment.Remove("CLAIMGRIND_SERVICE_URL") |> ignore

    environment["CLAIMGRIND_DISPLAY_LOCALE"] <- "BAD"
    let localeFailure = run [ "case"; "list"; "--dry-run" ] |> error
    Expect.stringContains localeFailure "CLAIMGRIND_DISPLAY_LOCALE" "The locale override is named"

    Expect.stringContains
        localeFailure
        "unset CLAIMGRIND_DISPLAY_LOCALE"
        "The command removes the bad locale override"

    let offline = run [ "case"; "list"; "--dry-run"; "--display-locale"; "en-US" ]
    Expect.equal offline.ExitCode 0 "The valid locale flag wins during offline preparation"
    Expect.isEmpty offline.StandardError "Offline preparation disregards the overridden value"

    let show =
        run [ "configure"; "--show"; "--format"; "json"; "--display-locale"; "en-US" ]

    Expect.equal show.ExitCode 0 "Configure show admits the locale flag"
    Expect.isEmpty show.StandardError "Configure show emits only structured output"
    use shown = JsonDocument.Parse(show.StandardOutput)
    let locale = shown.RootElement.GetProperty("effectiveDisplayLocale")

    Expect.equal
        (locale.GetProperty("value").GetString())
        "en-US"
        "Show reports the selected locale"

    Expect.equal (locale.GetProperty("source").GetString()) "flag" "Show reports the winning source"
    environment.Remove("CLAIMGRIND_DISPLAY_LOCALE") |> ignore

    environment["CLAIMGRIND_LANGUAGE"] <- "de"

    let translated =
        run [ "configure"; "--service-url"; "http://example.invalid" ] |> error

    Expect.stringContains
        translated
        "--service-url muss eine absolute HTTPS-URL sein."
        "Configure applies the effective language"

    environment.Remove("CLAIMGRIND_LANGUAGE") |> ignore

    environment["CLAIMGRIND_CLI_AUTH_MODE"] <- "automation"
    environment["CLAIMGRIND_OIDC_CLIENT_SECRET_FILE"] <- "private-relative-canary"
    let secretFailure = run [ "case"; "list" ] |> error

    Expect.stringContains
        secretFailure
        "CLAIMGRIND_OIDC_CLIENT_SECRET_FILE must be an absolute file path."
        "Names the file setting"

    Expect.stringContains
        secretFailure
        "export CLAIMGRIND_OIDC_CLIENT_SECRET_FILE=/ABSOLUTE/CLIENT-SECRET"
        "The repair sets the path that is actually read"

    Expect.isFalse
        (secretFailure.Contains "private-relative-canary")
        "The supplied path remains private"

    environment.Remove("CLAIMGRIND_CLI_AUTH_MODE") |> ignore
    environment.Remove("CLAIMGRIND_OIDC_CLIENT_SECRET_FILE") |> ignore

    let profileDir = Path.Combine(home, "claimgrind")

    let profile =
        FixtureFiles.text profileDir "profile.json" """{"displayLocale":"BAD"}"""

    let original = File.ReadAllBytes profile
    let refused = run [ "case"; "list" ] |> error

    Expect.stringContains
        refused
        "profile.json displayLocale"
        "The stored field is distinguished from the environment variable"

    let advice = commandFromDiagnostic refused

    for failCreation in [ false; true ] do
        let start =
            ProcessStartInfo(
                "bash",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        CliProcessEnvironment.clearInherited start

        for pair in environment do
            start.Environment[pair.Key] <- pair.Value

        start.Environment["TMPDIR"] <- home
        let inject = if failCreation then "mktemp() { return 17; }; " else ""

        let shell =
            "umask 777; "
            + inject
            + advice
            + "; result=$?; printf '%s\\n' \"$result\" \"$XDG_CONFIG_HOME\" \"$(umask)\"; exit \"$result\""

        for arg in [ "-c"; shell ] do
            start.ArgumentList.Add arg

        let result = BoundedProcess.run start None 1048576 8000
        Expect.isEmpty result.StandardError "The repair recipe leaves stderr empty"

        let lines =
            (Encoding.UTF8.GetString result.StandardOutput)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)

        Expect.equal lines[2] "0777" "The recipe preserves the caller's creation mask"

        if failCreation then
            Expect.equal
                result.ExitCode
                17
                "The recipe propagates temporary directory creation failure"

            Expect.equal
                lines[1]
                home
                "A failed repair leaves the original config directory selected"
        else
            Expect.equal
                result.ExitCode
                0
                "The printed recipe creates a private directory under the restrictive mask"

            Expect.notEqual lines[1] home "The successful recipe selects the fresh directory"

            let fresh = Dictionary<string, string>(environment)
            fresh["XDG_CONFIG_HOME"] <- lines[1]
            let written = invoke cli fresh [ "configure"; "--language"; "en" ]
            Expect.equal written.ExitCode 0 "The new profile can be configured"
            let shown = invoke cli fresh [ "configure"; "--show"; "--format"; "json" ]
            Expect.equal shown.ExitCode 0 "A second invocation can read the fresh profile"

        Expect.sequenceEqual
            (File.ReadAllBytes profile)
            original
            "Repair leaves the refused profile bytes intact"

let private executeTrustRepair cli home (env: Dictionary<string, string>) showPath (text: string) =
    let command = commandFromDiagnostic text

    let start =
        new ProcessStartInfo(
            "bash",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    CliProcessEnvironment.clearInherited start

    for pair in env do
        start.Environment[pair.Key] <- pair.Value

    start.Environment["TMPDIR"] <- home

    let shell =
        "umask 777; claimgrind() { dotnet \"$cli\" \"$@\"; }; cli=$1; "
        + command
        + " && umask 077 && claimgrind configure --show --format json >\"$2\" && claimgrind case list --format json"

    for arg in [ "-c"; shell; "repair"; cli; showPath ] do
        start.ArgumentList.Add arg

    BoundedProcess.run start None 1048576 8000


let private issuerIdentity directory cli =
    let openBuilder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder()
    openBuilder.Logging.ClearProviders() |> ignore
    use certificate = ProbeHttpsFixture.certificateFor [ "localhost" ]

    openBuilder.WebHost.ConfigureKestrel(fun options ->
        options.Listen(
            System.Net.IPAddress.Loopback,
            0,
            fun endpoint -> endpoint.UseHttps(certificate) |> ignore
        ))
    |> ignore

    use app = openBuilder.Build()
    let mutable publishedIssuer = ""
    let mutable transportOrigin = ""
    let mutable discovery = 0
    let mutable keys = 0
    let mutable token = 0
    let state = obj ()

    app.Run(
        Microsoft.AspNetCore.Http.RequestDelegate(fun context ->
            task {
                match context.Request.Path.Value with
                | "/.well-known/openid-configuration" ->
                    let issuer, origin =
                        lock state (fun () ->
                            discovery <- discovery + 1
                            publishedIssuer, transportOrigin)

                    let document =
                        {|
                            issuer = issuer
                            authorization_endpoint = origin + "/authorize"
                            token_endpoint = origin + "/token"
                            jwks_uri = origin + "/keys"
                        |}

                    do! context.Response.WriteAsJsonAsync document
                | "/keys" ->
                    lock state (fun () -> keys <- keys + 1)

                    do!
                        context.Response.WriteAsync
                            """{"keys":[{"kty":"RSA","n":"AQAB","e":"AQAB","kid":"synthetic"}]}"""
                | "/token" ->
                    lock state (fun () -> token <- token + 1)
                    context.Response.StatusCode <- 401
                | _ -> context.Response.StatusCode <- 404
            }
            :> System.Threading.Tasks.Task)
    )

    app.StartAsync().GetAwaiter().GetResult()

    try
        let port = Uri(Seq.exactlyOne app.Urls).Port
        let origin = $"https://localhost:{port}"
        let upper = $"https://LOCALHOST:{port}"
        let environment = Dictionary<string, string>()
        environment["HOME"] <- directory
        environment["XDG_CONFIG_HOME"] <- directory
        environment["CLAIMGRIND_SERVICE_URL"] <- "https://claims.example.invalid"
        environment["CLAIMGRIND_OIDC_CLIENT_ID"] <- "synthetic-client"
        environment["CLAIMGRIND_CLI_AUTH_MODE"] <- "automation"

        environment["CLAIMGRIND_OIDC_CLIENT_SECRET_FILE"] <-
            FixtureFiles.text directory "issuer.secret" "synthetic"

        environment["CLAIMGRIND_CLI_OIDC_TRUST_ROOT_FILE"] <-
            FixtureFiles.text directory "issuer-root.pem" (certificate.ExportCertificatePem())

        let launchers =
            Directory.CreateDirectory(Path.Combine(directory, "synthetic-browser")).FullName

        for launcher in [ "open"; "xdg-open" ] do
            let path = FixtureFiles.text launchers launcher "#!/bin/sh\nexit 1\n"
            File.SetUnixFileMode(path, privateMode ||| UnixFileMode.UserExecute)

        let searchPath =
            Environment.GetEnvironmentVariable("PATH")
            |> Option.ofObj
            |> Option.defaultValue ""

        environment["PATH"] <- launchers + string Path.PathSeparator + searchPath

        for configured, published, exact, mode in
            [
                origin, origin, true, "automation"
                upper, upper, true, "automation"
                origin + "/", origin, false, "automation"
                upper, origin, false, "automation"
                origin + "/", origin, false, "interactive"
                upper, origin, false, "interactive"
            ] do
            lock state (fun () ->
                publishedIssuer <- published
                transportOrigin <- origin
                discovery <- 0
                token <- 0)

            environment["CLAIMGRIND_OIDC_ISSUER"] <- configured
            environment["CLAIMGRIND_CLI_AUTH_MODE"] <- mode
            // The configured environment locale would normally refuse the verb before discovery.
            environment["CLAIMGRIND_DISPLAY_LOCALE"] <- "BAD"

            let result =
                invoke
                    cli
                    environment
                    [ "case"; "list"; "--display-locale"; "en-US"; "--format"; "json" ]

            Expect.equal
                result.ExitCode
                (if exact then 3 else 78)
                "Discovery decides exact identity"

            Expect.isEmpty result.StandardError "Structured discovery faults use stdout"
            let response = Encoding.UTF8.GetString result.StandardOutput

            Expect.stringContains
                response
                (if exact then
                     "AUTHENTICATION_FAILED"
                 else
                     "ISSUER_EXACT_MATCH")
                "The process distinguishes token refusal from issuer mismatch"

            Expect.equal
                (lock state (fun () -> discovery, token))
                (1, (if exact then 1 else 0))
                "Only exact identities reach the synthetic token endpoint"

        lock state (fun () ->
            publishedIssuer <- origin
            discovery <- 0
            token <- 0)

        environment["CLAIMGRIND_OIDC_ISSUER"] <- origin
        environment["CLAIMGRIND_CLI_AUTH_MODE"] <- "automation"
        environment.Remove("CLAIMGRIND_DISPLAY_LOCALE") |> ignore
        let validFrame = """{"endpoint":"case.list","input":{"limit":1}}"""

        let run arguments input =
            ProcessRunner.dotnet 8000 cli arguments environment input

        for setting, issue in
            [
                "CLAIMGRIND_LANGUAGE", "LANGUAGE_UNKNOWN"
                "CLAIMGRIND_DISPLAY_LOCALE", "DISPLAY_LOCALE_UNKNOWN"
            ] do
            environment[setting] <- "bad"

            for arguments, input in
                [
                    [ "case"; "list"; "--format"; "json" ], None
                    [ "call" ], Some(Encoding.UTF8.GetBytes validFrame)
                    [ "batch" ], Some(Encoding.UTF8.GetBytes("not-json\n" + validFrame + "\n"))
                ] do
                let result = run arguments input

                Expect.equal
                    result.ExitCode
                    78
                    "Invalid selected preference cannot reach the service"

                Expect.isEmpty result.StandardError "Structured failures stay on stdout"

                let lines =
                    Encoding.UTF8
                        .GetString(result.StandardOutput)
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries)

                if arguments = [ "batch" ] then
                    Expect.hasLength lines 2 "Batch keeps a frame for each input"

                    Expect.stringContains
                        lines[0]
                        "INVALID_FRAME"
                        "Invalid input precedes configuration in the mixed batch"

                use reply = JsonDocument.Parse(Array.last lines)
                let root = reply.RootElement

                Expect.equal
                    (root.GetProperty("delivery").GetString())
                    "NOT_SENT"
                    "The request was not sent"

                let result = root.GetProperty("result")

                let failure =
                    match result.TryGetProperty("preparationFailure") with
                    | true, preparation ->
                        preparation.GetProperty("cause").GetProperty("localFailure")
                    | _ -> result.GetProperty("localFailure")

                Expect.equal
                    (failure.GetProperty("issue").GetString())
                    issue
                    "The selected preference rule is visible"

                Expect.equal
                    (failure.GetProperty("setting").GetString())
                    setting
                    "The failing environment source is named"

            let malformed = run [ "call" ] (Some(Encoding.UTF8.GetBytes("not-json")))

            Expect.equal
                malformed.ExitCode
                64
                "Malformed frames are refused as usage before evaluating configuration"

            Expect.isEmpty malformed.StandardError "Malformed machine faults stay on stdout"
            let shown = run [ "configure"; "--show" ] None
            Expect.equal shown.ExitCode 78 "Inspection refuses an invalid effective preference"
            Expect.isEmpty shown.StandardOutput "Failed text inspection emits no data"

            Expect.stringContains
                (Encoding.UTF8.GetString shown.StandardError)
                ("unset " + setting)
                "The repair removes the environment override"

            let help = run [ "help"; "configuration" ] None
            Expect.equal help.ExitCode 0 "Repair help remains available with a fallback"
            environment.Remove setting |> ignore

        Expect.equal
            (lock state (fun () -> discovery, token))
            (0, 0)
            "Invalid presentation settings cannot start discovery or token acquisition"

        environment["CLAIMGRIND_LANGUAGE"] <- "bad"
        environment["CLAIMGRIND_DISPLAY_LOCALE"] <- "bad"

        for command in [ "call"; "batch" ] do
            let arguments = [ command; "--language"; "en"; "--display-locale"; "en-US" ]
            let result = run arguments (Some(Encoding.UTF8.GetBytes(validFrame + "\n")))

            Expect.equal
                result.ExitCode
                3
                "Both explicit flags win at the structured command boundary"

            Expect.isEmpty result.StandardError "The simulated token refusal is a machine frame"

            Expect.stringContains
                (Encoding.UTF8.GetString result.StandardOutput)
                "AUTHENTICATION_FAILED"
                "Preference overrides reached the synthetic token response"

        Expect.equal
            (lock state (fun () -> discovery, token))
            (2, 2)
            "Both structured commands dispatch after validating the explicit selections"

        environment.Remove("CLAIMGRIND_LANGUAGE") |> ignore
        environment.Remove("CLAIMGRIND_DISPLAY_LOCALE") |> ignore
        let issuerRoot = environment["CLAIMGRIND_CLI_OIDC_TRUST_ROOT_FILE"]
        environment.Remove("CLAIMGRIND_CLI_OIDC_TRUST_ROOT_FILE") |> ignore
        environment.Remove("CLAIMGRIND_SERVICE_URL") |> ignore
        environment.Remove("CLAIMGRIND_OIDC_ISSUER") |> ignore

        let saved =
            run
                [
                    "configure"
                    "--service-url"
                    "https://claims.example.invalid"
                    "--issuer"
                    origin
                    "--client-id"
                    "synthetic-client"
                    "--auth-mode"
                    "automation"
                    "--service-trust-root-file"
                    Path.Combine(directory, "saved-service.pem")
                    "--oidc-trust-root-file"
                    issuerRoot
                ]
                None

        Expect.equal saved.ExitCode 0 "Saved a public service and a privately trusted local issuer"
        let source = Path.Combine(directory, "claimgrind", "profile.json")
        let bytes = File.ReadAllBytes source

        let overrideRoot =
            FixtureFiles.text
                directory
                "issuer-root-override.pem"
                (certificate.ExportCertificatePem())

        for overridden in [ false; true ] do
            if overridden then
                environment["CLAIMGRIND_CLI_SERVICE_TRUST_ROOT_FILE"] <-
                    Path.Combine(directory, "service-override.pem")

                environment["CLAIMGRIND_CLI_OIDC_TRUST_ROOT_FILE"] <- overrideRoot

            lock state (fun () ->
                publishedIssuer <- origin
                discovery <- 0
                keys <- 0
                token <- 0)

            let refused = run [ "case"; "list" ] None

            Expect.equal
                refused.ExitCode
                78
                "The public service root is refused before authenticating"

            Expect.equal
                (lock state (fun () -> discovery, keys, token))
                (0, 0, 0)
                "No issuer requests precede the repair"

            let showPath = Path.Combine(directory, "issuer-repair-inspection.json")

            let repaired =
                executeTrustRepair
                    cli
                    directory
                    environment
                    showPath
                    (Encoding.UTF8.GetString refused.StandardError)

            Expect.equal
                repaired.ExitCode
                3
                "The repaired command reaches the synthetic token refusal"

            Expect.stringContains
                (Encoding.UTF8.GetString repaired.StandardOutput)
                "AUTHENTICATION_FAILED"
                "Root scoping no longer prevents authentication"

            Expect.equal
                (lock state (fun () -> discovery, keys, token))
                (1, 1, 1)
                "Discovery, keys and token prove issuer trust still works"

            use shown = JsonDocument.Parse(File.ReadAllBytes showPath)
            let settings = shown.RootElement.GetProperty("settings")
            let issuerTrust = settings.GetProperty("CLAIMGRIND_CLI_OIDC_TRUST_ROOT_FILE")

            Expect.equal
                (issuerTrust.GetProperty("source").GetString())
                (if overridden then "environment" else "profile")
                "The OIDC trust source is retained"

            Expect.equal
                (issuerTrust.GetProperty("value").GetString())
                (if overridden then overrideRoot else issuerRoot)
                "The OIDC trust value is retained"

            let copied = shown.RootElement.GetProperty("profileFile").GetString() |> nonNull
            use saved = JsonDocument.Parse(File.ReadAllBytes copied)

            Expect.equal
                (saved.RootElement.GetProperty("oidcTrustRootFile").GetString())
                issuerRoot
                "The copy preserves the saved OIDC root under an override"

            Expect.isFalse
                (saved.RootElement.TryGetProperty("serviceTrustRootFile") |> fst)
                "The copy removes the refused service root"

            Expect.sequenceEqual
                (File.ReadAllBytes source)
                bytes
                "The original profile remains unchanged"

        let destination = Path.Combine(directory, "copy-without-keys")
        let unscoped = run [ "configure"; "--copy-with-system-trust"; destination ] None
        Expect.equal unscoped.ExitCode 0 "An explicit unscoped copy removes both custom roots"

        use copied =
            JsonDocument.Parse(
                File.ReadAllBytes(Path.Combine(destination, "claimgrind", "profile.json"))
            )

        for key in [ "serviceTrustRootFile"; "oidcTrustRootFile" ] do
            Expect.isFalse
                (copied.RootElement.TryGetProperty(key) |> fst)
                "The unscoped copy uses system trust for both endpoints"

        Expect.sequenceEqual
            (File.ReadAllBytes source)
            bytes
            "An unscoped copy still preserves the source"
    finally
        app.StopAsync().GetAwaiter().GetResult()

let private withRejectingProxy work =
    use proxy = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
    use stopping = new System.Threading.CancellationTokenSource()
    let mutable connects = 0
    proxy.Start()

    let serve =
        task {
            try
                while not stopping.IsCancellationRequested do
                    use! client = proxy.AcceptTcpClientAsync(stopping.Token)
                    use stream = client.GetStream()
                    use reader = new StreamReader(stream)
                    let! request = reader.ReadLineAsync(stopping.Token)

                    if
                        request
                        |> Option.ofObj
                        |> Option.exists (fun line ->
                            line.StartsWith(
                                "CONNECT id.example.invalid:443 ",
                                StringComparison.Ordinal
                            ))
                    then
                        System.Threading.Interlocked.Increment(&connects) |> ignore

                    let mutable reading = true

                    while reading do
                        let! line = reader.ReadLineAsync(stopping.Token)
                        reading <- not (String.IsNullOrEmpty line)

                    let response =
                        Encoding.ASCII.GetBytes(
                            "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        )

                    do! stream.WriteAsync(response.AsMemory(), stopping.Token)
            with :? OperationCanceledException when stopping.IsCancellationRequested ->
                ()
        }

    try
        work (proxy.LocalEndpoint :?> System.Net.IPEndPoint).Port (fun () ->
            System.Threading.Volatile.Read(&connects))
    finally
        stopping.Cancel()
        serve.GetAwaiter().GetResult()

let private systemTrustRepair directory cli proxyAddress connects =
    use certificate = ProbeHttpsFixture.certificateFor [ "localhost" ]

    let serviceRoot =
        FixtureFiles.text directory "service-root.pem" (certificate.ExportCertificatePem())

    let otherRoot =
        FixtureFiles.text directory "other-service-root.pem" (certificate.ExportCertificatePem())

    let secret = FixtureFiles.text directory "copy-client.secret" "synthetic"

    for flag, setting, field in
        [
            "--service-trust-root-file",
            "CLAIMGRIND_CLI_SERVICE_TRUST_ROOT_FILE",
            "serviceTrustRootFile"
            "--oidc-trust-root-file", "CLAIMGRIND_CLI_OIDC_TRUST_ROOT_FILE", "oidcTrustRootFile"
        ] do
        let home = Directory.CreateDirectory(Path.Combine(directory, field)).FullName
        let env = Dictionary<string, string>()
        env["HOME"] <- home
        env["XDG_CONFIG_HOME"] <- home
        env["CLAIMGRIND_LANGUAGE"] <- "en"
        env["CLAIMGRIND_OIDC_CLIENT_SECRET_FILE"] <- secret
        env["HTTPS_PROXY"] <- $"http://127.0.0.1:{proxyAddress}"
        env["https_proxy"] <- env["HTTPS_PROXY"]
        env["NO_PROXY"] <- ""
        env["no_proxy"] <- ""

        let serviceOrigin =
            if field = "oidcTrustRootFile" then
                "https://localhost"
            else
                "https://claims.example.invalid"

        let originalArgs =
            [
                "configure"
                "--service-url"
                serviceOrigin
                "--issuer"
                "https://id.example.invalid"
                "--client-id"
                "synthetic-cli"
                "--auth-mode"
                "automation"
                flag
                Path.Combine(home, "stored.pem")
            ]
            @ (if field = "oidcTrustRootFile" then
                   [ "--service-trust-root-file"; serviceRoot ]
               else
                   [])

        Expect.equal (invoke cli env originalArgs).ExitCode 0 "Save the original private profile"
        let profile = Path.Combine(home, "claimgrind", "profile.json")
        let bytes = File.ReadAllBytes profile

        for overridden in [ false; true ] do
            if overridden then
                env[setting] <- Path.Combine(home, "override.pem")

                if field = "oidcTrustRootFile" then
                    env["CLAIMGRIND_CLI_SERVICE_TRUST_ROOT_FILE"] <- otherRoot

            let refused = invoke cli env [ "case"; "list" ]
            Expect.equal refused.ExitCode 78 "A custom root for a public endpoint is refused"
            Expect.isEmpty refused.StandardOutput "The text fault uses stderr"
            let text = Encoding.UTF8.GetString refused.StandardError

            Expect.stringContains
                text
                (if overridden then setting else "profile.json " + field)
                "The incompatible source is identified"

            let showPath = Path.Combine(home, "repaired-inspection.json")
            let before = connects ()
            let repaired = executeTrustRepair cli home env showPath text

            Expect.isGreaterThan
                (connects ())
                before
                "The repaired command reaches discovery through the local proxy"

            Expect.equal
                repaired.ExitCode
                3
                "The local proxy refusal is the remaining transport failure"

            Expect.isEmpty repaired.StandardError "The repaired command emits one machine reply"

            Expect.stringContains
                (Encoding.UTF8.GetString repaired.StandardOutput)
                "IDENTITY_PROVIDER_UNAVAILABLE"
                "The original trust fault is gone"

            use shown = JsonDocument.Parse(File.ReadAllBytes showPath)
            let settings = shown.RootElement.GetProperty("settings")

            Expect.equal
                (settings.GetProperty(setting).GetProperty("source").GetString())
                "missing"
                "The refused root is removed from the profile and environment"

            if field = "oidcTrustRootFile" then
                let serviceTrust = settings.GetProperty("CLAIMGRIND_CLI_SERVICE_TRUST_ROOT_FILE")

                Expect.equal
                    (serviceTrust.GetProperty("source").GetString())
                    (if overridden then "environment" else "profile")
                    "The local service trust source is retained"

                Expect.equal
                    (serviceTrust.GetProperty("value").GetString())
                    (if overridden then otherRoot else serviceRoot)
                    "The local service trust value is retained"

                let copied = shown.RootElement.GetProperty("profileFile").GetString() |> nonNull
                use saved = JsonDocument.Parse(File.ReadAllBytes copied)

                Expect.equal
                    (saved.RootElement.GetProperty("serviceTrustRootFile").GetString())
                    serviceRoot
                    "The saved service root is also retained"

            Expect.equal
                (settings.GetProperty("CLAIMGRIND_SERVICE_URL").GetProperty("value").GetString())
                (if field = "oidcTrustRootFile" then
                     "https://localhost/"
                 else
                     "https://claims.example.invalid/")
                "The public service is retained"

            Expect.equal
                (settings.GetProperty("CLAIMGRIND_OIDC_ISSUER").GetProperty("value").GetString())
                "https://id.example.invalid"
                "The exact public issuer is retained"

            Expect.sequenceEqual
                (File.ReadAllBytes profile)
                bytes
                "The original profile bytes are preserved"

            env.Remove(setting) |> ignore

        let collision = invoke cli env [ "configure"; "--copy-with-system-trust"; home ]
        Expect.equal collision.ExitCode 78 "A copy refuses to overwrite an existing profile"

        Expect.sequenceEqual
            (File.ReadAllBytes profile)
            bytes
            "A destination collision preserves the original"

let private copyDestination directory cli =
    let source = Directory.CreateDirectory(Path.Combine(directory, "source")).FullName

    let destination =
        Directory.CreateDirectory(Path.Combine(directory, "destination")).FullName

    let environment = Dictionary<string, string>()
    environment["HOME"] <- directory

    for home, language in [ source, "en"; destination, "de" ] do
        environment["XDG_CONFIG_HOME"] <- home

        Expect.equal
            (invoke cli environment [ "configure"; "--language"; language ]).ExitCode
            0
            "Write a valid private profile"

    let snapshots =
        [ source; destination ]
        |> List.map (fun home ->
            let path = Path.Combine(home, "claimgrind", "profile.json") in
            path, File.ReadAllBytes path)

    environment["XDG_CONFIG_HOME"] <- source

    for target, issue, sentence in
        [
            "relative",
            "COPY_DESTINATION_NOT_ABSOLUTE",
            "Supply an absolute destination directory for --copy-with-system-trust."
            destination,
            "COPY_DESTINATION_EXISTS",
            "The destination for --copy-with-system-trust already contains a profile."
        ] do
        let args =
            [
                "configure"
                "--copy-with-system-trust"
                target
                "--trust-endpoint"
                "service"
            ]

        let text = invoke cli environment args
        Expect.equal text.ExitCode 78 "Invalid copy destination exits 78"
        Expect.isEmpty text.StandardOutput "The text fault uses stderr"
        let diagnostic = Encoding.UTF8.GetString text.StandardError
        Expect.stringContains diagnostic sentence "The actual destination problem is identified"

        Expect.stringContains
            diagnostic
            "--copy-with-system-trust \"$claimgrind_copy_home\" --trust-endpoint service"
            "The repair retries the same scope using a fresh absolute destination"

        Expect.isFalse
            (diagnostic.Contains "XDG_CONFIG_HOME")
            "Destination advice leaves the source selected"

        let machine = invoke cli environment (args @ [ "--format"; "json" ])
        Expect.equal machine.ExitCode 78 "The machine fault preserves the configuration exit"
        Expect.isEmpty machine.StandardError "The JSON fault uses stdout"
        use frame = JsonDocument.Parse machine.StandardOutput
        let failure = frame.RootElement.GetProperty("result").GetProperty("localFailure")

        Expect.equal
            (frame.RootElement.GetProperty("delivery").GetString())
            "NOT_SENT"
            "The copy was refused locally"

        Expect.equal
            (failure.GetProperty("setting").GetString())
            "--copy-with-system-trust"
            "Names the copy destination flag"

        Expect.equal
            (failure.GetProperty("issue").GetString())
            issue
            "Names the copy destination problem"

    let elsewhere = Path.Combine(directory, "elsewhere")
    let nested = Directory.CreateDirectory(Path.Combine(elsewhere, "nested")).FullName
    let alias = Path.Combine(directory, "alias")
    Directory.CreateSymbolicLink(alias, nested) |> ignore
    let requested = Path.Combine(alias, "..", "normalized-destination")

    let admitted =
        Path.Combine(directory, "normalized-destination", "claimgrind", "profile.json")

    let shadow = Path.Combine(elsewhere, "normalized-destination")

    let copy =
        invoke cli environment [ "configure"; "--copy-with-system-trust"; requested ]

    Expect.equal copy.ExitCode 0 "Publication uses the managed path that staged the profile"

    Expect.sequenceEqual
        (File.ReadAllBytes admitted)
        (snd snapshots.Head)
        "The normalized path receives the complete source"

    Expect.isFalse (Directory.Exists shadow) "The symbolic-link parent leads to no writes"

    let masked home arguments =
        let start =
            ProcessStartInfo(
                "sh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        CliProcessEnvironment.clearInherited start
        start.Environment["HOME"] <- directory
        start.Environment["XDG_CONFIG_HOME"] <- home

        for arg in
            [ "-c"; "umask 777; exec dotnet \"$@\""; "configure"; cli; "configure" ]
            @ arguments do
            start.ArgumentList.Add arg

        BoundedProcess.run start None 1048576 8000

    let mode =
        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

    for copyProfile in [ false; true ] do
        let home =
            Directory.CreateDirectory(Path.Combine(directory, string copyProfile), mode).FullName

        let child = Path.Combine(home, "claimgrind")
        Expect.isFalse (Directory.Exists child) "The private child directory starts absent"

        let stored =
            if copyProfile then
                masked source [ "--copy-with-system-trust"; home ]
            else
                masked home [ "--language"; "en" ]

        Expect.equal stored.ExitCode 0 "The process creates a complete fresh profile under the mask"
        let path = Path.Combine(child, "profile.json")

        Expect.equal
            (File.GetUnixFileMode child)
            mode
            "The new private directory is traversable by the owner"

        Expect.equal
            (File.GetUnixFileMode path)
            privateMode
            "Only the owner can read or write the profile"

        Expect.sequenceEqual
            (File.ReadAllBytes path)
            (snd snapshots.Head)
            "The complete profile was written"

        environment["XDG_CONFIG_HOME"] <- home
        let shown = invoke cli environment [ "configure"; "--show"; "--format"; "json" ]
        Expect.equal shown.ExitCode 0 "A second process reads the newly created profile"

    for useSymlink in [ false; true ] do
        let home = Path.Combine(directory, "invalid-" + string useSymlink)
        Directory.CreateDirectory home |> ignore
        let path = Path.Combine(home, "claimgrind")

        let actual, originalMode =
            if useSymlink then
                let other = Directory.CreateDirectory(Path.Combine(home, "other"), mode).FullName
                Directory.CreateSymbolicLink(path, other) |> ignore
                other, mode
            else
                let unsafeMode = mode ||| UnixFileMode.GroupExecute
                Directory.CreateDirectory path |> ignore
                File.SetUnixFileMode(path, unsafeMode)
                path, unsafeMode

        Expect.equal
            (masked home [ "--language"; "en" ]).ExitCode
            78
            "Save refuses the existing path"

        Expect.equal
            (masked source [ "--copy-with-system-trust"; home ]).ExitCode
            78
            "Copy refuses the existing path"

        Expect.equal
            (File.GetUnixFileMode actual)
            originalMode
            "The existing directory keeps its mode"

        Expect.isEmpty
            (Directory.GetFileSystemEntries actual)
            "The existing directory receives no writes"

        if useSymlink then
            Expect.equal
                (DirectoryInfo path).LinkTarget
                actual
                "Refusal preserves the symbolic link"

    for path, bytes in snapshots do
        Expect.sequenceEqual
            (File.ReadAllBytes path)
            bytes
            "Both original profiles retain their bytes"

let private concurrentCopies directory cli =
    let profilePath home =
        Path.Combine(home, "claimgrind", "profile.json")

    let sources =
        [| "en"; "de"; "ja"; "lv"; "es"; "ar"; "ko"; "zh-Hans" |]
        |> Array.map (fun language ->
            let home = Path.Combine(directory, language)
            let environment = Dictionary<string, string>()
            environment["HOME"] <- directory
            environment["XDG_CONFIG_HOME"] <- home
            let seeded = invoke cli environment [ "configure"; "--language"; language ]
            Expect.equal seeded.ExitCode 0 "Each writer starts with a distinct private profile"
            environment, profilePath home, File.ReadAllBytes(profilePath home))

    for round in 1..8 do
        let home = Path.Combine(directory, string round)
        let path = profilePath home

        let mode =
            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

        Directory.CreateDirectory((Path.GetDirectoryName path |> nonNull), mode)
        |> ignore

        use start = new Barrier(sources.Length)

        let writers =
            sources
            |> Array.map (fun (environment, _, bytes) ->
                Task.Factory.StartNew(
                    (fun () ->
                        Expect.isTrue
                            (start.SignalAndWait(TimeSpan.FromSeconds 10.))
                            "Writers start together"

                        let copied =
                            invoke
                                cli
                                environment
                                [
                                    "configure"
                                    "--copy-with-system-trust"
                                    home
                                    "--format"
                                    "json"
                                ]

                        Expect.isEmpty copied.StandardError "JSON copy outcomes use stdout"

                        if copied.ExitCode <> 0 then
                            Expect.equal
                                copied.ExitCode
                                78
                                "A competing copy is a configuration refusal"

                            use frame = JsonDocument.Parse copied.StandardOutput

                            let failure =
                                frame.RootElement
                                    .GetProperty("result")
                                    .GetProperty("localFailure")

                            Expect.equal
                                (failure.GetProperty("issue").GetString())
                                "COPY_DESTINATION_EXISTS"
                                "A competing copy reports the occupied destination"

                        copied.ExitCode, bytes),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                ))

        let outcomes = Task.WhenAll(writers).GetAwaiter().GetResult()

        let winners =
            outcomes
            |> Array.choose (fun (code, bytes) -> if code = 0 then Some bytes else None)

        Expect.hasLength winners 1 "Exactly one concurrent writer acknowledges publication"

        Expect.sequenceEqual
            (File.ReadAllBytes path)
            winners[0]
            "The acknowledged writer supplied the complete profile"

        Expect.equal (File.GetUnixFileMode path) privateMode "The published profile is private"

        Expect.sequenceEqual
            (Directory.GetFileSystemEntries((Path.GetDirectoryName path |> nonNull)))
            [ path ]
            "Copies remove staging entries"

    for _, path, original in sources do
        Expect.sequenceEqual
            (File.ReadAllBytes path)
            original
            "Competing copy sources retain their original bytes"

[<Tests>]
let tests =
    testList
        "published CLI profile and shell"
        [
            testCase
                "profile permissions sources and secret refusals"
                (withCli (fun _ directory cli -> profile directory cli))
            testCase
                "redirected streams follow the selected format"
                (withCli (fun _ directory cli -> streams directory cli))
            testCase
                "repair commands follow the effective setting source"
                (withCli (fun _ directory cli -> repairSources directory cli))
            testCase
                "exact configured issuer text is compared after HTTPS discovery"
                (withCli (fun _ directory cli -> issuerIdentity directory cli))
            testCase
                "trust-root repair copies a profile without changing its public endpoints"
                (withCli (fun _ directory cli ->
                    withRejectingProxy (systemTrustRepair directory cli)))
            testCase
                "copy faults identify the destination and preserve both profiles"
                (withCli (fun _ directory cli -> copyDestination directory cli))
            testCase
                "concurrent profile copies acknowledge only the writer whose private bytes survive"
                (withCli (fun _ directory cli -> concurrentCopies directory cli))
            testCase
                "native terminal history, inherited signals, EOF and automation refusal"
                (withCli terminal)
        ]
    |> testSequenced
