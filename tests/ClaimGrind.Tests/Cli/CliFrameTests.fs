module ClaimGrind.Tests.CliFrameTests

open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.TestSupport

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.Json

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Cli
open CliTransportFixture

type private BrokenOutput() =
    inherit MemoryStream()

    override _.Flush() =
        raise (IOException "synthetic-output-failure")

type private PartialOutput() =
    inherit MemoryStream()

    override _.Write(value: ReadOnlySpan<byte>) =
        base.Write(value.Slice(0, min value.Length 5))
        raise (IOException "synthetic-partial-write")

[<Tests>]
let mintedIdentity =
    testCase "CLI frame delivery labels a minted operation before dispatch" (fun () ->
        let draft =
            Grammar.prepareOffline [ "case"; "open"; "--dry-run" ]
            |> CaseBuilders.accepted
            |> Option.get

        let invocation = Frames.admit draft.Bytes |> CaseBuilders.accepted
        let operation = Frames.operationId invocation |> Option.get
        use output = new MemoryStream()
        use errors = new MemoryStream()
        let delivery = FrameDelivery(output, errors, "en")
        delivery.BeginFrame()
        delivery.BeforeDispatch invocation
        delivery.BeforeDispatch invocation

        Expect.equal
            (Encoding.UTF8.GetString(errors.ToArray()))
            ("operation-id " + operation.ToString("D") + "\n")
            "The machine operation ID is emitted once before acceptance")

let private deliveryKnowledge () =
    use output = new MemoryStream()
    use errors = new MemoryStream()
    let delivery = ClaimGrind.Cli.FrameDelivery(output, errors, "en")
    delivery.BeginFrame()
    Expect.equal (delivery.Interrupt()) 130 "Before dispatch cancellation"
    let mutation = ClaimGrind.Cli.FrameDelivery(output, errors, "en")
    mutation.BeginFrame()
    mutation.BeforeDispatch(frame "operation.execute")
    Expect.equal (mutation.Interrupt()) 4 "Cancellation after mutation dispatch"
    let completed = ClaimGrind.Cli.FrameDelivery(output, errors, "en")
    completed.BeginFrame()
    completed.BeforeDispatch(frame "operation.execute")
    completed.Write(CliReply.local CliFailure.InvalidResponse)
    completed.BeginFrame()

    Expect.equal
        (completed.Interrupt())
        130
        "Next frame does not inherit flushed mutation knowledge"

    use broken = new BrokenOutput()
    let lost = ClaimGrind.Cli.FrameDelivery(broken, errors, "en")
    lost.BeginFrame()
    lost.BeforeDispatch(frame "operation.execute")

    try
        lost.Write(CliReply.local CliFailure.ServiceUnavailable)
        failtest "Expected broken output"
    with CliDiscovery.OutputFailed _ as error ->
        Expect.equal (lost.Failure error) 4 "Stdout loss retains uncertainty"

let private readOutputFailure () =
    for dispatched in [ false; true ] do
        use output = new BrokenOutput()
        use errors = new MemoryStream()
        let delivery = FrameDelivery(output, errors, "en")
        let invocation = frame "case.get"
        delivery.BeginFrame()
        delivery.Prepare invocation

        if dispatched then
            delivery.BeforeDispatch invocation

        try
            delivery.Write(CliReply.local CliFailure.ServiceUnavailable)
            failtest "Expected output flush failure"
        with CliDiscovery.OutputFailed _ as error ->
            Expect.equal (delivery.Failure error) 3 "A failed read output is a definite failure"

        Expect.isEmpty (errors.ToArray()) "There is no mutation recovery information for a read"

