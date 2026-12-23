module ClaimGrind.Tests.TransportFailureScenarios

open ClaimGrind.CommandLine

open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json


open System
open System.IO
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Cli
open CliTransportFixture


let internal resultExits () =
    let expected =
        Map.ofList
            [
                "ACCEPTED", 0
                "ALREADY_ACCEPTED", 0
                "REJECTED", 2
                "NOT_ACCEPTED", 2
                "FAILED", 3
                "RECEIPT_UNAVAILABLE", 3
                "OUTCOME_UNKNOWN", 4
                "COMMITTED_UNANCHORED", 4
                "PENDING", 4
            ]

    let mutable seen = Set.empty

    for endpoint in Api.all do
        for index, body in samples (Api.id endpoint) |> List.indexed do
            use document = JsonDocument.Parse(ReadOnlyMemory body)

            let tag =
                document.RootElement.GetProperty("outcome").GetProperty("kind").GetString()
                |> Option.ofObj
                |> Option.get

            // This contract is the admitted outcome-to-exit mapping. Raw examples intentionally
            // include structurally valid bodies without a corresponding executable request.
            // Independent HTTP controls test request identity and correlation separately.
            let value =
                StrictJson.read Limits.MaximumResponseBytes body
                |> Result.defaultWith (fun _ -> failtest "Independent response example")

            let typed =
                ServiceReply.read endpoint value
                |> Result.defaultWith (fun _ -> failtest "Independent response codec")

            let admitted =
                {
                    FrameReply.Endpoint = Some endpoint.Id
                    OperationId = None
                    Delivery =
                        if tag = "OUTCOME_UNKNOWN" then
                            DeliveryState.Uncertain
                        else
                            DeliveryState.Delivered
                    Result = FrameResult.Reply typed
                }

            Expect.equal
                (Frames.exitCode admitted)
                (Map.tryFind tag expected |> Option.defaultValue 0)
                ("Outcome selects exit for "
                 + Api.id endpoint
                 + " "
                 + tag
                 + " sample "
                 + string index)

            seen <- Set.add tag seen

    for tag in Map.keys expected do
        Expect.isTrue (Set.contains tag seen) "Each specified outcome exit has a fixture"

let internal requestBytes () =
    for endpoint in Api.all do
        let invocation = frame (Api.id endpoint)

        use handler =
            new Handler(fun request ->
                task {
                    Expect.equal
                        request.Method.Method
                        ((Api.method endpoint).Method)
                        "Exact method"

                    Expect.equal
                        (request.RequestUri |> Option.ofObj |> Option.get |> _.AbsolutePath)
                        (("/api/" + Api.id endpoint))
                        "Exact route"

                    Expect.equal
                        (request.Headers.GetValues("ClaimGrind-Contract") |> Seq.toList)
                        [ ContractIdentity.value ]
                        "Compiled handshake"

                    if ((Api.method endpoint).Method) = "POST" then
                        let content = request.Content |> Option.ofObj |> Option.get
                        let! sent = content.ReadAsByteArrayAsync()

                        Expect.equal
                            sent
                            (Frames.inputBytes invocation)
                            "Original admitted input bytes"
                    else
                        Expect.isNull request.Content "Session GET has no body"

                    return
                        response
                            500
                            (HostFailureCodecs.encode HostFailureReason.BeforeDispatchFailed)
                })

        Expect.equal
            (send handler invocation).ExitCode
            3
            "Admission refusal is definite for this attempt"

let internal failurePhases () =
    for endpoint in Api.all do
        for reason in ClaimGrind.Wire.HostFailureReason.all do
            use handler =
                new Handler(fun _ ->
                    Task.FromResult(
                        response
                            (ClaimGrind.Wire.HostFailureReason.status reason)
                            (HostFailureCodecs.encode reason)
                    ))

            let expected =
                if
                    ((Api.effect endpoint <> EndpointEffect.Read)
                     && ClaimGrind.Wire.HostFailureReason.phase reason
                        <> Some ExecutionPhase.NotStarted)
                then
                    4
                else
                    3

            Expect.equal
                (send handler (frame (Api.id endpoint))).ExitCode
                expected
                "Phase and actual mutation determine uncertainty"

