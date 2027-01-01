/// What the test browser of a CLI sign-in, or of an approval, recorded about its progress.
module internal ClaimGrind.AcceptanceTests.CliSignInProgress

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

let private stages =
    set
        [
            "start"
            "launcher-started"
            "driver-started"
            "authorization-not-pushed"
            "browser-launch-started"
            "browser-missing"
            "browser-launched"
            "context-created"
            "page-created"
            "authorization-navigation-started"
            "authorization-opened"
            "login-form-missing"
            "username-filled"
            "password-filled"
            "login-submission-started"
            "login-submitted"
            "callback-wait-started"
            "callback-observed"
            "wrong-state-delivered"
        ]

let internal safeStage (source: string) =
    let value = source.Trim()
    let prefix = "driver-refused-after-"

    if
        value = "unknown"
        || value = "unavailable"
        || value = "not-applicable"
        || Set.contains value stages
    then
        value
    elif value.StartsWith(prefix, StringComparison.Ordinal) then
        let stage = value.Substring(prefix.Length)

        if Set.contains stage stages then
            prefix + stage
        else
            "unknown"
    else
        "unknown"

let private readText maximum path =
    try
        use source =
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)

        let length = source.Length

        if length > maximum then
            Error "unknown"
        else
            let bytes = Array.zeroCreate<byte>(int length)
            source.ReadExactly(bytes)
            UTF8Encoding(false, true).GetString bytes |> Ok
    with
    | :? IOException
    | :? UnauthorizedAccessException
    | :? DecoderFallbackException -> Error "unavailable"

let internal readStage path =
    match readText 128L path with
    | Ok value -> safeStage value
    | Error category -> category

/// Where a browser that has closed cannot have submitted anything. The driver leaves the first three
/// without a prefix when it refuses to launch.
let private closedBeforeSubmission =
    let refused =
        [
            "driver-started"
            "browser-launch-started"
            "browser-missing"
            "browser-launched"
            "context-created"
            "page-created"
            "authorization-navigation-started"
            "authorization-opened"
            "login-form-missing"
            "username-filled"
            "password-filled"
        ]
        |> List.map (fun stage -> "driver-refused-after-" + stage)

    set ([ "launcher-started"; "driver-started"; "authorization-not-pushed" ] @ refused)

/// Whether the browser of a sign-in, or of an approval, closed before it submitted anything. Nothing
/// can return to the CLI then, which would wait two minutes, as it does for a person. The driver
/// cannot end that wait: the CLI pushes its request, so the browser never learns the callback address.
let internal signInLost progress =
    // The driver writes its last stage before the receipt.
    let lost path =
        File.Exists(path + ".closed")
        && Set.contains (readStage path) closedBeforeSubmission

    lost progress || lost (progress + ".approval")

/// Runs a CLI and cancels its token once the browser that it waits for is lost. A CLI without a browser
/// gets a token that nobody cancels, and nothing watches it.
let internal watched progress (run: CancellationToken -> 'result) =
    match progress with
    | None -> run CancellationToken.None
    | Some path ->
        use lost = new CancellationTokenSource()
        use ended = new CancellationTokenSource()

        let watching =
            task {
                while not (lost.IsCancellationRequested || ended.IsCancellationRequested) do
                    if signInLost path then
                        lost.Cancel()
                    else
                        do! Task.Delay(100, ended.Token)
            }

        try
            run lost.Token
        finally
            ended.Cancel()

            try
                watching.GetAwaiter().GetResult()
            with :? OperationCanceledException ->
                ()

let internal browserReturn progress =
    progress
    |> Option.bind (fun path -> readText 512L (path + ".return") |> Result.toOption)
    |> Option.bind CliBrowserReturnEvidence.decode
    |> Option.defaultValue "unavailable"
