module ClaimGrind.AcceptanceTests.PublishedCliProfileTests

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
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
    Expect.isEmpty initial.StandardError "Successful write has no diagnostics"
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
            "interrupt"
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

    Expect.stringContains
        refused
        "export XDG_CONFIG_HOME=\"$(mktemp -d)\""
        "The repair can start with an isolated directory offline"

    Expect.sequenceEqual
        (File.ReadAllBytes profile)
        original
        "Refusing the profile leaves its bytes intact"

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
    finally
        app.StopAsync().GetAwaiter().GetResult()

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
            testCase "native terminal history signals EOF and automation refusal" (withCli terminal)
        ]
    |> testSequenced
