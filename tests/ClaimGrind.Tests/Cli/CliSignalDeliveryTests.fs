module ClaimGrind.Tests.CliSignalDeliveryTests

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Cli
open CliTransportFixture

type private InterleavedErrors(betweenWrites: unit -> unit) =
    inherit MemoryStream()
    let mutable first = true

    override _.Write(bytes: ReadOnlySpan<byte>) =
        base.Write bytes

        if first then
            first <- false
            betweenWrites ()

let private interruptBetweenWrites
    signal
    (attempted: ManualResetEventSlim)
    (completed: ManualResetEventSlim)
    (code: int ref)
    =
    let thread =
        Thread(
            ThreadStart(fun () ->
                attempted.Set()
                code.Value <- signal ()
                completed.Set())
        )

    thread.Start()

    Expect.isTrue
        (attempted.Wait 5000)
        "The signal attempts to interrupt between frame and newline."

    Expect.isTrue
        (SpinWait.SpinUntil(
            (fun () ->
                completed.IsSet
                || (thread.ThreadState &&& ThreadState.WaitSleepJoin) <> ThreadState.Running),
            5000
        ))
        "The signal either blocks on delivery or completes before the newline."

    thread

let private completeRecords (errors: MemoryStream) original =
    let lines =
        Encoding.UTF8.GetString(errors.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)

    for line in lines do
        Expect.isTrue
            (line.StartsWith("Change unconfirmed.", StringComparison.Ordinal)
             || (Frames.admit (bytes line) |> Result.isOk)
             || (Frames.decode (bytes line) |> Result.isOk))
            "Every stderr record is complete even at the forced signal interleaving."

    Expect.equal
        (lines
         |> Array.last
         |> bytes
         |> Frames.admit
         |> CaseBuilders.accepted
         |> Frames.inputBytes)
        (Frames.inputBytes original)
        "The last line remains an exact retry frame."

let private interleaved failing =
    use attempted = new ManualResetEventSlim()
    use completed = new ManualResetEventSlim()
    use output = new MemoryStream()
    let mutable interrupt: Thread option = None
    let mutable signal = fun () -> 0
    let code = ref 0

    let betweenWrites () =
        interrupt <- Some(interruptBetweenWrites signal attempted completed code)

    use errors = new InterleavedErrors(betweenWrites)
    let delivery = FrameDelivery(output, errors, "en")
    signal <- delivery.Interrupt
    delivery.BeginFrame()
    let original = frame "operation.execute"
    delivery.BeforeDispatch original

    if failing then
        Expect.equal
            (delivery.Failure(IOException "synthetic-output-loss"))
            4
            "Output loss stays uncertain."
    else
        delivery.Write(
            CliReply.local CliFailure.ServiceUnavailable
            |> CliReply.forAttempt original DeliveryState.Uncertain
        )

    Expect.isTrue
        ((interrupt |> Option.get).Join 5000)
        "The signal finishes after the stderr record."

    Expect.equal code.Value 4 "Interrupt retains mutation uncertainty."
    completeRecords errors original

let private cancelledConfirmation () =
    use output = new MemoryStream()
    use errors = new MemoryStream()
    let delivery = FrameDelivery(output, errors, "en")

    let entered =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let answer =
        TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)

    let readLine () =
        entered.SetResult()
        answer.Task.GetAwaiter().GetResult()

    let result =
        Task.Run(fun () -> delivery.Confirm(readLine, fun read -> read () = Some "yes"))

    try
        Expect.isTrue (entered.Task.Wait 5000) "The confirmation is waiting on terminal input"

        Expect.equal
            (delivery.TryInterruptConfirmation())
            (Some true)
            "The first signal claims cancellation"

        Expect.equal
            (delivery.TryInterruptConfirmation())
            (Some false)
            "A repeated signal shares the same publication"

        Expect.isTrue (result.Wait 5000) "Cancellation completes without a terminal answer"
        Expect.isFalse result.Result "The command cannot take the affirmative path"

        let invocation = frame "operation.execute"

        let cancelled =
            CliReply.prepareLocal invocation PreparationStep.Confirmation CliFailure.Cancelled

        delivery.Write cancelled

        Expect.equal
            (output.ToArray())
            (Array.append cancelled.Bytes [| 10uy |])
            "The command owns one complete correlated result"

        Expect.equal
            (delivery.TryInterruptConfirmation())
            (Some false)
            "Cancellation remains owned through publication"
    finally
        answer.TrySetResult(Some "yes") |> ignore

let private approvedConfirmation () =
    use output = new MemoryStream()
    use errors = new MemoryStream()
    let delivery = FrameDelivery(output, errors, "en")

    Expect.isTrue
        (delivery.Confirm((fun () -> Some "yes"), fun read -> read () = Some "yes"))
        "Consent completes"

    let invocation = frame "operation.execute"
    delivery.BeginFrame()
    delivery.BeforeDispatch invocation

    Expect.isNone
        (delivery.TryInterruptConfirmation())
        "An accepted confirmation does not claim a later signal"

    Expect.equal (delivery.Interrupt()) 4 "Post-dispatch interruption retains normal recovery"

    Expect.stringContains
        (Encoding.UTF8.GetString(errors.ToArray()))
        "claimgrind operation get"
        "Recovery guidance survives"

[<Tests>]
let tests =
    testList
        "CLI signal delivery serialization"
        [
            testCase
                "a signal ends one blocked confirmation without duplicate publication"
                cancelledConfirmation
            testCase
                "a signal after confirmed dispatch uses unresolved delivery"
                approvedConfirmation
            testCase "signal cannot split a normal retry frame" (fun () -> interleaved false)
            testCase "signal cannot split output-loss failure records" (fun () -> interleaved true)
        ]