let internal invalidReplies () =
    for endpoint in [ "case.get"; "operation.execute"; "operation.execute" ] do
        for body in
            [
                bytes "{}"
                bytes "{"
                bytes "null"
                HostFailureCodecs.encode HostFailureReason.DispatchUnconfirmed
            ] do
            use handler = new Handler(fun _ -> Task.FromResult(response 200 body))
            let invocation = frame endpoint

            let expected =
                if (frameEndpoint invocation |> Api.executesLedger) then
                    4
                else
                    3

            Expect.equal
                (send handler invocation).ExitCode
                expected
                "Malformed or wrong-family reply cannot settle a mutation"

        use wrongStatus =
            new Handler(fun _ ->
                Task.FromResult(
                    response 403 (HostFailureCodecs.encode HostFailureReason.SessionRejected)
                ))

        Expect.equal
            (send wrongStatus (frame endpoint)).ExitCode
            (if (frame endpoint |> frameEndpoint |> Api.executesLedger) then
                 4
             else
                 3)
            "HTTP status is bound to failure body"

let internal localExits () =
    for failure, expected in
        [
            CliFailure.ConfigurationIssue(CliSetting.ServiceUrl, ConfigurationIssue.Missing), 78
            CliFailure.AuthenticationFailed, 3
            CliFailure.AuthenticationTimeout, 3
            CliFailure.IdentityProviderUnavailable, 3
            CliFailure.InstallationMismatch, 3
            CliFailure.RecoveryUnavailable, 3
            CliFailure.RecoveryRootNotAbsolute RecoveryRootSetting.Home, 78
            CliFailure.ServiceUnavailable, 3
            CliFailure.Cancelled, 130
            CliFailure.Internal, 70
            CliFailure.InvalidFrame InvalidFrameReason.Schema, 64
            CliFailure.InvalidResponse, 3
            CliFailure.ContractMismatch, 3
        ] do
        let code, output, _ =
            call (frameBytes (frame "case.get")) (fun _ _ _ ->
                Task.FromResult(CliReply.local failure))

        Expect.equal code expected "Local failure exit"
        Expect.isOk (Frames.decode output) "One stdout frame"

    let code, output, errors =
        call (frameBytes (frame "case.get")) (fun _ _ _ ->
            raise (InvalidOperationException "synthetic-secret"))

    Expect.equal code 70 "Unexpected failure before dispatch"
    Expect.isOk (Frames.decode output) "Unexpected machine reply uses stdout"

    Expect.isFalse
        ((Encoding.UTF8.GetString errors).Contains "synthetic-secret")
        "Exception message is not delivered"

    let start =
        System.Diagnostics.ProcessStartInfo(
            "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    start.ArgumentList.Add(typeof<RemoteConfiguration>.Assembly.Location)
    start.ArgumentList.Add("unsupported.synthetic")
    use child = System.Diagnostics.Process.Start(start) |> Option.ofObj |> Option.get

    if not (child.WaitForExit(10000)) then
        child.Kill(true)
        failtest "CLI process did not exit."

    Expect.equal child.ExitCode 64 "Unsupported invocation"
    Expect.equal (child.StandardOutput.ReadToEnd()) "" "Unsupported invocation has no result"

let internal dispatchGuards () =
    let forged =
        HostFailureCodecs.encode HostFailureReason.SessionRejected
        |> Encoding.UTF8.GetString
        |> fun text -> text.Replace("NOT_STARTED", "STARTED_UNCONFIRMED") |> bytes

    Expect.isError
        (HostFailureCodecs.decode forged)
        "A phase cannot be detached from its diagnostic"

    use forgedHost = new Handler(fun _ -> Task.FromResult(response 401 forged))

    Expect.equal
        (send forgedHost (frame "operation.execute")).ExitCode
        4
        "A forged pre-dispatch guarantee cannot settle a mutation."


    let code, _, _ =
        call (frameBytes (frame "operation.execute")) (fun _ dispatched _ ->
            dispatched ()
            raise (InvalidOperationException "synthetic-after-dispatch"))

    Expect.equal code 4 "Unexpected failure after dispatch is uncertain"
    use cancelled = new CancellationTokenSource()
    cancelled.Cancel()
    use handler = new Handler(fun _ -> failtest "Cancelled input must not send")
    use client = new HttpClient(handler)
    let mutable dispatched = false

    try
        RemoteServiceCall.send
            client
            {
                InstallationId = Some(System.Guid.Parse "90000000-0000-7000-8000-000000000001")
                Service = (Uri "https://localhost/")
                Authorization =
                    (System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "synthetic-token"))
            }
            (frame "operation.execute")
            (fun () -> dispatched <- true)
            cancelled.Token
        |> _.GetAwaiter().GetResult()
        |> ignore

        failtest "Expected cancellation before dispatch"
    with :? OperationCanceledException ->
        Expect.isFalse dispatched "Cancellation is checked before dispatch knowledge"

