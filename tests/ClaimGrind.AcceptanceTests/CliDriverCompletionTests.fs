module ClaimGrind.AcceptanceTests.CliDriverCompletionTests

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks
open Expecto
open ClaimGrind.TestSupport

let private result code : ProcessRunner.Result =
    {
        ExitCode = code
        StandardOutput = [||]
        StandardError = [||]
    }

let private withProgress action =
    let directory = FixtureFiles.directory ()

    try
        action (Path.Combine(directory, "progress"))
    finally
        Directory.Delete(directory, true)

let private delayedCompletion () =
    withProgress (fun progress ->
        File.WriteAllText(progress, "callback-observed")

        let closed =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let closing =
            task {
                do! closed.Task
                do! Task.Delay 50
                File.WriteAllText(progress + ".closed.tmp", "closed\n")
                File.Move(progress + ".closed.tmp", progress + ".closed")
            }

        let expected = result 0

        let actual =
            CliDriverCompletion.run 3000 TextWriter.Null (Some progress) 0 (fun () ->
                closed.SetResult()
                expected)

        try
            Expect.equal
                (File.ReadAllText(progress + ".closed"))
                "closed\n"
                "The next invocation waits for actual driver cleanup"
        finally
            closing.GetAwaiter().GetResult()

        Expect.isTrue
            (obj.ReferenceEquals(actual, expected))
            "The original successful result survives")

let private incompleteCompletion () =
    withProgress (fun progress ->
        for receipt in
            [
                None
                Some "failed\n"
                Some "not-started\n"
                Some "private-marker"
                Some(String('x', 13))
            ] do
            File.WriteAllText(progress, "callback-observed")

            receipt
            |> Option.iter (fun value -> File.WriteAllText(progress + ".closed", value))

            use diagnostics = new StringWriter()

            Expect.throws
                (fun () ->
                    CliDriverCompletion.run 20 diagnostics (Some progress) 0 (fun () -> result 0)
                    |> ignore)
                "A successful authenticated result cannot hide absent or failed cleanup"

            Expect.isFalse
                (diagnostics.ToString().Contains "private-marker")
                "Receipt contents stay private"

            File.Delete(progress + ".closed")

        File.Delete progress

        Expect.throws
            (fun () ->
                CliDriverCompletion.run 3000 TextWriter.Null (Some progress) 0 (fun () ->
                    result 0)
                |> ignore)
            "Interactive success requires evidence that the driver actually started")

/// The browser of the approval outlives the closed one of the sign-in before it.
let private approvalCompletion () =
    withProgress (fun progress ->
        for path in [ progress; progress + ".approval" ] do
            File.WriteAllText(path, "callback-observed")

        File.WriteAllText(progress + ".closed", "closed\n")

        let complete () =
            CliDriverCompletion.run 20 TextWriter.Null (Some progress) 0 (fun () -> result 0)
            |> ignore

        Expect.throws complete "The browser of the approval is still open"
        File.WriteAllText(progress + ".approval.closed", "closed\n")
        complete ())

let private noLaunchRefusal () =
    withProgress (fun progress ->
        let refused = result 3
        let timer = Stopwatch.StartNew()

        let actual =
            CliDriverCompletion.run 3000 TextWriter.Null (Some progress) 3 (fun () -> refused)

        Expect.isTrue
            (obj.ReferenceEquals(actual, refused))
            "Pre-launch refusal retains its result"

        Expect.isLessThan
            timer.ElapsedMilliseconds
            1000L
            "An absent driver requires no cleanup wait"

        File.WriteAllText(progress, "driver-started")
        File.WriteAllText(progress + ".closed", "not-started\n")

        let withoutBrowser =
            CliDriverCompletion.run 3000 TextWriter.Null (Some progress) 3 (fun () -> refused)

        Expect.isTrue
            (obj.ReferenceEquals(withoutBrowser, refused))
            "A driver that never obtained a browser has no browser cleanup outstanding")

let private retainedFailures () =
    withProgress (fun progress ->
        File.WriteAllText(progress, "driver-started")
        File.WriteAllText(progress + ".closed", "failed\n")
        let refused = result 3

        let actual =
            CliDriverCompletion.run 100 TextWriter.Null (Some progress) 0 (fun () -> refused)

        Expect.isTrue
            (obj.ReferenceEquals(actual, refused))
            "Cleanup failure preserves an unexpected result"

        let failure = BoundedProcessFailure(Deadline, [||], [||], false)
        let mutable observed = None

        try
            CliDriverCompletion.run 1 TextWriter.Null (Some progress) 0 (fun () -> raise failure)
            |> ignore
        with error ->
            observed <- Some error

        Expect.isTrue
            (observed |> Option.exists (fun error -> obj.ReferenceEquals(error, failure)))
            "Cleanup failure preserves the identical original process exception"

        File.Delete(progress + ".closed")
        let elapsed = Stopwatch.StartNew()
        use diagnostics = new StringWriter()

        let afterDeadline =
            CliDriverCompletion.run 0 diagnostics (Some progress) 0 (fun () -> refused)

        Expect.isTrue
            (obj.ReferenceEquals(afterDeadline, refused))
            "The expired original budget is retained"

        Expect.stringContains
            (diagnostics.ToString())
            "completion=deadline"
            "Exhaustion is explicit"

        Expect.isLessThan
            elapsed.ElapsedMilliseconds
            1000L
            "Cleanup never starts another timeout budget")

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
                    (CliInvocationEvidence.signInLost (Some progress))
                    expected
                    $"{path} {stage}, closed {closed}")

    Expect.isFalse (CliInvocationEvidence.signInLost None) "A CLI without a browser waits for none"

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
                BoundedProcess.runUntilLost
                    (fun () -> CliInvocationEvidence.signInLost (Some progress))
                    start
                    None
                    64
                    20_000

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

[<Tests>]
let tests =
    testList
        "published CLI browser ownership"
        [
            testCase "a sign-in is lost only before its submission" lostSignIn
            testCase "a failed browser ends only a CLI that waits for nothing" failedBrowser
            testCase "driver cleanup completes before another invocation" delayedCompletion
            testCase
                "successful authentication requires bounded closed cleanup evidence"
                incompleteCompletion
            testCase "the browser of an approval is awaited too" approvalCompletion
            testCase "pre-launch refusal does not wait for a nonexistent driver" noLaunchRefusal
            testCase "cleanup failure preserves the original result and exception" retainedFailures
        ]
