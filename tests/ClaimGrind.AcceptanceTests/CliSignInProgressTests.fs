module ClaimGrind.AcceptanceTests.CliSignInProgressTests

open System
open System.Diagnostics
open System.IO
open Expecto
open ClaimGrind.TestSupport

let private withProgress action =
    let directory = FixtureFiles.directory ()

    try
        action (Path.Combine(directory, "progress"))
    finally
        Directory.Delete(directory, true)

/// Only a browser that closed before it submitted the sign-in leaves the CLI waiting for nothing.
let private lostSignIn () =
    for path in [ ""; ".approval" ] do
        for stage, closed, expected in
            [
                "launcher-started", true, true
                "driver-started", true, true
                "authorization-not-pushed", true, true
                "driver-refused-after-browser-missing", true, true
                "driver-refused-after-password-filled", true, true
                "driver-started", false, false
                "driver-refused-after-browser-missing", false, false
                "driver-refused-after-login-submission-started", true, false
                "driver-refused-after-callback-wait-started", true, false
                "callback-observed", true, false
                "wrong-state-delivered", true, false
            ] do
            withProgress (fun progress ->
                File.WriteAllText(progress + path, stage)

                if closed then
                    File.WriteAllText(progress + path + ".closed", "closed\n")

                Expect.equal
                    (CliSignInProgress.signInLost progress)
                    expected
                    $"{path} {stage}, closed {closed}")


/// A stand-in CLI whose browser fails at once, and which ends by itself a second later.
let private waitingProcess stage =
    withProgress (fun progress ->
        let start =
            ProcessStartInfo(
                "/bin/sh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        for argument in
            [
                "-c"
                "printf %s \"$2\" > \"$1\"; printf 'closed\\n' > \"$1.closed\"; sleep 1; printf own; exit 3"
                "sh"
                progress
                stage
            ] do
            start.ArgumentList.Add argument

        try
            let result =
                CliSignInProgress.watched (Some progress) (fun lost ->
                    BoundedProcess.runUnlessAbandoned lost start None 64 20_000)

            Ok(result.ExitCode, Text.Encoding.UTF8.GetString result.StandardOutput)
        with :? BoundedProcessFailure as failure ->
            Error failure.Kind)

let private failedBrowser () =
    Expect.equal
        (waitingProcess "driver-refused-after-browser-missing")
        (Error Abandoned)
        "A browser that failed before the submission ends the wait"

    for stage in
        [
            "driver-refused-after-login-submission-started"
            "driver-refused-after-callback-wait-started"
        ] do
        Expect.equal
            (waitingProcess stage)
            (Ok(3, "own"))
            "After the submission the CLI runs on to its own exit"

    Expect.isFalse
        (CliSignInProgress.watched None _.CanBeCanceled)
        "Nothing watches a CLI that waits for no browser"

[<Tests>]
let tests =
    testList
        "published CLI sign-in progress"
        [
            testCase "a sign-in is lost only before its submission" lostSignIn
            testCase "a failed browser ends only a CLI that waits for nothing" failedBrowser
        ]