let internal retryRateLimit () =
    let bodies = ResizeArray<byte array>()

    use handler =
        new Handler(fun (request: HttpRequestMessage) ->
            task {
                let! bytes = (nonNull request.Content).ReadAsByteArrayAsync()
                bodies.Add bytes

                let reply = response 429 (HostFailureCodecs.encode HostFailureReason.RateLimited)

                reply.Headers.RetryAfter <-
                    System.Net.Http.Headers.RetryConditionHeaderValue TimeSpan.Zero

                return reply
            })

    let reply = send handler (frame "operation.execute")
    Expect.equal reply.ExitCode 3 "The final rate limit keeps the failure exit"
    Expect.hasLength bodies 2 "One retry follows the rate limit before dispatch"
    Expect.sequenceEqual bodies[0] bodies[1] "Both attempts send identical input bytes"

    let lines =
        ReplyText.resultLines (RenderingContext.forLanguage "en") None reply.Frame.Result

    Expect.hasLength
        (lines |> List.filter (fun line -> line.Contains "ClaimGrind is busy"))
        1
        "One busy explanation"

    Expect.contains lines "The request was not sent." "A rate-limited change never started"

/// Sends one execute that is always refused as busy with the given Retry-After header, and returns
/// how many requests were sent.
let private sendsWhenAdvised (retryAfter: string option) =
    let mutable sends = 0

    use handler =
        new Handler(fun (_: HttpRequestMessage) ->
            sends <- sends + 1
            let reply = response 429 (HostFailureCodecs.encode HostFailureReason.RateLimited)

            retryAfter
            |> Option.iter (fun value ->
                Expect.isTrue
                    (reply.Headers.TryAddWithoutValidation("Retry-After", value))
                    "The reply carries the header as sent")

            Task.FromResult reply)

    let reply = send handler (frame "operation.execute")
    Expect.equal reply.ExitCode 3 "The refusal keeps the failure exit"
    sends

let internal standUnreadableRateLimit () =
    for advice in [ "soon"; "-1"; "1.5"; "" ] do
        Expect.equal
            (sendsWhenAdvised (Some advice))
            1
            $"An unreadable Retry-After '{advice}' leaves the refusal standing"

    Expect.equal (sendsWhenAdvised (Some "0")) 2 "A readable delay is followed"
    Expect.equal (sendsWhenAdvised None) 2 "Without a Retry-After the request is sent again"

let internal standLongRateLimit () =
    let bodies = ResizeArray<byte array>()

    use handler =
        new Handler(fun (request: HttpRequestMessage) ->
            task {
                let! bytes = (nonNull request.Content).ReadAsByteArrayAsync()
                bodies.Add bytes

                let reply = response 429 (HostFailureCodecs.encode HostFailureReason.RateLimited)

                reply.Headers.RetryAfter <-
                    System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds 36.)

                return reply
            })

    // The deadline outlasts the five-second cap, so only the advice can prevent a resend.
    use client = new HttpClient(handler)
    client.Timeout <- TimeSpan.FromSeconds 10.

    let reply =
        RemoteServiceCall.send
            client
            {
                InstallationId = Some(Guid.Parse "90000000-0000-7000-8000-000000000001")
                Service = (Uri "https://localhost/")
                Authorization =
                    (System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "synthetic-token"))
            }
            (frame "operation.execute")
            ignore
            CancellationToken.None
        |> _.GetAwaiter().GetResult()

    Expect.equal reply.ExitCode 3 "A standing rate limit keeps the failure exit"
    Expect.hasLength bodies 1 "No resend precedes the host's advised delay"

    let lines =
        ReplyText.resultLines (RenderingContext.forLanguage "en") None reply.Frame.Result

    Expect.contains lines "The request was not sent." "A rate-limited change never started"