let private partialOutputKnowledge () =
    for endpoint, code in [ "operation.execute", 4; "case.get", 3 ] do
        use output = new PartialOutput()
        use errors = new MemoryStream()
        let delivery = FrameDelivery(output, errors, "en")
        let invocation = frame endpoint
        let mutable published = false
        delivery.BeginFrame()
        delivery.BeforeDispatch invocation

        let reply =
            { CliReply.local CliFailure.ServiceUnavailable with
                AfterPublication = Some(fun () -> published <- true)
            }

        try
            delivery.Write reply
            failtest "Expected partial stdout write failure"
        with CliDiscovery.OutputFailed _ as error ->
            Expect.equal
                (delivery.Failure error)
                code
                "Partial output preserves delivery classification"

        Expect.equal output.Length 5L "Only a partial frame was written"
        Expect.isFalse published "Recovery cleanup waits for a complete published result"

        if code = 4 then
            Expect.stringContains
                (System.Text.Encoding.UTF8.GetString(errors.ToArray()))
                "operation get"
                "A failed stdout frame leaves actionable recovery guidance on stderr"

        use brokenErrors = new PartialOutput()
        let both = FrameDelivery(output, brokenErrors, "en")
        both.BeginFrame()
        both.BeforeDispatch invocation

        let lost = CliDiscovery.OutputFailed(IOException "synthetic-both-streams-failed")

        Expect.equal
            (both.Failure lost)
            code
            "Both output sinks can fail without changing the verdict"

let private recorded invocation =
    let operation = Frames.operationId invocation |> Option.get

    let receipt =
        ClaimGrind.TestSupport.HandlerStub.receipt operation "CC-XE9K-MAK4-MB6P-FXMR-33"

    CliReply.result
        invocation
        (CliReplies.writeData
            Api.operationExecute
            {
                OperationId = operation
                Outcome = ExecuteResult.Accepted receipt
            })
    |> CaseBuilders.accepted

/// Gives the signal once a part of the reply is out.
type private InterruptedOutput(signal: unit -> unit) =
    inherit MemoryStream()
    let mutable given = false

    override _.Write(bytes: ReadOnlySpan<byte>) =
        base.Write(bytes.Slice(0, bytes.Length / 2))

        if not given then
            given <- true
            signal ()

        base.Write(bytes.Slice(bytes.Length / 2))

let private interruptedReply () =
    for endpoint, reply, code in
        [
            "operation.execute", recorded, 3
            "case.get", (fun _ -> CliReply.local CliFailure.ServiceUnavailable), 130
        ] do
        use errors = new MemoryStream()
        let codes = ResizeArray<int>()
        let mutable interrupt = fun () -> 0

        use output =
            new InterruptedOutput(fun () ->
                codes.Add(interrupt ())
                codes.Add(interrupt ()))

        let delivery = FrameDelivery(output, errors, "en")
        interrupt <- delivery.Interrupt
        let invocation = frame endpoint
        delivery.BeginFrame()
        delivery.BeforeDispatch invocation
        delivery.Write(reply invocation)

        Expect.sequenceEqual codes [ code; code ] $"{endpoint}: the exit code of each signal"

        let expected =
            if code = 3 then
                let operation = Frames.operationId invocation |> Option.get
                "Change recorded (" + operation.ToString("D") + ").\n"
            else
                ""

        Expect.equal
            (Encoding.UTF8.GetString(errors.ToArray()))
            expected
            $"{endpoint}: a recorded change is reported once, and a read has nothing to report"

let private interruptedAfterReply () =
    use output = new MemoryStream()
    use errors = new MemoryStream()
    let delivery = FrameDelivery(output, errors, "en")
    let invocation = frame "operation.execute"
    delivery.BeginFrame()
    delivery.BeforeDispatch invocation
    delivery.Write(recorded invocation)

    Expect.equal
        (delivery.Interrupt())
        0
        "The complete reply said that the change is recorded, so 130 would deny it"

    Expect.isEmpty (errors.ToArray()) "A delivered reply needs no notice"
    use next = new MemoryStream()
    let following = FrameDelivery(next, errors, "en")
    following.BeginFrame()
    following.BeforeDispatch invocation
    following.Write(recorded invocation)
    following.BeginFrame()
    Expect.equal (following.Interrupt()) 130 "The next request was not sent"

