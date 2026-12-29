module internal ClaimGrind.AcceptanceTests.CliInvocationEvidence

open ClaimGrind.Cli

open System.IO
open System.Text
open ClaimGrind.TestSupport
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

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

let private safeStage (source: string) =
    let value = source.Trim()
    let prefix = "driver-refused-after-"

    if
        value = "unknown"
        || value = "unavailable"
        || value = "not-applicable"
        || Set.contains value stages
    then
        value
    elif value.StartsWith(prefix, System.StringComparison.Ordinal) then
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
    | :? System.UnauthorizedAccessException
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

    progress |> Option.exists (fun path -> lost path || lost (path + ".approval"))

let internal browserReturn progress =
    progress
    |> Option.bind (fun path -> readText 512L (path + ".return") |> Result.toOption)
    |> Option.bind CliBrowserReturnEvidence.decode
    |> Option.defaultValue "unavailable"

let private replyCount (source: byte array) =
    source
    |> Array.indexed
    |> Array.fold
        (fun (start, count) (index, value) ->
            if value = byte '\n' then
                let valid = Frames.decode source[start .. index - 1] |> Result.isOk
                index + 1, count + (if valid then 1 else 0)
            else
                start, count)
        (0, 0)
    |> snd

let private localFailureCodes (source: byte array) =
    Encoding.UTF8.GetString(source).Split('\n', System.StringSplitOptions.RemoveEmptyEntries)
    |> Array.choose (fun row ->
        match Frames.decode (Encoding.UTF8.GetBytes row) with
        | Ok {
                 Result = FrameResult.LocalFailure failure
             }
        | Ok {
                 Result = FrameResult.PreparationFailure {
                                                             Cause = PreparationCause.LocalFailure failure
                                                         }
             } -> Some(CliFailure.code failure)
        | _ -> None)
    |> String.concat ","

let private captured stage output errors =
    $"CLI invocation evidence: authStage={safeStage stage}; validReplyFrames={replyCount output}; stdoutBytes={output.Length}; stderrBytes={Array.length errors}; localFailures={localFailureCodes output}"

let internal describe stage (failure: BoundedProcessFailure) =
    captured stage failure.StandardOutput failure.StandardError
    + $"; kind={failure.Kind}; cleanupFailed={failure.CleanupFailed}."

let private report (diagnostics: TextWriter) progress render =
    try
        let stage = progress |> Option.map readStage |> Option.defaultValue "not-applicable"
        let summary = render stage + " browserReturn=" + browserReturn progress
        diagnostics.WriteLine summary

        match System.Environment.GetEnvironmentVariable "CLAIMGRIND_TEST_REPORT_DIRECTORY" with
        | null -> ()
        | directory ->
            let output = Path.Combine(directory, "cli-failure")
            Directory.CreateDirectory output |> ignore

            File.WriteAllText(
                Path.Combine(output, System.Guid.NewGuid().ToString("N") + ".txt"),
                summary
            )
    with
    | :? IOException
    | :? System.ObjectDisposedException -> ()

let internal run expected diagnostics progress (invoke: unit -> ProcessRunner.Result) =
    try
        let result = invoke ()

        if result.ExitCode <> expected then
            report diagnostics progress (fun stage ->
                captured stage result.StandardOutput result.StandardError
                + $"; exitCode={result.ExitCode}.")

        result
    with :? BoundedProcessFailure as failure ->
        report diagnostics progress (fun stage -> describe stage failure)
        reraise ()