/// Sends one execute whose replies follow the given sequence and returns the CLI's reply with the
/// request bodies it sent.
let private executeAnswered (replies: (int * byte array) list) =
    let bodies = ResizeArray<byte array>()
    let invocation = frame "operation.execute"

    use handler =
        new Handler(fun (request: HttpRequestMessage) ->
            task {
                let! bytes = (nonNull request.Content).ReadAsByteArrayAsync()
                bodies.Add bytes
                let status, body = replies[min (bodies.Count - 1) (replies.Length - 1)]
                let reply = response status (echoedBody invocation body)

                if status = ApplicationReplyHttp.unwitnessedStatus then
                    reply.Headers.RetryAfter <-
                        System.Net.Http.Headers.RetryConditionHeaderValue TimeSpan.Zero

                return reply
            })

    send handler invocation, List.ofSeq bodies

let private executeSample kind =
    samples "operation.execute"
    |> List.find (fun body ->
        use document = JsonDocument.Parse(ReadOnlyMemory<byte> body)
        let root = document.RootElement
        let mutable outcome = Unchecked.defaultof<JsonElement>

        root.TryGetProperty("outcome", &outcome)
        && outcome.GetProperty("kind").GetString() = kind)

let private replyKind (reply: CliReply) =
    match reply.Frame.Result with
    | FrameResult.Reply value -> Some(ReplyKind.token value.Class)
    | _ -> None

let internal resendUnwitnessed () =
    let unwitnessed = 202, executeSample "COMMITTED_UNANCHORED"

    let reply, bodies =
        executeAnswered [ unwitnessed; 200, executeSample "ALREADY_ACCEPTED" ]

    Expect.hasLength bodies 2 "An unwitnessed change is sent once more"
    Expect.sequenceEqual bodies[0] bodies[1] "The resend carries the identical request"
    Expect.equal (replyKind reply) (Some "ALREADY_ACCEPTED") "The resend confirms the one change"
    Expect.equal reply.ExitCode 0 "A confirmed change succeeds"

    let stillUnwitnessed, bodies = executeAnswered [ unwitnessed ]
    Expect.hasLength bodies 2 "The CLI resends only once"

    Expect.equal
        (replyKind stillUnwitnessed)
        (Some "COMMITTED_UNANCHORED")
        "A change still unwitnessed stays unconfirmed"

    Expect.equal stillUnwitnessed.ExitCode 4 "An unconfirmed change keeps the uncertain exit"

    let refused, bodies =
        executeAnswered
            [
                unwitnessed
                503, HostFailureCodecs.encode HostFailureReason.WitnessUnavailable
            ]

    Expect.hasLength bodies 2 "The resend was sent"

    Expect.equal
        (replyKind refused)
        (Some "COMMITTED_UNANCHORED")
        "A resend refused before writing does not hide the recorded change"

    Expect.equal refused.ExitCode 4 "The recorded change stays unconfirmed"

let internal malformedBusinessInput () =
    let original = frame "operation.execute"
    let input = Frames.inputBytes original |> Encoding.UTF8.GetString

    let malformed =
        input.Replace("2026-01-01", "not-a-calendar-date").Replace("\"x\"", "\"\\u0078\"")

    let invocation =
        bytes ($"{{\"endpoint\":\"operation.execute\",\"input\":{malformed}}}")
        |> Frames.admit
        |> CaseBuilders.accepted

    let rejected =
        samples "operation.execute"
        |> List.find (fun body ->
            use document = JsonDocument.Parse(ReadOnlyMemory<byte> body)

            document.RootElement.GetProperty("outcome").GetProperty("kind").GetString() =
                "REJECTED")

    use handler =
        new Handler(fun request ->
            task {
                let! sent = (request.Content |> nonNull).ReadAsByteArrayAsync()

                Expect.equal
                    sent
                    (Frames.inputBytes invocation)
                    "Prepared malformed business content is frozen before dispatch."

                return response 200 (echoedBody invocation rejected)
            })

    let reply = send handler invocation
    Expect.equal reply.ExitCode 2 "A typed business rejection exits two after dispatch."

    let frame = Frames.decode reply.Bytes |> CaseBuilders.accepted

    match frame.Result with
    | FrameResult.Reply value ->
        Expect.equal
            (Frames.outcome (ServiceReply.json value))
            (Some "REJECTED")
            "Business refusal is an admitted result."
    | _ -> failtest "Expected a business refusal."

