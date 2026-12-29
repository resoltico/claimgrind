module ClaimGrind.Tests.ReviewedTransportTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Cli
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.TestSupport

let private required result =
    result |> Result.defaultWith (fun error -> failtestf "%A" error)

let private sync (pending: Task<'value>) = pending.GetAwaiter().GetResult()
let private installation = Guid.Parse "90000000-0000-4000-8000-000000000001"
let private otherInstallation = Guid.Parse "90000000-0000-4000-8000-000000000002"

type private Clock() =
    inherit TimeProvider()
    let mutable now = DateTimeOffset.UtcNow
    override _.GetUtcNow() = now
    override _.GetTimestamp() = now.UtcTicks
    override _.TimestampFrequency = TimeSpan.TicksPerSecond
    member _.Advance duration = now <- now.Add duration

let private token (clock: Clock) =
    AccessTokens.fromPartsAt
        {
            Clock = clock
            Utc = clock.GetUtcNow()
            Timestamp = clock.GetTimestamp()
        }
        "Bearer"
        "synthetic-token"
        3600
    |> required

let private configuration =
    RemoteConfiguration.fromSettings (function
        | CliSetting.ServiceUrl -> Some "https://service.example/"
        | CliSetting.Issuer -> Some "https://issuer.example/"
        | CliSetting.ClientId -> Some "synthetic-client"
        | CliSetting.AuthMode -> Some "interactive"
        | _ -> None)
    |> required

let private contextReply representation installation =
    let data =
        match ResponseExamples.forRepresentation Representation.Data Api.context with
        | RepresentationReply.Data(Outcome.Succeeded data) ->
            match data.Requester with
            | RequesterState.Active actor ->
                { data with
                    Requester =
                        RequesterState.Active
                            { actor with
                                InstallationId = installation
                            }
                }
            | _ -> failtest "Active fixture required"
        | _ -> failtest "Data fixture required"

    match representation with
    | Representation.Data -> RepresentationReply.Data(Outcome.Succeeded data)
    | Representation.Human ->
        RepresentationReply.Human(HumanReplies.read ContextScreen.document (Outcome.Succeeded data))
    |> Codec.encode Api.context.Output

let private operation (request: string) =
    request
    |> Encoding.UTF8.GetBytes
    |> StrictJson.read Limits.MaximumRequestBytes
    |> required
    |> JsonValue.tryMember "operationId"
    |> Option.bind (function
        | JsonValue.String value -> Some(Guid.Parse value)
        | _ -> None)
    |> Option.get

let private previewInput (body: string) =
    body
    |> Encoding.UTF8.GetBytes
    |> Codec.decode Limits.MaximumRequestBytes Api.operationPreview.Input
    |> required

let private previewCore (input: OperationSubmission) =
    let binding = (Submissions.command input).Binding
    let snapshot = ResponseExamples.snapshot

    let selected =
        match Binding.caseTarget binding with
        | Some(CaseSelector.Id id) -> { snapshot with CaseId = id }
        | Some(CaseSelector.Reference reference) ->
            { snapshot with
                Reference = CaseReference.parse reference |> required
            }
        | None -> snapshot

    Reviews.caseReview
        input.Task
        binding
        (Some snapshot)
        selected
        {
            ProductVersion = "synthetic"
            Basis = DomainInputs.workBasis
        }

let private previewReply (input: OperationSubmission) =
    let reviewed = previewCore input |> HumanReviewDocument.ofSubmission input

    RepresentationReply.Human
        {
            OperationId = input.OperationId
            Outcome = HumanPreviewResult.Reviewed reviewed
        }
    |> Codec.encode Api.operationPreview.Output

let private acceptedReply id =
    let receipt =
        ResponseExamples.samples Api.operationExecute.Token
        |> List.pick (fun bytes ->
            match Codec.decode Limits.MaximumResponseBytes Api.operationExecute.Output bytes with
            | Ok(RepresentationReply.Human {
                                               Outcome = HumanExecuteResult.Accepted document
                                           }) -> Some document
            | _ -> None)

    let document =
        { receipt with
            Subject = DocumentSubject.Receipt(OperationId.create id |> Option.get)
            Links = []
        }

    RepresentationReply.Human
        {
            OperationId = id
            Outcome = HumanExecuteResult.Accepted document
        }
    |> Codec.encode Api.operationExecute.Output

let private reply bytes = CliTransportFixture.response 200 bytes

let private representation (request: HttpRequestMessage) =
    if
        request.Headers.Contains Representation.HeaderName
        && (request.Headers.GetValues Representation.HeaderName |> Seq.head) = "HUMAN"
    then
        Representation.Human
    else
        Representation.Data

[<Tests>]
let tests =
    testList
        "reviewed native transport boundaries"
        [
            testCase
                "an erasure preview publishes its failure frame on stdout in JSON and its text on stderr"
                (fun () ->
                    for format in [ "json"; "text" ] do
                        use handler =
                            new CliTransportFixture.Handler(fun _ ->
                                Task.FromResult(
                                    CliTransportFixture.response
                                        503
                                        """{"hostFailure":{"code":"RUNTIME_STOPPING","phase":"NOT_STARTED"}}"""B
                                ))

                        use client = new HttpClient(handler)
                        use output = new MemoryStream()
                        use errors = new MemoryStream()
                        let clock = Clock()

                        use processor =
                            RemoteFrameProcessor.ForAuthenticatedTest(
                                {
                                    Input = Stream.Null
                                    Output = output
                                    Errors = errors
                                },
                                {
                                    Configuration = configuration
                                    Client = client
                                    TransferClient = client
                                    IsCurrent = (fun _ -> true)
                                    Discard = (fun _ -> Task.FromResult())
                                    Clock = clock
                                    Approve = None
                                    JournalDirectory = (fun () -> failtest "No journal allocation")
                                },
                                token clock
                            )

                        let io =
                            {
                                Output = output
                                Errors = errors
                                ReadConfirmation = None
                                Review =
                                    {
                                        IsInteractive = false
                                        ReadLine = (fun () -> None)
                                        Write = (fun _ -> failtest "A preview asks for no consent")
                                    }
                            }

                        let exit =
                            VerbRunner.run
                                io
                                processor
                                [
                                    "case"
                                    "erase"
                                    "--case-id"
                                    "10000000-0000-4000-8000-000000000001"
                                    "--preview"
                                    "--format"
                                    format
                                ]
                                CancellationToken.None
                            |> sync

                        Expect.notEqual exit 0 $"{format}: the failure keeps its exit code"

                        if format = "json" then
                            let bytes = output.ToArray()
                            Expect.equal (Array.last bytes) 10uy "The machine result ends with LF"

                            Expect.equal
                                (bytes |> Array.filter ((=) 10uy) |> Array.length)
                                1
                                "Exactly one newline-framed result on stdout"

                            Frames.decode bytes |> required |> ignore
                            Expect.equal (errors.ToArray()) [||] "No frame on stderr"
                        else
                            Expect.equal (output.ToArray()) [||] "Text failures leave stdout empty"
                            Expect.isNonEmpty (errors.ToArray()) "Text failures use stderr")
            testCase
                "JSON ID confirmation preserves correlation and dispatches only a preview"
                (fun () ->
                    for answer in [ Some "wrong"; None ] do
                        let calls = ResizeArray<string>()

                        use handler =
                            new CliTransportFixture.Handler(fun request ->
                                task {
                                    let path = (request.RequestUri |> nonNull).AbsolutePath
                                    calls.Add path

                                    match path with
                                    | "/api/context" ->
                                        return
                                            reply (contextReply Representation.Data installation)
                                    | "/api/operation.preview" ->
                                        let! body =
                                            (request.Content |> nonNull).ReadAsStringAsync()

                                        let input = previewInput body

                                        let value =
                                            RepresentationReply.Data
                                                {
                                                    PreviewReply.OperationId = input.OperationId
                                                    Outcome =
                                                        Outcome.Succeeded(
                                                            Previewed.Reviewed(previewCore input)
                                                        )
                                                }

                                        return
                                            reply (Codec.encode Api.operationPreview.Output value)
                                    | _ ->
                                        return failtest "Declined consent cannot dispatch a write"
                                })

                        use client = new HttpClient(handler)
                        use output = new MemoryStream()
                        use errors = new MemoryStream()
                        let clock = Clock()

                        use processor =
                            RemoteFrameProcessor.ForAuthenticatedTest(
                                {
                                    Input = Stream.Null
                                    Output = output
                                    Errors = errors
                                },
                                {
                                    Configuration = configuration
                                    Client = client
                                    TransferClient = client
                                    IsCurrent = (fun _ -> true)
                                    Discard = (fun _ -> Task.FromResult())
                                    Clock = clock
                                    Approve = None
                                    JournalDirectory = (fun () -> failtest "No journal allocation")
                                },
                                token clock
                            )

                        let operation = OperationIds.fresh ()

                        let io =
                            {
                                Output = output
                                Errors = errors
                                ReadConfirmation = None
                                Review =
                                    {
                                        IsInteractive = true
                                        ReadLine = (fun () -> answer)
                                        Write =
                                            (fun _ ->
                                                failtest
                                                    "Machine confirmation cannot use the human sink")
                                    }
                            }

                        let exit =
                            VerbRunner.run
                                io
                                processor
                                [
                                    "case"
                                    "erase"
                                    "--case-id"
                                    "10000000-0000-4000-8000-000000000001"
                                    "--expected-revision"
                                    "1"
                                    "--erasure-review-token"
                                    "1"
                                    "--operation-id"
                                    operation.ToString("D")
                                    "--format"
                                    "json"
                                ]
                                CancellationToken.None
                            |> sync

                        Expect.equal exit 130 "A declined terminal confirmation is cancellation"

                        Expect.sequenceEqual
                            calls
                            [ "/api/context"; "/api/operation.preview" ]
                            "Only scope acquisition and preview run"

                        let bytes = output.ToArray()

                        Expect.equal
                            (bytes |> Array.filter ((=) 10uy) |> Array.length)
                            1
                            "Exactly one newline-framed result"

                        Expect.equal (Array.last bytes) 10uy "The machine result ends with LF"
                        let frame = Frames.decode bytes |> required

                        Expect.equal
                            frame.Endpoint
                            (Some Api.operationExecute.Id)
                            "The frame identifies the intended action"

                        Expect.equal
                            frame.OperationId
                            (Some operation)
                            "The frame retains the previewed operation"

                        Expect.equal frame.Delivery DeliveryState.NotSent "The action was not sent"

                        match frame.Result with
                        | FrameResult.PreparationFailure {
                                                             Step = PreparationStep.Confirmation
                                                             Cause = PreparationCause.LocalFailure CliFailure.Cancelled
                                                         } -> ()
                        | _ -> failtest "Expected a confirmation preparation result"

                        let guidance = Encoding.UTF8.GetString(errors.ToArray())
                        Expect.stringContains guidance "to confirm" "The prompt uses stderr"

                        Expect.stringContains
                            guidance
                            "Not recorded."
                            "Cancellation guidance uses stderr")
            testCase
                "invalid grant scopes stop ordinary, preview, dry-run and interactive dispatch"
                (fun () ->
                    let id = "10000000-0000-4000-8000-000000000002"
                    let reference = "CC-55KW-SSJ4-8HMS-G1BH-73"

                    for verb in [ "grant"; "revoke" ] do
                        for flags in
                            [
                                []
                                [ "--case-id"; id; "--case-reference"; reference ]
                                [ "--installation"; "--case-id"; id ]
                            ] do
                            for interactive, mode in
                                [
                                    false, [ "--format"; "text" ]
                                    false, [ "--format"; "json" ]
                                    false, [ "--preview"; "--format"; "text" ]
                                    false, [ "--preview"; "--format"; "json" ]
                                    false, [ "--dry-run"; "--format"; "text" ]
                                    false, [ "--dry-run"; "--format"; "json" ]
                                    true, [ "--format"; "text" ]
                                ] do
                                use output = new MemoryStream()
                                use errors = new MemoryStream()
                                let writes = ResizeArray<byte array>()

                                let invoke _ _ =
                                    failtest "Invalid local scope reached the transport"

                                let processor =
                                    RemoteFrameProcessor.ForTest(
                                        Stream.Null,
                                        output,
                                        errors,
                                        invoke,
                                        fun _ -> Task.FromResult()
                                    )

                                let io =
                                    {
                                        Output = output
                                        Errors = errors
                                        ReadConfirmation = None
                                        Review =
                                            {
                                                IsInteractive = interactive
                                                ReadLine =
                                                    (fun () -> failtest "Invalid scope prompted")
                                                Write = writes.Add
                                            }
                                    }

                                let revision =
                                    if interactive then [] else [ "--expected-revision"; "1" ]

                                let argv =
                                    [ "people"; verb; id; "--role"; "case-reader" ]
                                    @ revision
                                    @ flags
                                    @ mode

                                let code =
                                    VerbRunner.run io processor argv CancellationToken.None |> sync

                                let text =
                                    Encoding.UTF8.GetString(output.ToArray())
                                    + Encoding.UTF8.GetString(errors.ToArray())
                                    + (writes
                                       |> Seq.map Encoding.UTF8.GetString
                                       |> String.concat "")

                                Expect.equal
                                    code
                                    2
                                    "Invalid scope remains actionable input refusal"

                                if List.contains "json" mode then
                                    use document = System.Text.Json.JsonDocument.Parse text

                                    Expect.equal
                                        (document.RootElement.GetProperty("delivery").GetString())
                                        "NOT_SENT"
                                        "Machine framing proves no dispatch"
                                else
                                    let label =
                                        if flags.IsEmpty then "Grant scope" else "Case reference"

                                    Expect.stringContains
                                        text
                                        label
                                        "Human framing names the invalid selection")
            testCase
                "machine attachment preflight rejection and fault emit one not-sent execution frame"
                (fun () ->
                    for preview, outcome, exit in
                        [
                            Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable),
                            "CORE_REFUSAL",
                            2
                            Outcome.Failed CoreFault.StoreUnavailable, "CORE_FAULT", 3
                        ] do
                        use output = new MemoryStream()
                        use errors = new MemoryStream()
                        let calls = ResizeArray<string>()

                        let invoke frame dispatched _ =
                            calls.Add((Frames.endpoint frame).Token)
                            dispatched ()

                            let reply =
                                RepresentationReply.Data
                                    {
                                        PreviewReply.OperationId =
                                            Frames.operationId frame |> Option.get
                                        Outcome = preview
                                    }

                            CliReply.result frame (Api.operationPreview.Output.Write reply)
                            |> required
                            |> Task.FromResult

                        use processor =
                            RemoteFrameProcessor.ForTest(
                                Stream.Null,
                                output,
                                errors,
                                invoke,
                                fun _ -> Task.FromResult()
                            )

                        let io =
                            {
                                Output = output
                                Errors = errors
                                ReadConfirmation = None
                                Review =
                                    {
                                        IsInteractive = false
                                        ReadLine = (fun () -> None)
                                        Write = ignore
                                    }
                            }

                        let code =
                            VerbRunner.run
                                io
                                processor
                                [
                                    "attachment"
                                    "withdraw"
                                    "CC-55KW-SSJ4-8HMS-G1BH-73"
                                    "018f785e-1b45-7cc4-b9c9-cebf5f897689"
                                    "--confirm"
                                    "yes"
                                    "--format"
                                    "json"
                                ]
                                CancellationToken.None
                            |> sync

                        Expect.equal code exit "The terminal outcome determines the command exit"

                        Expect.sequenceEqual
                            calls
                            [ "operation.preview" ]
                            "Execution is never dispatched"

                        let bytes = output.ToArray()
                        let frame = Frames.decode bytes |> required

                        Expect.equal
                            frame.Endpoint
                            (Some Api.operationExecute.Id)
                            "Execution-shaped reply"

                        Expect.equal
                            frame.Delivery
                            DeliveryState.NotSent
                            "Preflight did not send execution"

                        use document = System.Text.Json.JsonDocument.Parse(ReadOnlyMemory bytes)

                        let preparation =
                            document.RootElement
                                .GetProperty("result")
                                .GetProperty("preparationFailure")

                        Expect.equal
                            (preparation.GetProperty("step").GetString())
                            "ATTACHMENT_PREVIEW"
                            "Step retains its own contract"

                        Expect.equal
                            (preparation.GetProperty("cause").GetProperty("kind").GetString())
                            outcome
                            "Core cause stays distinct")

            testCase "a credential retired during preparation refuses without dispatch" (fun () ->
                for frame in
                    [
                        Frames.create Api.operationGet { OperationId = OperationIds.fresh () }
                        |> required
                        CliTransportFixture.peopleFrame ()
                    ] do
                    let clock = Clock()
                    let mutable calls = 0

                    use handler =
                        new CliTransportFixture.Handler(fun request ->
                            calls <- calls + 1

                            Expect.equal
                                (request.RequestUri |> nonNull |> _.AbsolutePath)
                                "/api/context"
                                "Preparation alone reaches the service"

                            Task.FromResult(
                                reply (
                                    Codec.encode
                                        Api.context.Output
                                        (RepresentationReply.Data(
                                            Outcome.Succeeded
                                                {
                                                    Requester = RequesterState.SignInRequired
                                                    TerminationScope = None
                                                    SignInRetryAt = None
                                                }
                                        ))
                                )
                            ))

                    use client = new HttpClient(handler)
                    use output = new MemoryStream()
                    use errors = new MemoryStream()

                    use processor =
                        RemoteFrameProcessor.ForAuthenticatedTest(
                            {
                                Input = Stream.Null
                                Output = output
                                Errors = errors
                            },
                            {
                                Configuration = configuration
                                Client = client
                                TransferClient = client
                                IsCurrent = (fun _ -> true)
                                Discard = (fun _ -> Task.FromResult())
                                Clock = clock
                                Approve = None
                                JournalDirectory = (fun () -> failtest "No journal allocation")
                            },
                            token clock
                        )

                    let response = processor.Exchange(frame, CancellationToken.None) |> sync
                    let decoded = Frames.decode response.Bytes |> required

                    Expect.equal
                        decoded.Delivery
                        DeliveryState.NotSent
                        "No protected call was dispatched"

                    Expect.equal response.ExitCode 2 "The command is refused, not unconfirmed"

                    match decoded.Result with
                    | FrameResult.PreparationFailure {
                                                         Step = PreparationStep.Context
                                                         Cause = PreparationCause.Requester RequesterKind.SignInRequired
                                                     } ->
                        Expect.isTrue
                            (RemoteServiceCall.signInRequired response)
                            "The observed requester state drives renewal"
                    | _ -> failtest "Preparation requires fresh authentication"

                    Expect.equal
                        calls
                        1
                        "A failed freshness check never dispatches the original request")

            testCase
                "operational commands send once through the actual processor without ledger recovery"
                (fun () ->
                    for failDelivery in [ false; true ] do
                        let clock = Clock()
                        let mutable calls = 0
                        let mutable journals = 0

                        use handler =
                            new CliTransportFixture.Handler(fun request ->
                                calls <- calls + 1

                                Expect.equal
                                    (request.RequestUri
                                     |> Option.ofObj
                                     |> Option.get
                                     |> _.AbsolutePath)
                                    "/api/people.requests.dismiss"
                                    "Correct bound endpoint"

                                if failDelivery then
                                    Task.FromException<HttpResponseMessage>(
                                        HttpRequestException "Synthetic acknowledgement loss"
                                    )
                                else
                                    Task.FromResult(
                                        reply (
                                            Codec.encode
                                                Api.peopleRequestsDismiss.Output
                                                (RepresentationReply.Data(Outcome.Succeeded()))
                                        )
                                    ))

                        use client = new HttpClient(handler)
                        use output = new MemoryStream()
                        use errors = new MemoryStream()

                        let access =
                            {
                                Configuration = configuration
                                Client = client
                                TransferClient = client
                                IsCurrent = (fun _ -> true)
                                Discard = (fun _ -> Task.FromResult())
                                Clock = clock
                                Approve = None
                                JournalDirectory =
                                    fun () ->
                                        journals <- journals + 1
                                        Error CliFailure.RecoveryUnavailable
                            }

                        use processor =
                            RemoteFrameProcessor.ForAuthenticatedTest(
                                {
                                    Input = Stream.Null
                                    Output = output
                                    Errors = errors
                                },
                                access,
                                token clock
                            )

                        let frame =
                            Frames.create
                                Api.peopleRequestsDismiss
                                {
                                    PrincipalInput.Kind = PrincipalKind.Human
                                    Issuer = "https://issuer.example/"
                                    Subject = "synthetic-person"
                                }
                            |> required

                        let response = processor.Exchange(frame, CancellationToken.None) |> sync
                        processor.Deliver(false, (fun reply -> reply.Bytes), response)
                        Expect.equal calls 1 "No retry or context/journal detour"
                        Expect.equal journals 0 "Ephemeral command never opens ledger recovery"

                        Expect.equal
                            response.ExitCode
                            (if failDelivery then 4 else 0)
                            "Uncertain operational delivery stays uncertain"

                        Expect.equal response.Frame.OperationId None "No invented ledger identity"

                        Expect.isFalse
                            ((Encoding.UTF8.GetString(errors.ToArray())).Contains "operation.get")
                            "No ledger lookup/retry guidance")
            testCase
                "rate limiting a caller-supplied resend preserves its earlier recovery record"
                (fun () ->
                    let clock = Clock()
                    let directory = Directory.CreateTempSubdirectory("claimgrind-limited-resend-")

                    try
                        let mutable executions = 0

                        use handler =
                            new CliTransportFixture.Handler(fun request ->
                                task {
                                    match (nonNull request.RequestUri).AbsolutePath with
                                    | "/api/context" ->
                                        return
                                            reply (
                                                contextReply (representation request) installation
                                            )
                                    | "/api/operation.execute" ->
                                        executions <- executions + 1

                                        if executions = 4 then
                                            let! body =
                                                (nonNull request.Content).ReadAsStringAsync()

                                            return
                                                CliReplies.writeData
                                                    Api.operationExecute
                                                    {
                                                        ExecuteReply.OperationId = operation body
                                                        Outcome = ExecuteResult.ReceiptUnavailable
                                                    }
                                                |> WireWriter.bytes
                                                |> reply
                                        elif executions = 1 then
                                            return
                                                raise (
                                                    HttpRequestException("Synthetic lost reply")
                                                )
                                        else
                                            let limited =
                                                CliTransportFixture.response
                                                    429
                                                    (HostFailureCodecs.encode
                                                        HostFailureReason.RateLimited)

                                            limited.Headers.RetryAfter <-
                                                System.Net.Http.Headers.RetryConditionHeaderValue
                                                    TimeSpan.Zero

                                            return limited
                                    | path -> return failtestf "Unexpected path %s" path
                                })

                        use client = new HttpClient(handler)
                        use output = new MemoryStream()
                        use errors = new MemoryStream()

                        let access =
                            {
                                Configuration = configuration
                                Client = client
                                TransferClient = client
                                IsCurrent = (fun _ -> true)
                                Discard = (fun _ -> Task.FromResult())
                                Clock = clock
                                Approve = None
                                JournalDirectory = fun () -> Ok directory.FullName
                            }

                        use processor =
                            RemoteFrameProcessor.ForAuthenticatedTest(
                                {
                                    Input = Stream.Null
                                    Output = output
                                    Errors = errors
                                },
                                access,
                                token clock
                            )

                        let frame = CliTransportFixture.peopleFrame ()
                        let dispatched = processor.Exchange(frame, CancellationToken.None) |> sync
                        let first = Directory.GetFiles directory.FullName |> Seq.exactlyOne
                        let bytes = File.ReadAllBytes first
                        Expect.equal dispatched.ExitCode 4 "The first attempt was unconfirmed"
                        let limited = processor.Exchange(frame, CancellationToken.None) |> sync
                        Expect.equal limited.ExitCode 3 "The second attempt was rate limited"

                        Expect.equal
                            executions
                            3
                            "Two rate-limited dispatches followed the first attempt"

                        Expect.equal
                            (File.ReadAllBytes first)
                            bytes
                            "Both rate limits leave the prior evidence intact"

                        let withheld = processor.Exchange(frame, CancellationToken.None) |> sync
                        Expect.equal withheld.ExitCode 3 "The receipt could not be released"

                        Expect.isTrue
                            (File.Exists first)
                            "Recovery survives until delivery is published"

                        processor.Deliver(false, (fun reply -> reply.Bytes), withheld)
                        Expect.isFalse (File.Exists first) "Recording settles the existing attempt"
                        Expect.equal errors.Length 0L "No retry frame follows a withheld receipt"
                    finally
                        directory.Delete true)
            testCase
                "a long actual interactive review preserves preview identity and bytes"
                (fun () ->
                    let clock = Clock()

                    let directory =
                        Directory.CreateTempSubdirectory("claimgrind-reviewed-transport-")

                    try
                        let bodies = ResizeArray<string * string>()

                        use handler =
                            new CliTransportFixture.Handler(fun request ->
                                task {
                                    let path =
                                        (request.RequestUri |> Option.ofObj |> Option.get)
                                            .AbsolutePath

                                    match path with
                                    | "/api/context" ->
                                        return
                                            reply (
                                                contextReply (representation request) installation
                                            )
                                    | "/api/operation.preview" ->
                                        Expect.equal
                                            (request.Headers.GetValues("ClaimGrind-Installation")
                                             |> Seq.exactlyOne)
                                            (installation.ToString("D"))
                                            "Preview carries its observed installation"

                                        let! body =
                                            (request.Content
                                             |> Option.ofObj
                                             |> Option.defaultWith (fun () ->
                                                 failtest "Expected request body"))
                                                .ReadAsStringAsync()

                                        bodies.Add(path, body)
                                        return reply (previewReply (previewInput body))
                                    | "/api/operation.execute" ->
                                        let! body =
                                            (request.Content
                                             |> Option.ofObj
                                             |> Option.defaultWith (fun () ->
                                                 failtest "Expected request body"))
                                                .ReadAsStringAsync()

                                        bodies.Add(path, body)
                                        return reply (acceptedReply (operation body))
                                    | _ -> return failtestf "Unexpected path %s" path
                                })

                        use client = new HttpClient(handler)
                        use output = new MemoryStream()
                        use errors = new MemoryStream()

                        let access =
                            {
                                Configuration = configuration
                                Client = client
                                TransferClient = client
                                IsCurrent = (fun _ -> true)
                                Discard = (fun _ -> Task.FromResult())
                                Clock = clock
                                Approve = None
                                JournalDirectory = fun () -> Ok directory.FullName
                            }

                        use processor =
                            RemoteFrameProcessor.ForAuthenticatedTest(
                                {
                                    Input = Stream.Null
                                    Output = output
                                    Errors = errors
                                },
                                access,
                                token clock
                            )

                        let console =
                            {
                                IsInteractive = true
                                ReadLine =
                                    (fun () ->
                                        clock.Advance(TimeSpan.FromMinutes 10.)
                                        Some "yes")
                                Write = ignore
                            }

                        let args =
                            [
                                "case"
                                "open"
                                "--incident-date"
                                "2026-01-01"
                                "--received-date"
                                "2026-01-02"
                                "--incident-country"
                                "LV"
                                "--policy-number"
                                "Synthetic claimant"
                                "--insurer-claim-reference"
                                "Synthetic insurer"
                                "--claimed-amount"
                                "10"
                                "--claimed-currency"
                                "EUR"
                            ]

                        let draft =
                            InteractiveReview.prepare console args |> required |> Option.get

                        let transport =
                            {
                                Exchange =
                                    (fun frame cancelled -> processor.Exchange(frame, cancelled))
                                Deliver =
                                    fun _ response ->
                                        processor.Deliver(
                                            false,
                                            (fun value -> value.Bytes),
                                            response
                                        )
                            }

                        let allocated = Guid.CreateVersion7(clock.GetUtcNow())
                        let mutable allocations = 0

                        let code =
                            InteractiveReview.run
                                (fun () ->
                                    allocations <- allocations + 1
                                    allocated)
                                console
                                transport
                                draft
                                CancellationToken.None
                            |> sync

                        Expect.equal code 0 "Accepted after deliberate long review"
                        Expect.equal allocations 1 "Only initial preparation allocates"

                        Expect.equal
                            (bodies |> Seq.map fst |> Seq.toList)
                            [ "/api/operation.preview"; "/api/operation.execute" ]
                            "One review and one execution"

                        Expect.equal
                            (snd bodies[0])
                            (snd bodies[1])
                            "Identical exact prepared request"

                        Expect.equal
                            (operation (snd bodies[1]))
                            allocated
                            "Previewed identity is not replaced after nine minutes"

                        Expect.isEmpty
                            (Directory.GetFiles directory.FullName)
                            "Confirmed acceptance cleans its one journal record"

                        let input =
                            Grammar.prepare
                                (fun () -> allocated.ToString("D"))
                                [
                                    "case"
                                    "close"
                                    "--outcome"
                                    "other"
                                    "CC-55KW-SSJ4-8HMS-G1BH-73"
                                    "--expected-revision"
                                    "1"
                                    "--operation-id"
                                    allocated.ToString("D")
                                ]
                            |> required
                            |> _.Invocation

                        let mutable replacements = 0

                        let allocate () =
                            replacements <- replacements + 1
                            Guid.CreateVersion7(clock.GetUtcNow())

                        Frames.refreshProvisional clock allocate (Frames.freeze input) |> ignore
                        Expect.equal replacements 0 "Frozen identity ignores age"

                        Frames.refreshProvisional clock allocate (Frames.provisional input)
                        |> ignore

                        Expect.equal
                            replacements
                            1
                            "Negative control detects genuinely provisional aged identity"
                    finally
                        directory.Delete(true))
            testCase
                "ID erasure confirms a reference from one installation and refuses a changed installation before execute"
                (fun () ->
                    let clock = Clock()
                    let mutable contexts = 0
                    let mutable previews = 0
                    let mutable executions = 0

                    use handler =
                        new CliTransportFixture.Handler(fun request ->
                            task {
                                let path =
                                    (request.RequestUri |> Option.ofObj |> Option.get)
                                        .AbsolutePath

                                match path with
                                | "/api/context" ->
                                    contexts <- contexts + 1

                                    return
                                        reply (
                                            contextReply
                                                (representation request)
                                                (if contexts = 1 then
                                                     installation
                                                 else
                                                     otherInstallation)
                                        )
                                | "/api/operation.preview" ->
                                    previews <- previews + 1

                                    let! body =
                                        (request.Content
                                         |> Option.ofObj
                                         |> Option.defaultWith (fun () ->
                                             failtest "Expected request body"))
                                            .ReadAsStringAsync()

                                    Expect.equal
                                        (request.Headers.GetValues("ClaimGrind-Installation")
                                         |> Seq.exactlyOne)
                                        (installation.ToString("D"))
                                        "Review is installation-bound"

                                    return reply (previewReply (previewInput body))
                                | "/api/operation.execute" ->
                                    executions <- executions + 1
                                    return failtest "Changed installation must not execute"
                                | _ -> return failtestf "Unexpected path %s" path
                            })

                    use client = new HttpClient(handler)
                    use output = new MemoryStream()
                    use errors = new MemoryStream()

                    let access =
                        {
                            Configuration = configuration
                            Client = client
                            TransferClient = client
                            IsCurrent = (fun _ -> true)
                            Discard = (fun _ -> Task.FromResult())
                            Clock = clock
                            Approve = None
                            JournalDirectory =
                                fun () -> failtest "Mismatched installation must not journal"
                        }

                    use processor =
                        RemoteFrameProcessor.ForAuthenticatedTest(
                            {
                                Input = Stream.Null
                                Output = output
                                Errors = errors
                            },
                            access,
                            token clock
                        )

                    let console =
                        {
                            IsInteractive = false
                            ReadLine = (fun () -> None)
                            Write = ignore
                        }

                    let io =
                        {
                            Output = output
                            Errors = errors
                            ReadConfirmation = None
                            Review = console
                        }

                    let code =
                        VerbRunner.run
                            io
                            processor
                            [
                                "case"
                                "erase"
                                "--case-id"
                                "10000000-0000-4000-8000-000000000001"
                                "--expected-revision"
                                "1"
                                "--erasure-review-token"
                                "1"
                                "--confirm"
                                "CC-55KW-SSJ4-8HMS-G1BH-73"
                            ]
                            CancellationToken.None
                        |> sync

                    Expect.equal contexts 2 "Fresh execution context is checked"
                    Expect.equal previews 1 "Reference comes from exactly one preview"
                    Expect.equal executions 0 "No retargeted execute HTTP"
                    Expect.equal code 3 "An installation mismatch is a definite failure")
            testCase
                "ID erasure preserves the previewed selector and bytes through confirmation and final outcomes"
                (fun () ->
                    for scenario in
                        [
                            "wrong confirmation"
                            "accepted"
                            "already accepted"
                            "preview refused"
                            "conflict"
                        ] do
                        let clock = Clock()
                        let directory = Directory.CreateTempSubdirectory("claimgrind-id-erasure-")

                        try
                            let bodies = ResizeArray<string * string>()
                            let mutable contexts = 0
                            let mutable executions = 0

                            use handler =
                                new CliTransportFixture.Handler(fun request ->
                                    task {
                                        let path =
                                            (request.RequestUri |> Option.ofObj |> Option.get)
                                                .AbsolutePath

                                        if path = "/api/context" then
                                            contexts <- contexts + 1

                                            return
                                                reply (
                                                    contextReply
                                                        (representation request)
                                                        installation
                                                )
                                        else
                                            let! body =
                                                (request.Content |> Option.ofObj |> Option.get)
                                                    .ReadAsStringAsync()

                                            bodies.Add(path, body)

                                            let input =
                                                Codec.decode
                                                    Limits.MaximumRequestBytes
                                                    Api.operationPreview.Input
                                                    (Encoding.UTF8.GetBytes body)
                                                |> required

                                            Expect.equal
                                                input.Envelope.Binding
                                                (OperationBinding.Case(
                                                    CaseSelector.Id(
                                                        CaseId.create (
                                                            Guid.Parse
                                                                "10000000-0000-4000-8000-000000000001"
                                                        )
                                                        |> Option.get
                                                    ),
                                                    7L,
                                                    Some "11"
                                                ))
                                                "The supplied ID and reviewed versions survive; no reference rebinding"

                                            Expect.equal
                                                (request.Headers.GetValues(
                                                    "ClaimGrind-Installation"
                                                 )
                                                 |> Seq.exactlyOne)
                                                (installation.ToString("D"))
                                                "Every write phase retains the preview installation"

                                            if path = "/api/operation.preview" then
                                                if scenario = "preview refused" then
                                                    return
                                                        reply (
                                                            HumanReplies.previewSubmission
                                                                input
                                                                {
                                                                    PreviewReply.OperationId =
                                                                        input.OperationId
                                                                    Outcome =
                                                                        Outcome.Rejected(
                                                                            Refusal.Access
                                                                                AccessRefusal
                                                                                    .ResourceUnavailable
                                                                        )
                                                                }
                                                            |> RepresentationReply.Human
                                                            |> Codec.encode
                                                                Api.operationPreview.Output
                                                        )
                                                elif scenario = "already accepted" then
                                                    let accepted =
                                                        acceptedReply input.OperationId
                                                        |> Codec.decode
                                                            Limits.MaximumResponseBytes
                                                            Api.operationExecute.Output
                                                        |> required

                                                    match accepted with
                                                    | RepresentationReply.Human {
                                                                                    Outcome = HumanExecuteResult.Accepted document
                                                                                } ->
                                                        return
                                                            reply (
                                                                RepresentationReply.Human
                                                                    {
                                                                        OperationId =
                                                                            input.OperationId
                                                                        Outcome =
                                                                            HumanPreviewResult
                                                                                .AlreadyAccepted
                                                                                document
                                                                    }
                                                                |> Codec.encode
                                                                    Api.operationPreview.Output
                                                            )
                                                    | _ ->
                                                        return
                                                            failtest
                                                                "Accepted HUMAN fixture required"
                                                else
                                                    return reply (previewReply input)
                                            elif path = "/api/operation.execute" then
                                                executions <- executions + 1

                                                if scenario = "conflict" then
                                                    return
                                                        reply (
                                                            HumanReplies.execute
                                                                {
                                                                    ExecuteReply.OperationId =
                                                                        input.OperationId
                                                                    Outcome =
                                                                        ExecuteResult.Rejected(
                                                                            Refusal
                                                                                .RevisionConflict(
                                                                                    RevisionConflictInfo
                                                                                        .at (
                                                                                            CaseFixtures
                                                                                                .revision
                                                                                                8L
                                                                                        )
                                                                                    |> RevisionConflictInfo
                                                                                        .explain
                                                                                        ConflictChanges
                                                                                            .Withheld
                                                                                )
                                                                        )
                                                                }
                                                            |> RepresentationReply.Human
                                                            |> Codec.encode
                                                                Api.operationExecute.Output
                                                        )
                                                else
                                                    return reply (acceptedReply input.OperationId)
                                            else
                                                return failtestf "Unexpected path %s" path
                                    })

                            use client = new HttpClient(handler)
                            use output = new MemoryStream()
                            use errors = new MemoryStream()

                            let access =
                                {
                                    Configuration = configuration
                                    Client = client
                                    TransferClient = client
                                    IsCurrent = (fun _ -> true)
                                    Discard = (fun _ -> Task.FromResult())
                                    Clock = clock
                                    Approve = None
                                    JournalDirectory = (fun () -> Ok directory.FullName)
                                }

                            use processor =
                                RemoteFrameProcessor.ForAuthenticatedTest(
                                    {
                                        Input = Stream.Null
                                        Output = output
                                        Errors = errors
                                    },
                                    access,
                                    token clock
                                )

                            let io =
                                {
                                    Output = output
                                    Errors = errors
                                    ReadConfirmation = None
                                    Review =
                                        {
                                            IsInteractive = false
                                            ReadLine = (fun () -> None)
                                            Write = ignore
                                        }
                                }

                            let code =
                                VerbRunner.run
                                    io
                                    processor
                                    [
                                        "case"
                                        "erase"
                                        "--case-id"
                                        "10000000-0000-4000-8000-000000000001"
                                        "--expected-revision"
                                        "7"
                                        "--erasure-review-token"
                                        "11"
                                        "--confirm"
                                        (if scenario = "wrong confirmation" then
                                             "OTHER"
                                         else
                                             "CC-55KW-SSJ4-8HMS-G1BH-73")
                                    ]
                                    CancellationToken.None
                                |> sync

                            let executes = scenario = "accepted" || scenario = "conflict"
                            Expect.equal executions (if executes then 1 else 0) scenario

                            let refused = scenario = "conflict" || scenario = "preview refused"

                            Expect.equal
                                contexts
                                ((if executes then 2 else 1) + (if refused then 1 else 0))
                                "One per request, and one after a refusal to check the sign-in"

                            Expect.equal
                                bodies.Count
                                (if executes then 2 else 1)
                                "Exactly one preview and at most one execute"

                            if executes then
                                Expect.equal
                                    (snd bodies[0])
                                    (snd bodies[1])
                                    "Execute is the identical prepared request"

                            Expect.equal
                                code
                                (if refused then 2
                                 elif scenario = "wrong confirmation" then 64
                                 else 0)
                                scenario
                        finally
                            directory.Delete(true))
            testCase
                "copied read hints preserve every repeated view filter in supplied order"
                (fun () ->
                    let filter =
                        CaseListFilter.create
                            [ Lifecycle.Active; Lifecycle.Voided ]
                            [ CaseStatus.Opened; CaseStatus.Closed ]
                            [ CaseProgress.Decided; CaseProgress.PartlyPaid ]
                            None
                            (Some CaseListOrder.Reference)

                    let hint =
                        ControlHints.link (
                            Link.CaseList
                                {
                                    Traversal = None
                                    Page = { AfterCursor = None; Limit = 25 }
                                    Filter = filter
                                }
                        )

                    Expect.stringContains
                        hint
                        "--lifecycle=ACTIVE --lifecycle=VOIDED"
                        "Both lifecycle values"

                    Expect.stringContains
                        hint
                        "--status=OPENED --status=CLOSED"
                        "Both status values"

                    Expect.stringContains
                        hint
                        "--progress=DECIDED --progress=PARTLY_PAID"
                        "Both progress values"

                    let prepared =
                        ShellTokenizer.split hint
                        |> required
                        |> List.tail
                        |> Grammar.prepare (fun () ->
                            failtest "Read hints cannot allocate an operation")
                        |> required

                    let request = Frames.value Api.caseList prepared.Invocation |> Option.get

                    Expect.equal
                        request.Filter.Lifecycles
                        [ Lifecycle.Active; Lifecycle.Voided ]
                        "Read grammar keeps lifecycle selection"

                    Expect.equal
                        request.Filter.Statuses
                        [ CaseStatus.Opened; CaseStatus.Closed ]
                        "Read grammar keeps status selection"

                    Expect.equal
                        request.Filter.Progress
                        [ CaseProgress.Decided; CaseProgress.PartlyPaid ]
                        "Read grammar keeps progress selection")
            testCase
                "assignment preview hints contain deliberate update placeholders and keep unrelated seeds dormant"
                (fun () ->
                    let id =
                        CaseId.create (Guid.Parse "10000000-0000-4000-8000-000000000001")
                        |> Option.get

                    let revision = Revision.create 7L |> Option.get
                    let responsible = TaskAffordances.field BusinessField.ResponsibleActor
                    let summary = TaskAffordances.field BusinessField.HandlingSummary

                    let seeds =
                        Map.ofList
                            [
                                responsible, InputValue.Text "10000000-0000-4000-8000-000000000099"
                                summary, InputValue.Text "Private saved prose"
                            ]

                    let action = TaskAffordances.work id revision seeds [ responsible ]

                    let hint =
                        ControlHints.action (RenderingContext.forLanguage "en") action
                        |> String.concat "\n"

                    Expect.stringContains hint "--preview" "Copied ledger writes always preview"

                    Expect.stringContains
                        hint
                        "--responsible-actor='<responsibleActor>'"
                        "Assignment is deliberately editable"

                    Expect.stringContains
                        hint
                        "--expected-work-revision=7"
                        "Observed work version is exact"

                    Expect.isFalse
                        (hint.Contains "--handling-summary" || hint.Contains "Private saved prose")
                        "Unrelated update display seeds stay dormant"

                    Expect.isFalse
                        (hint.Contains "10000000-0000-4000-8000-000000000099")
                        "Seed is not an authored reassignment"

                    let summaryHint =
                        TaskAffordances.work id revision seeds [ summary ]
                        |> ControlHints.action (RenderingContext.forLanguage "en")
                        |> String.concat "\n"

                    Expect.stringContains
                        summaryHint
                        "--handling-summary='<handlingSummary>'"
                        "Summary update is explicit"

                    Expect.isFalse
                        (summaryHint.Contains "--responsible-actor")
                        "Unavailable assignment is not reasserted")
            testCase
                "read hint quoting preserves apostrophes and never emits raw terminal controls"
                (fun () ->
                    let hint =
                        ControlHints.link (
                            Link.CaseGet
                                {
                                    Target = CaseSelector.Reference "CASE'Q"
                                }
                        )

                    Expect.stringContains hint "'CASE'\\''Q'" "POSIX apostrophe quoting"

                    Expect.equal
                        (ShellTokenizer.split hint |> required |> List.last)
                        "CASE'Q"
                        "Exact reference spelling"

                    let unsafe =
                        ControlHints.link (
                            Link.CaseGet
                                {
                                    Target = CaseSelector.Reference "CASE\n\u001b[31m"
                                }
                        )

                    Expect.isFalse
                        (unsafe.Contains '\n' || unsafe.Contains '\u001b')
                        "Controls cannot become shell or terminal actions")

            testCase
                "preview dispatch freezes identity and its frame schema retains observed installation"
                (fun () ->
                    let clock = Clock()
                    let mutable journals = 0

                    use handler =
                        new CliTransportFixture.Handler(fun request ->
                            task {
                                let path =
                                    (request.RequestUri |> Option.ofObj |> Option.get)
                                        .AbsolutePath

                                if path = "/api/context" then
                                    return
                                        reply (contextReply (representation request) installation)
                                else
                                    Expect.equal
                                        path
                                        "/api/operation.preview"
                                        "Only a preview is dispatched"

                                    let! body =
                                        (request.Content |> Option.ofObj |> Option.get)
                                            .ReadAsStringAsync()

                                    return reply (previewReply (previewInput body))
                            })

                    use client = new HttpClient(handler)
                    use output = new MemoryStream()
                    use errors = new MemoryStream()

                    let access =
                        {
                            Configuration = configuration
                            Client = client
                            TransferClient = client
                            IsCurrent = (fun _ -> true)
                            Discard = (fun _ -> Task.FromResult())
                            Clock = clock
                            Approve = None
                            JournalDirectory =
                                fun () ->
                                    journals <- journals + 1
                                    Error CliFailure.RecoveryUnavailable
                        }

                    use processor =
                        RemoteFrameProcessor.ForAuthenticatedTest(
                            {
                                Input = Stream.Null
                                Output = output
                                Errors = errors
                            },
                            access,
                            token clock
                        )

                    let frame =
                        CliTransportFixture.frame Api.operationPreview.Token
                        |> Frames.withRepresentation Representation.Human
                        |> Frames.provisional

                    let dispatched, response =
                        processor.ExchangePrepared(frame, CancellationToken.None) |> sync

                    Expect.equal response.ExitCode 0 "Review admitted"

                    Expect.isFalse
                        (Frames.isProvisional dispatched)
                        "First preview dispatch freezes identity"

                    Expect.equal journals 0 "Preview never opens mutation recovery"
                    let admitted = Frames.encodeInvocation dispatched |> Frames.admit |> required

                    Expect.equal
                        (Frames.installationId admitted)
                        (Some installation)
                        "Preview envelope preserves scope"

                    Expect.equal
                        (Frames.inputBytes admitted)
                        (Frames.inputBytes frame)
                        "Binding and freezing do not alter reviewed bytes")

            testCase
                "admission preview hints acquire the required grant rows through the existing argv grammar"
                (fun () ->
                    let task = ClientCompositions.admission

                    let seeds =
                        Map.ofList
                            [
                                TaskAffordances.input InputTarget.ProfileDisplayName,
                                InputValue.Text "Private display seed"
                            ]

                    let action =
                        TaskAffordances.offered
                            task
                            (Some(Binding.PeopleNew Revision.zero))
                            seeds
                            (TaskAffordances.authored task)
                            Map.empty

                    let hint =
                        ControlHints.action (RenderingContext.forLanguage "en") action
                        |> List.exactlyOne

                    let words = ShellTokenizer.split hint |> required

                    let rows =
                        words
                        |> List.choose (fun word ->
                            if word.StartsWith("--grant=", StringComparison.Ordinal) then
                                Some(word.Substring(8))
                            else
                                None)

                    Expect.equal
                        rows
                        [ "<JSON>" ]
                        "Atomic admission requires one editable initial grant in the declared JSON row syntax"

                    Expect.equal
                        (words |> List.last)
                        "--preview"
                        "Collection hints cannot become unreviewed writes"

                    Expect.stringContains
                        hint
                        "--grant='<JSON>'"
                        "Row acquisition placeholder is shell-quoted"

                    Expect.isFalse
                        (hint.Contains "Private display seed" || hint.Contains "--operation-id")
                        "Private seeds and allocated identities do not enter rendering")

        ]
