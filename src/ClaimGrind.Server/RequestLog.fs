namespace ClaimGrind.Server

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open Microsoft.Extensions.Logging
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open ClaimGrind.Server.Composition

[<RequireQualifiedAccess>]
type internal DeliveryInterruption =
    | ClientDisconnected
    | HostStopping
    | TransferDeadline
    | WriteFailed

[<NoEquality; NoComparison>]
type internal RequestLogEntry =
    {
        Endpoint: string
        mutable HostReason: HostFailureReason option
        mutable Interruption: DeliveryInterruption option
        mutable MetricResult: RequestMetricResult
        mutable Outcome: string
        mutable Classified: bool
        mutable ActorId: ActorId option
        mutable OperationId: OperationId option
    }

module internal RequestLog =
    let private key = obj ()

    let private paths =
        ApiRouting.routes
        |> List.map (fun (path, _, target) ->
            let endpoint =
                match target with
                | ApiRouting.Export -> ExportTransport.token
                | ApiRouting.Attachment transfer -> AttachmentTransport.token transfer
                | ApiRouting.Endpoint endpoint -> Api.identity endpoint |> EndpointIds.token

            path, endpoint)
        |> Map.ofList

    let private endpoint path =
        match Map.tryFind path paths with
        | Some name -> Some name
        | None ->
            match path with
            | "/health/live" -> Some "health.live"
            | "/health/ready" -> Some "health.ready"
            | "/health/primary" -> Some "health.primary"
            | "/health/recovery" -> Some "health.recovery"
            | "/health/identity" -> Some "health.identity"
            | "/auth/login" -> Some "auth.login"
            | "/signin-oidc" -> Some "auth.callback"
            | "/signout-oidc"
            | "/signout-callback-oidc" -> Some "auth.signout"
            | _ when path = "/api" || path.StartsWith("/api/", StringComparison.Ordinal) ->
                Some "unknown"
            | _ -> None

    let private start name (context: HttpContext) =
        let value =
            {
                Endpoint = name
                HostReason = None
                Interruption = None
                MetricResult = RequestMetricResult.HostFailure
                Outcome = "HOST_FAILURE"
                Classified = false
                ActorId = None
                OperationId = None
            }

        context.Items[key] <- value
        value

    let private entry (context: HttpContext) =
        match context.Items.TryGetValue key with
        | true, (:? RequestLogEntry as value) -> Some value
        | _ -> None

    let hasReply context =
        entry context |> Option.exists _.Classified

    let hostFailure context =
        entry context
        |> Option.iter (fun value ->
            value.Classified <- true
            value.Outcome <- "HOST_FAILURE"
            value.MetricResult <- RequestMetricResult.HostFailure)

    let hostReason reason context =
        if not (hasReply context) then
            hostFailure context

        entry context |> Option.iter (fun value -> value.HostReason <- Some reason)

    let interrupted cause context =
        entry context
        |> Option.iter (fun value ->
            if value.Interruption.IsNone then
                value.Interruption <- Some cause)

    let abandoned context =
        entry context
        |> Option.iter (fun value ->
            value.Outcome <- "ABANDONED"
            value.MetricResult <- RequestMetricResult.Abandoned)

    let reply classification context =
        entry context
        |> Option.iter (fun value ->
            value.Classified <- true
            value.Outcome <- ReplyKind.token classification
            value.MetricResult <- WebMetrics.result classification)

    let operation id context =
        OperationId.create id
        |> Option.iter (fun id ->
            entry context |> Option.iter (fun value -> value.OperationId <- Some id))

    let actor id context =
        ActorId.create id
        |> Option.iter (fun id ->
            entry context |> Option.iter (fun value -> value.ActorId <- Some id))

    let exceptionLine (error: exn) =
        let frames = StackTrace(error, false).GetFrames()

        let stack =
            frames
            |> Array.choose (fun frame ->
                match frame.GetMethod() |> Option.ofObj with
                | None -> None
                | Some method ->
                    let owner =
                        method.DeclaringType
                        |> Option.ofObj
                        |> Option.bind (fun value -> Option.ofObj value.FullName)
                        |> Option.defaultValue ""

                    Some(owner + "." + method.Name))

        JsonSerializer.Serialize
            {|
                kind = "exception"
                exceptionType = error.GetType().FullName
                stack = stack
            |}

    let reportException (sink: TextWriter) error =
        try
            sink.WriteLine(exceptionLine error)
        with _ ->
            ()

    let private correlationHeader = "ClaimGrind-Edge-Request"
    let private credentialHeader = "ClaimGrind-Edge-Token"

    let private isHex length (value: string) =
        value.Length = length
        && (value
            |> Seq.forall (fun ch -> (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))

    let loadEdgeCredential () =
        match
            Environment.GetEnvironmentVariable "CLAIMGRIND_EDGE_CORRELATION_FILE"
            |> Option.ofObj
        with
        | None -> None
        | Some path ->
            match PrivateInputs.text 128 path with
            | Ok secret when isHex 64 (secret.Trim()) -> Some(Convert.FromHexString(secret.Trim()))
            | _ -> invalidOp "The edge correlation credential file is invalid."

    let edgeRequestId (credential: byte array option) (context: HttpContext) =
        let singleton name =
            match context.Request.Headers.TryGetValue name with
            | true, values when values.Count = 1 -> Option.ofObj values[0]
            | _ -> None

        match credential, singleton credentialHeader, singleton correlationHeader with
        | Some expected, Some supplied, Some requestId when isHex 64 supplied && isHex 32 requestId ->
            if
                System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    expected,
                    Convert.FromHexString supplied
                )
            then
                Some requestId
            else
                None
        | _ -> None

    let middlewareWithEdge
        credential
        (sink: TextWriter)
        (context: HttpContext)
        (next: RequestDelegate)
        : Task =
        task {
            let correlation = Guid.NewGuid()
            let edge = edgeRequestId credential context
            use _correlation = ClaimGrind.Application.Runtime.correlate correlation

            match context.Request.Path.Value |> Option.ofObj |> Option.bind endpoint with
            | None -> do! next.Invoke context
            | Some name ->
                let value = start name context
                let started = Stopwatch.GetTimestamp()

                try
                    try
                        do! next.Invoke context

                        if
                            not (
                                value.Interruption.IsSome
                                || context.RequestAborted.IsCancellationRequested
                            )
                        then
                            do! context.Response.CompleteAsync()
                    with error ->
                        interrupted DeliveryInterruption.WriteFailed context
                        return raise error
                finally
                    let elapsed = Stopwatch.GetElapsedTime started
                    let responseStarted = context.Response.HasStarted

                    let delivery =
                        if not responseStarted then
                            "no_response"
                        elif
                            value.Interruption.IsSome
                            || context.RequestAborted.IsCancellationRequested
                        then
                            "interrupted"
                        else
                            "written"

                    if
                        not value.Classified
                        && delivery = "written"
                        && context.Response.StatusCode < 400
                    then
                        value.Outcome <- "SUCCEEDED"
                        value.MetricResult <- RequestMetricResult.Succeeded

                    WebMetrics.request value.Endpoint value.MetricResult elapsed
                    WebMetrics.delivery value.Endpoint delivery
                    value.HostReason |> Option.iter (WebMetrics.refusal value.Endpoint)

                    let line =
                        JsonSerializer.Serialize
                            {|
                                correlation = correlation
                                edgeRequestId = edge |> Option.toObj
                                endpoint = value.Endpoint
                                outcome = value.Outcome
                                hostCode =
                                    value.HostReason
                                    |> Option.map HostFailureReason.code
                                    |> Option.toObj
                                responseStarted = responseStarted
                                status =
                                    if responseStarted then
                                        Nullable(context.Response.StatusCode)
                                    else
                                        Nullable()
                                delivery = delivery
                                interruption =
                                    value.Interruption |> Option.map string |> Option.toObj
                                durationMs = elapsed.TotalMilliseconds
                                actorId =
                                    value.ActorId |> Option.map ActorId.value |> Option.toNullable
                                operationId =
                                    value.OperationId
                                    |> Option.map OperationId.value
                                    |> Option.toNullable
                            |}

                    try
                        sink.WriteLine line
                    with _ ->
                        ()
        }

    let middleware sink context next =
        middlewareWithEdge None sink context next

/// Framework failures can occur before or after the owned request delegate.
/// Retain only the same safe exception representation, never framework state or formatted text.
type internal FrameworkExceptionLog(sink: TextWriter) =
    let enabled level =
        level = LogLevel.Error || level = LogLevel.Critical

    let scope =
        { new IDisposable with
            member _.Dispose() = ()
        }

    let logger =
        { new ILogger with
            member _.BeginScope<'State when 'State: not null>(_: 'State) = scope
            member _.IsEnabled level = enabled level

            member _.Log<'State>(level, _, _: 'State, error, _) =
                if enabled level then
                    error |> Option.ofObj |> Option.iter (RequestLog.reportException sink)
        }

    interface ILoggerProvider with
        member _.CreateLogger _ = logger

    interface IDisposable with
        member _.Dispose() = ()