let private recordedOutputFailure () =
    use output = new BrokenOutput()
    use errors = new MemoryStream()
    let delivery = FrameDelivery(output, errors, "en")
    let invocation = frame "operation.execute"
    let operation = Frames.operationId invocation |> Option.get
    let reply = recorded invocation
    delivery.BeginFrame()
    delivery.BeforeDispatch invocation

    try
        delivery.Write reply
        failtest "Expected a closed stdout"
    with CliDiscovery.OutputFailed _ as error ->
        Expect.equal
            (delivery.Failure error)
            3
            "An acknowledged write is never uncertain after stdout fails"

    let explanation = Encoding.UTF8.GetString(errors.ToArray())

    Expect.stringContains
        explanation
        ("Change recorded (" + operation.ToString("D") + ").")
        "Stderr gives the acknowledged operation identity"

    Expect.isFalse
        (explanation.Contains("UNCERTAIN", StringComparison.Ordinal))
        "No retry is proposed after acknowledged acceptance"

let private readerBounds () =
    for length, expected in [ FrameReader.MaximumBytes, false; FrameReader.MaximumBytes + 1, true ] do
        use input = new MemoryStream(Array.create length (byte 'x'))

        Expect.equal
            (FrameReader.readDocument input = InputFrame.TooLarge)
            expected
            "Bounded document"

        input.Position <- 0L
        Expect.equal (FrameReader.readLine input = InputFrame.TooLarge) expected "Bounded line"

    for text in [ ""; "\n"; "{}\r\n"; "{}" ] do
        use input = new MemoryStream(bytes text)

        match FrameReader.readLine input with
        | InputFrame.Bytes value ->
            Expect.isTrue (value.Length <= text.Length) "Bounded line preserves JSON whitespace"
        | InputFrame.EndOfInput -> Expect.equal text "" "Only EOF is empty input"
        | InputFrame.TooLarge -> failtest "Short input cannot overflow"

    for hostile in
        [
            bytes ""
            bytes "{}"
            [| 0xffuy |]
            bytes "{\"endpoint\":\"session\",\"input\":{},\"extra\":true}"
        ] do
        let mutable called = false

        let code, output, _ =
            call hostile (fun _ _ _ ->
                called <- true
                Task.FromResult(CliReply.local CliFailure.ServiceUnavailable))

        Expect.equal code 64 "Invalid framing is a local precondition failure"
        Expect.isFalse called "Admission precedes authentication and transport"
        Expect.isOk (Frames.decode output) "One protocol failure reply"

let private sessionLines () =
    let document = frameBytes (frame "case.get") |> Encoding.UTF8.GetString
    use input = new MemoryStream(bytes (document + "\r\n{}\n" + document + "\n"))
    use output = new MemoryStream()
    use errors = new MemoryStream()
    let mutable invoked = 0

    use processor =
        RemoteFrameProcessor.ForTest(
            input,
            output,
            errors,
            (fun _ _ _ ->
                invoked <- invoked + 1
                Task.FromResult(CliReply.local CliFailure.ServiceUnavailable)),
            (fun _ -> Task.FromResult())
        )

    Expect.equal
        (processor.Session CancellationToken.None)
        64
        "A local precondition failure takes precedence over a definite failure"

    Expect.equal invoked 2 "Bad middle frame is rejected independently"

    let lines =
        Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)

    Expect.equal lines.Length 3 "One reply for each line"

    for line in lines do
        Expect.isOk (Frames.decode (bytes line)) "Every response is a valid frame"

