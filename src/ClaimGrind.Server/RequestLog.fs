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
    /// The writer stopped sending a reply the front was relaying.
    | WriterInterrupted

/// The request-log `outcome` vocabulary. A classified reply logs its reply kind, except that a
/// failure caused by stored-record integrity is named separately for operators.
[<RequireQualifiedAccess>]
type internal LoggedOutcome =
    | Reply of ReplyKind
    | IntegrityFailed
    | HostFailure
    /// The front relayed the writer's reply; the writer's record classifies it.
    | Relayed
    | Abandoned

module internal LoggedOutcome =
    let ofReply (reply: ClassifiedReply) =
        match reply.Class, reply.Fault with
        | ReplyKind.Failed, Some CoreFault.StoreIntegrityError -> LoggedOutcome.IntegrityFailed
        | kind, _ -> LoggedOutcome.Reply kind

    let token =
        function
        | LoggedOutcome.Reply kind -> ReplyKind.token kind
        | LoggedOutcome.IntegrityFailed -> "INTEGRITY_FAILED"
        | LoggedOutcome.HostFailure -> "HOST_FAILURE"
        | LoggedOutcome.Relayed -> "RELAYED"
        | LoggedOutcome.Abandoned -> "ABANDONED"

/// The installation's keyed principal tag, owned by the runtime that holds the installation key.
[<Sealed>]
type internal PrincipalTagger(tag: ClaimGrind.Domain.PrincipalKey -> string) =
    member _.Tag principal = tag principal

