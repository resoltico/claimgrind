module ClaimGrind.Tests.ShellAuthenticationTests

open System
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Cli
open Expecto
open ShellIdentityFixture
open ShellTestClock

let private reuse () =
    let clock = Clock()
    use provider = new Provider(clock)
    use credentials = session provider
    let first = token credentials

    for _ in 1..5 do
        Expect.isTrue
            (obj.ReferenceEquals(first, token credentials))
            "Commands share the same admitted token"

    Expect.equal provider.SignIns 1 "Only one real PKCE exchange"
    Expect.equal provider.Refreshes 0 "Unexpired token needs no refresh"
    provider.Completed().GetAwaiter().GetResult()

let private rotation () =
    let clock = Clock()
    use provider = new Provider(clock)
    use credentials = session provider
    token credentials |> ignore

    for _ in 1..2 do
        clock.Advance(TimeSpan.FromSeconds 30.)
        let renewed = token credentials
        Expect.isTrue renewed.CanReuse "Fresh token uses its own conservative lifetime"

    Expect.equal provider.SignIns 1 "Expiry refreshes without opening a browser"
    Expect.equal provider.Refreshes 2 "Second refresh proves the rotated token is retained"
    provider.Completed().GetAwaiter().GetResult()

let private omittedRotation () =
    let clock = Clock()
    use provider = new Provider(clock)
    use credentials = session provider
    token credentials |> ignore
    provider.RotateRefresh false

    for _ in 1..2 do
        clock.Advance(TimeSpan.FromSeconds 30.)
        token credentials |> ignore

    Expect.equal provider.Refreshes 2 "Omitted refresh token retains the prior grant token"
    Expect.equal provider.SignIns 1 "No unnecessary browser sign-in"
    provider.Completed().GetAwaiter().GetResult()

let private failureAndDiscard () =
    let clock = Clock()
    use provider = new Provider(clock)
    use credentials = session provider
    token credentials |> ignore
    clock.Advance(TimeSpan.FromSeconds 30.)
    provider.FailRefresh()
    token credentials |> ignore
    Expect.equal provider.Refreshes 1 "Real invalid_grant response is exercised"
    Expect.equal provider.SignIns 2 "Refresh failure discards the grant and signs in again"
    credentials.Discard(CancellationToken.None).GetAwaiter().GetResult()
    token credentials |> ignore
    Expect.equal provider.SignIns 3 "Idle discard removes both access and refresh material"
    Expect.equal provider.Refreshes 1 "A discarded refresh token cannot be reused"
    provider.Completed().GetAwaiter().GetResult()

let private transientRefresh () =
    let clock = Clock()

    let access =
        AccessToken("synthetic-access", 60, clock, clock.GetUtcNow(), clock.GetTimestamp())

    let refresh =
        RefreshToken.Admit "synthetic-refresh"
        |> Result.defaultWith (string >> failtest)

    let grant =
        AuthorizationGrant(access, refresh, Uri "https://identity.example.test/token", None)

    let mutable acquisitions = 0
    let mutable refreshes = 0

    use credentials =
        new MemoryTokenSession(
            (fun _ ->
                acquisitions <- acquisitions + 1

                Task.FromResult(
                    if acquisitions = 1 then
                        Ok grant
                    else
                        Error AccessFailure.OidcTokenUnavailable
                )),
            (fun _ _ ->
                refreshes <- refreshes + 1
                Task.FromResult(Error AccessFailure.OidcTokenUnavailable))
        )

    Expect.isFalse (credentials.IsCurrent access) "A new session has no current grant"
    token credentials |> ignore
    Expect.isTrue (credentials.IsCurrent access) "The acquired grant is current"
    clock.Advance(TimeSpan.FromSeconds 31.)
    let result = credentials.Token(CancellationToken.None).GetAwaiter().GetResult()

    Expect.equal
        (Result.map ignore result)
        (Error AccessFailure.OidcTokenUnavailable)
        "A temporary issuer failure remains a temporary failure"

    Expect.equal refreshes 1 "The refresh path was exercised"
    Expect.equal acquisitions 1 "An outage does not start a new sign-in"

    let retry = credentials.Token(CancellationToken.None).GetAwaiter().GetResult()
    Expect.isError retry "A later explicit attempt still reports the outage"
    Expect.equal refreshes 2 "The failed refresh keeps the grant for a later retry"
    Expect.equal acquisitions 1 "The later refresh also makes no sign-in attempt"

let private manualSignIn () =
    task {
        let directory = Directory.CreateTempSubdirectory "claimgrind-launcher-"

        try
            let missing = Path.Combine(directory.FullName, "missing")
            let failing = Path.Combine(directory.FullName, "failing")

            File.WriteAllText(
                failing,
                "#!/bin/sh\nprintf 'unexpected stdout'\nprintf 'unexpected stderr' >&2\nexit 19\n"
            )

            File.SetUnixFileMode(
                failing,
                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
            )

            for launcher in [ missing; failing ] do
                let clock = Clock()
                use provider = new Provider(clock)
                use errors = new StringWriter()
                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 8.)

                let! result =
                    InteractiveAuthorization.obtainWith
                        {
                            Clock = provider.Clock
                            Launch = LoopbackTransport.launchWith launcher
                            Language = "en"
                            ShowAddress =
                                fun address ->
                                    InteractiveAuthorization.manualSignIn errors "en" address
                                    provider.Launch address |> ignore
                        }
                        provider
                        provider.Issuer
                        "synthetic-cli"
                        deadline.Token

                Expect.isOk result "Manual opening completes the real authorization flow"
                do! provider.Completed()

                Expect.stringContains
                    (errors.ToString())
                    "Open this address in your browser to sign in: https://identity.example.test/"
                    "The URL goes to the configured error writer"

                Expect.isFalse
                    (errors.ToString().Contains "unexpected")
                    "Child output does not enter the CLI output"
        finally
            directory.Delete(true)
    }

[<Tests>]
let tests =
    testList
        "shell authentication"
        [
            testCase
                "temporary refresh interruption retains the grant without a new sign-in"
                transientRefresh
            testTask "missing and failed browser launchers print to stderr and await manual sign-in" {
                do! manualSignIn ()
            }
            testTask "interactive sign-in distinguishes an unavailable metadata endpoint" {
                let provider =
                    { new HttpMessageHandler() with
                        override _.SendAsync(_, _) =
                            Task.FromException<HttpResponseMessage>(
                                HttpRequestException("Synthetic connection refusal")
                            )
                    }

                try
                    let! result =
                        InteractiveAuthorization.obtainWith
                            {
                                Clock = TimeProvider.System
                                Launch =
                                    fun _ _ ->
                                        failtest
                                            "Unavailable metadata must stop before browser launch"
                                Language = "en"
                                ShowAddress = fun _ -> failtest "No browser address is available"
                            }
                            provider
                            (Uri "https://issuer.example/")
                            "synthetic-cli"
                            CancellationToken.None

                    match result with
                    | Error AccessFailure.OidcMetadataUnavailable -> ()
                    | other -> failtestf "Expected unavailable metadata, got %A" other
                finally
                    provider.Dispose()
            }
            testCase "many commands share one real PKCE sign-in" reuse
            testCase "expiry refreshes and rotates the memory-only token" rotation
            testCase "refresh omission retains the current token" omittedRotation
            testCase "refresh failure signs in again and discard prevents reuse" failureAndDiscard
        ]