let private uncertainSession () =
    let first = frameBytes (frame "operation.execute") |> Encoding.UTF8.GetString
    let next = frameBytes (frame "case.get") |> Encoding.UTF8.GetString
    use input = new MemoryStream(bytes (first + "\n" + next + "\n"))
    use output = new MemoryStream()
    use errors = new MemoryStream()
    let mutable invoked = 0

    use processor =
        RemoteFrameProcessor.ForTest(
            input,
            output,
            errors,
            (fun invocation dispatched _ ->
                invoked <- invoked + 1
                dispatched ()
                let reply = CliReply.local CliFailure.ServiceUnavailable

                Task.FromResult(
                    if (frameEndpoint invocation |> Api.executesLedger) then
                        CliReply.unknown reply
                    else
                        reply
                )),
            (fun _ -> Task.FromResult())
        )

    Expect.equal
        (processor.Session CancellationToken.None)
        4
        "A later frame cannot hide mutation uncertainty"

    Expect.equal invoked 1 "Uncertainty ends the session at the replayable frame"

let private helpJson arguments =
    match CliInvocations.admit ("help" :: arguments @ [ "--format"; "json" ]) with
    | Ok(CliInvocation.CommandHelp(words, language, true)) ->
        Discovery.commandHelpJson language words
    | Ok(CliInvocation.Help(topic, language, true)) ->
        Some(
            Discovery.helpJson
                language
                (CliTopic.token topic)
                (ContractDiscovery.helpTopic language topic)
                CommandGrammar.operations
        )
    | _ -> None

let private schema arguments =
    match ClaimGrind.Cli.CliInvocations.admit ("schema" :: arguments) with
    | Ok(ClaimGrind.Cli.CliInvocation.Schema selection) -> Discovery.schema selection
    | _ -> None

let private offlineDiscovery () =
    for language, label in
        [ "en", "List payments"; "lv", "Uzskaitīt maksājumus"; "ar", "عرض الدفعات" ] do
        let document =
            helpJson [ "case"; "--language"; language ]
            |> Option.defaultWith (fun () -> failtest "Overview help required")
            |> StrictJson.read Limits.MaximumResponseBytes
            |> CaseBuilders.accepted

        let text =
            match JsonValue.tryMember "text" document with
            | Some(JsonValue.String text) -> text
            | _ -> failtest "Overview must supply text"

        Expect.stringContains
            text
            ("payments — " + label)
            "Every required language describes the case payments command offline"

    for args in [ []; [ "case"; "open" ]; [ "people"; "register" ]; [ "context" ] ] do
        Expect.isSome (helpJson args) "Offline catalogue read"

    for args in
        [
            [ "invocation" ]
            [ "response" ]
            [ "operation.execute"; "request" ]
            [ "host-failure" ]
        ] do
        Expect.isSome (schema args) "Offline schemas"

    Expect.isNone (helpJson [ "unsupported.synthetic" ]) "Unsupported selector refused"
    Expect.isNone (schema [ "unsupported.synthetic" ]) "Unknown schema refused"