[<NoEquality; NoComparison>]
type internal RequestLogEntry =
    {
        Endpoint: string
        mutable HostReason: HostFailureReason option
        mutable Gate: GateFailure option
        mutable Interruption: DeliveryInterruption option
        mutable MetricResult: RequestMetricResult
        mutable Outcome: LoggedOutcome
        mutable Classified: bool
        mutable ActorId: ActorId option
        mutable PrincipalTag: string option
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
        match Map.tryFind path paths, HostPaths.logName path with
        | Some name, _
        | _, Some name -> Some name
        | _ when path = "/api" || path.StartsWith("/api/", StringComparison.Ordinal) ->
            Some "unknown"
        | _ -> None

    let private start name (context: HttpContext) =
        let value =
            {
                Endpoint = name
                HostReason = None
                Gate = None
                Interruption = None
                MetricResult = RequestMetricResult.HostFailure
                Outcome = LoggedOutcome.HostFailure
                Classified = false
                ActorId = None
                PrincipalTag = None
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
            value.Outcome <- LoggedOutcome.HostFailure
            value.MetricResult <- RequestMetricResult.HostFailure)

    let hostReason reason context =
        if not (hasReply context) then
            hostFailure context

        entry context |> Option.iter (fun value -> value.HostReason <- Some reason)

    let gate failure context =
        entry context |> Option.iter (fun value -> value.Gate <- Some failure)

    let interrupted cause context =
        entry context
        |> Option.iter (fun value ->
            if value.Interruption.IsNone then
                value.Interruption <- Some cause)

    let abandoned context =
        entry context
        |> Option.iter (fun value ->
            value.Outcome <- LoggedOutcome.Abandoned
            value.MetricResult <- RequestMetricResult.Abandoned)

    let private classified outcome classification context =
        entry context
        |> Option.iter (fun value ->
            value.Classified <- true
            value.Outcome <- outcome
            value.MetricResult <- WebMetrics.result classification)

    let reply classification context =
        classified (LoggedOutcome.Reply classification) classification context

    let classifiedReply (value: ClassifiedReply) context =
        classified (LoggedOutcome.ofReply value) value.Class context

    /// The front relays the writer's reply, which the writer's record classifies.
    let relayedReply context =
        entry context
        |> Option.iter (fun value ->
            value.Classified <- true
            value.Outcome <- LoggedOutcome.Relayed
            value.MetricResult <- RequestMetricResult.Relayed)

    let operation id context =
        OperationId.create id
        |> Option.iter (fun id ->
            entry context |> Option.iter (fun value -> value.OperationId <- Some id))

    /// The requester's actor, as the core resolves it inside the request's snapshot.
    let requester context (actor: ActorId) =
        entry context |> Option.iter (fun value -> value.ActorId <- Some actor)

    /// The installation's keyed tag of the authenticated principal.
    let principal tag context =
        entry context |> Option.iter (fun value -> value.PrincipalTag <- Some tag)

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

    /// Reports a failure that requests can repeat. Its kind is the exception's type and the method
    /// that raised it, so only the code decides how many kinds there are.
    let reportRequestException (log: BoundedLog) (error: exn) =
        let exceptionType = error.GetType().FullName

        let method =
            match StackTrace(error, false).GetFrame 0 |> Option.ofObj with
            | None -> ""
            | Some frame ->
                match frame.GetMethod() |> Option.ofObj with
                | None -> ""
                | Some method -> string method.DeclaringType + "." + method.Name

        log.Write(
            LineGroup.Failure,
            struct (exceptionType, method),
            exceptionLine error,
            fun held ->
                JsonSerializer.Serialize
                    {|
                        kind = "repeatedException"
                        count = held.Count
                        exceptionType = exceptionType
                        method = method
                    |}
        )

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

    /// Who stated the upstream request id this process records beside its own correlation.
    [<RequireQualifiedAccess>]
    type Upstream =
        | Edge
        | Front

    let private correlationKey = obj ()

    /// This request's correlation, which the front states to the writer.
    let correlation (context: HttpContext) =
        match context.Items.TryGetValue correlationKey with
        | true, (:? Guid as value) -> Some value
        | _ -> None

    let middlewareWith
        (upstream: Upstream)
        (requestId: HttpContext -> string option)
        (log: BoundedLog)
        (context: HttpContext)
        (next: RequestDelegate)
        : Task =
        task {
            let correlation = Guid.NewGuid()
            context.Items[correlationKey] <- correlation
            let stated = requestId context

            let edge, front =
                match upstream with
                | Upstream.Edge -> stated, None
                | Upstream.Front -> None, stated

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
                        value.Outcome <- LoggedOutcome.Reply ReplyKind.Succeeded
                        value.MetricResult <- RequestMetricResult.Succeeded

                    WebMetrics.request value.Endpoint value.MetricResult elapsed
                    WebMetrics.delivery value.Endpoint delivery
                    value.HostReason |> Option.iter (WebMetrics.refusal value.Endpoint)

                    let line =
                        JsonSerializer.Serialize
                            {|
                                correlation = correlation
                                edgeRequestId = edge |> Option.toObj
                                frontCorrelation = front |> Option.toObj
                                endpoint = value.Endpoint
                                outcome = LoggedOutcome.token value.Outcome
                                hostCode =
                                    value.HostReason
                                    |> Option.map HostFailureReason.code
                                    |> Option.toObj
                                gate = value.Gate |> Option.map GateFailure.token |> Option.toObj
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
                                principalTag = value.PrincipalTag |> Option.toObj
                                operationId =
                                    value.OperationId
                                    |> Option.map OperationId.value
                                    |> Option.toNullable
                            |}

                    let hostCode = value.HostReason |> Option.map HostFailureReason.code
                    let gate = value.Gate |> Option.map GateFailure.token
                    let outcome = LoggedOutcome.token value.Outcome

                    let group =
                        match value.PrincipalTag with
                        | Some tag -> LineGroup.SignedIn tag
                        | None when value.HostReason.IsSome -> LineGroup.Refused
                        | None -> LineGroup.Anonymous

                    log.Write(
                        group,
                        struct (value.Endpoint, outcome, hostCode, gate),
                        line,
                        fun held ->
                            // Without a sign-in there is nobody to name, so the fields are left out.
                            if group.IsSignedIn then
                                JsonSerializer.Serialize
                                    {|
                                        kind = "repeatedRequest"
                                        count = held.Count
                                        endpoint = value.Endpoint
                                        outcome = outcome
                                        hostCode = hostCode |> Option.toObj
                                        gate = gate |> Option.toObj
                                        principals =
                                            held.Principals
                                            |> List.map (fun (tag, count) ->
                                                {| principalTag = tag; count = count |})
                                        otherPrincipals = held.OtherPrincipals
                                        unattributed = held.Unattributed
                                    |}
                            else
                                JsonSerializer.Serialize
                                    {|
                                        kind = "repeatedRequest"
                                        count = held.Count
                                        endpoint = value.Endpoint
                                        outcome = outcome
                                        hostCode = hostCode |> Option.toObj
                                        gate = gate |> Option.toObj
                                    |}
                    )
        }

    /// Writes this request's line whatever came before it: a request has the log to itself.
    let middleware (sink: TextWriter) context next : Task =
        task {
            use log = new BoundedLog(TimeProvider.System, sink)
            do! middlewareWith Upstream.Edge (fun _ -> None) log context next
        }

/// Framework failures can occur before or after the owned request delegate.
/// Retain only the same safe exception representation, never framework state or formatted text.
type internal FrameworkExceptionLog(report: exn -> unit) =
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
                    error |> Option.ofObj |> Option.iter report
        }

    interface ILoggerProvider with
        member _.CreateLogger _ = logger

    interface IDisposable with
        member _.Dispose() = ()