let internal preparationFailures () =
    let check status body =
        let mutable calls = 0

        use handler =
            new Handler(fun request ->
                calls <- calls + 1

                Expect.equal
                    (request.RequestUri |> nonNull).AbsolutePath
                    "/api/context"
                    "Only preparation is sent"

                Task.FromResult(response status body))

        use client = new HttpClient(handler)

        let result =
            RemoteServiceCall.context
                client
                {
                    Service = Uri "https://localhost/"
                    InstallationId = None
                    Authorization =
                        System.Net.Http.Headers.AuthenticationHeaderValue(
                            "Bearer",
                            "synthetic-token"
                        )
                }
                CancellationToken.None
            |> _.GetAwaiter().GetResult()

        Expect.equal calls 1 "One bounded preparation request"
        result

    let positiveBody =
        samples "context"
        |> List.find (fun body ->
            use document = JsonDocument.Parse(ReadOnlyMemory body)

            document.RootElement.GetProperty("outcome").GetProperty("kind").GetString() =
                "SUCCEEDED")

    let positive = check 200 positiveBody
    Expect.isOk positive "Matching context remains admitted"

    let mismatch =
        check 409 (HostFailureCodecs.encode HostFailureReason.ContractMismatch)

    match mismatch with
    | Error reply ->
        match reply.Frame.Result with
        | FrameResult.PreparationFailure {
                                             Cause = PreparationCause.HostFailure failure
                                         } ->
            Expect.equal
                failure.Code
                HostFailureCode.ContractMismatch
                "Keep the actual refusal cause"

            Expect.equal failure.Phase (Some ExecutionPhase.NotStarted) "Keep the host phase"
            Expect.equal reply.ExitCode 3 "A preparation host failure remains a host failure"
        | _ -> failtest "Preparation discarded the structured contract mismatch"
    | Ok _ -> failtest "A mismatched context cannot prepare a mutation"

    match check 409 (bytes "{}") with
    | Error reply ->
        match reply.Frame.Result with
        | FrameResult.PreparationFailure {
                                             Cause = PreparationCause.LocalFailure CliFailure.InvalidResponse
                                         } ->
            Expect.equal reply.ExitCode 3 "Malformed preparation is a definite failure"
        | _ -> failtest "An invalid host body must still refuse at transport admission"
    | Ok _ -> failtest "Malformed context cannot prepare a mutation"

    let coreFault =
        Codec.encode
            Api.context.Output
            (RepresentationReply.Data(Outcome.Failed CoreFault.StoreUnavailable))

    match check 503 coreFault with
    | Error reply ->
        match reply.Frame.Result with
        | FrameResult.PreparationFailure {
                                             Step = PreparationStep.Context
                                             Cause = PreparationCause.CoreFault CoreFault.StoreUnavailable
                                         } ->
            Expect.equal reply.ExitCode 3 "Preserve the definitive Core fault"
        | _ -> failtest "A complete failed context cannot degrade to a malformed reply"
    | Ok _ -> failtest "A Core fault cannot prepare a mutation"

[<Tests>]
let applicationStatusTests =
    testCase "CLI verifies status before admitting a definite operation failure" (fun () ->
        let invocation = frame "operation.execute"

        let outcome =
            samples "operation.execute"
            |> List.find (fun body ->
                use document = JsonDocument.Parse(ReadOnlyMemory<byte> body)
                let value = document.RootElement.GetProperty("outcome")

                value.GetProperty("kind").GetString() = "FAILED"
                && value.GetProperty("fault").GetProperty("code").GetString() =
                    "CORE_STORE_UNAVAILABLE")

        for status in [ 503; 200 ] do
            use handler =
                new Handler(fun _ ->
                    Task.FromResult(response status (echoedBody invocation outcome)))

            let answer = send handler invocation
            let wire = Frames.decode answer.Bytes |> CaseBuilders.accepted

            match status, wire.Result with
            | 503, FrameResult.Reply admitted ->
                Expect.equal
                    (Frames.outcome (ServiceReply.json admitted))
                    (Some "FAILED")
                    "Definite failure stays an application result"

                Expect.equal answer.ExitCode 3 "The application failure keeps its exit"
            | 200, FrameResult.LocalFailure CliFailure.InvalidResponse ->
                Expect.equal
                    wire.Delivery
                    DeliveryState.Uncertain
                    "A mismatched status cannot settle a dispatched operation"
            | _ -> failtest "Unexpected application status classification")