let private exampleFrames () =
    let root = ClaimGrind.TestSupport.RepositoryRoot.find ()

    let files =
        Directory.GetFiles(Path.Combine(root, "examples"), "*.json") |> Array.sort

    Expect.equal files.Length 9 "Every published example frame is reached"
    let mutable current: CaseFamily option = None

    for index, path in Array.indexed files do
        let input =
            StrictJson.read Limits.MaximumRequestBytes (File.ReadAllBytes path)
            |> CaseBuilders.accepted
            |> function
                | JsonValue.Object [ "endpoint", endpoint; "input", JsonValue.Object fields ] when
                    index = 0
                    ->
                    JsonValue.Object
                        [
                            "endpoint", endpoint
                            "input",
                            JsonValue.Object(
                                fields
                                @ [
                                    "operationId",
                                    JsonValue.String "10000000-0000-7000-8000-000000000001"
                                ]
                            )
                        ]
                | frame -> frame
            |> WireWriter.bytes

        let invocation = Frames.admit input |> CaseBuilders.accepted

        Expect.equal
            (frameEndpoint invocation |> Api.id)
            "operation.execute"
            "Shared execution endpoint"

        let submission =
            Api.operationExecute.Input.Read "$" (Frames.input invocation)
            |> CaseBuilders.accepted

        let command = Submissions.command submission
        let selected = ClaimGrind.Domain.Tasks.Registry.find submission.Task |> Option.get

        let stamp =
            {
                SubjectStamp.Position =
                    EffectPosition.create (CaseFixtures.sequence (int64 index + 1L)) 0 |> Option.get
                OperationId = OperationId.create submission.OperationId |> Option.get
                Authority = Authority.Actor ClaimGrind.Tests.TaskBuilders.actorId
                RecordedAt = DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero)
            }

        let context =
            {
                TaskContext.Stamp = stamp
                Decision =
                    { (ClaimGrind.Tests.TaskBuilders.context (index + 1)).Decision with
                        BusinessDate = Some(DateOnly(2026, 10, 15))
                        ObservedAt = stamp.RecordedAt
                        Lifetime = DecisionLifetime.Recorded
                    }
            }

        let changes =
            let environment = ClaimGrind.Tests.TaskBuilders.environment
            let facts = current |> Option.map DecisionFacts.fromReplay

            match selected with
            | ClaimGrind.Domain.Tasks.Task.Opening task ->
                task.Admit context environment facts command.Binding command.Inputs
                |> Result.bind (fun opening ->
                    ClaimGrind.Domain.Tasks.Case.Open.accept
                        (CaseFixtures.reference "CC-H4NE-ZPWS-Y472-2RC6-73")
                        None
                        opening)
            | ClaimGrind.Domain.Tasks.Task.Family task ->
                let binding =
                    match command.Binding, facts with
                    | Binding.CaseErase(target, revision, ErasureReview.Token token), Some facts ->
                        Binding.CaseErase(
                            target,
                            revision,
                            ErasureReview.Accepted(
                                facts.Sequence,
                                ClaimGrind.RecordFormat.OperationIntent.reviewCommitment token
                            )
                        )
                    | _ -> command.Binding

                task.Decide context environment facts binding command.Inputs
            | _ -> failtest "Case task expected"
            |> CaseBuilders.accepted

        current <-
            changes
            |> List.fold
                (fun state change -> CaseFamily.apply state change |> CaseBuilders.accepted |> Some)
                current

        Expect.equal
            (current.Value.Case.Revision |> Revision.value)
            (int64 (index + 1))
            "Example revision sequence"

    let final = current.Value

    Expect.equal
        (CaseReference.format final.Reference)
        "CC-H4NE-ZPWS-Y472-2RC6-73"
        "Original reference retained"

    Expect.equal final.Case.Value.Lifecycle Lifecycle.Erased "Explicit erasure"

[<Tests>]
let tests =
    testList
        "CLI frame delivery"
        [
            testCase
                "all published example frames admit and follow the Domain lifecycle"
                exampleFrames
            testCase
                "cancellation and stdout loss preserve current frame knowledge"
                deliveryKnowledge
            testCase
                "read output failures distinguish dispatched and unsent attempts"
                readOutputFailure
            testCase
                "partial stdout and stderr failures preserve delivery knowledge"
                partialOutputKnowledge
            testCase "an accepted reply survives a closed stdout as recorded" recordedOutputFailure
            testCase "a signal during a reply reports a recorded change" interruptedReply
            testCase "a signal after a whole reply does not deny its change" interruptedAfterReply
            testCase "bounded documents and NDJSON reject invalid frames before I/O" readerBounds
            testCase
                "uncertainty ends a session before another frame can overwrite exit four"
                uncertainSession
            testCase "sessions emit one validated reply per line" sessionLines
            testCase "discovery reads the shared catalogue without credentials" offlineDiscovery
        ]
