namespace ClaimGrind.Server

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json


open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.Server.Composition

module internal RouteSupport =
    let private dispatchKey = obj ()

    type private Invocation =
        | Invoked
        | Settled

    let markDispatched (context: HttpContext) = context.Items[dispatchKey] <- Invoked
    let markCompleted (context: HttpContext) = context.Items[dispatchKey] <- Settled

    let private failure (context: HttpContext) reason problem =
        HttpHeaders.noStore context
        HttpBody.closeIfDeclaredOverTransportLimit context

        // The rest of a body that proved too large while it was read is not worth receiving.
        if reason = HostFailureReason.BodyTooLarge then
            HttpBody.closeHttp1 context

        if reason = HostFailureReason.RateLimited then
            context.Response.Headers.RetryAfter <- "1"

        if reason = HostFailureReason.ContractMismatch then
            context.Response.Headers[HostFailureReason.ContractIdentityHeader] <-
                ContractIdentity.value

        RequestLog.hostReason reason context
        WebWire.hostFailure reason problem

    let hostFailure context reason =
        if reason = HostFailureReason.MethodRejected then
            invalidArg (nameof reason) "Method refusals require an Allow header."

        failure context reason None

    /// A rate refusal whose budget holds the request again after the given whole seconds.
    let rateLimitedFor (context: HttpContext) (seconds: int64) =
        let refusal = failure context HostFailureReason.RateLimited None
        context.Response.Headers.RetryAfter <- string (max 1L seconds)
        refusal

    let private inputProblem context details =
        failure context HostFailureReason.InputInvalid (Some details)

    let headerProblem (context: HttpContext) header =
        let reason =
            match context.Request.Headers.TryGetValue(HostInputHeader.name header) with
            | false, _ -> HeaderProblemReason.Missing
            | true, values when values.Count > 1 -> HeaderProblemReason.Duplicate
            | _ -> HeaderProblemReason.Invalid

        inputProblem context (HostInputProblem.Header(header, reason))

    let malformedJson context (failure: JsonReadFailure) =
        let reason =
            match failure.Kind with
            | JsonFailureReason.NotJson -> BodyProblemReason.NotJson
            | JsonFailureReason.Bom -> BodyProblemReason.Bom
            | JsonFailureReason.Encoding -> BodyProblemReason.Encoding
            | JsonFailureReason.DuplicateKey -> BodyProblemReason.Duplicate
            | JsonFailureReason.Depth -> BodyProblemReason.Depth
            | JsonFailureReason.Number -> BodyProblemReason.Number
            | JsonFailureReason.Unicode -> BodyProblemReason.Unicode
            | JsonFailureReason.Schema
            | JsonFailureReason.TooLarge -> BodyProblemReason.Schema

        inputProblem context (HostInputProblem.Body("", reason))

    let private pointerFor path value =
        // Codec paths contain declared names, never a property the codec rejected as unknown.
        let rec follow (remaining: string) value segments =
            if remaining = "" then
                String.concat "" (List.rev segments)
            else
                match value with
                | JsonValue.Object members ->
                    let matching =
                        members
                        |> List.filter (fun (name, _) ->
                            let prefix = "." + name

                            remaining = prefix
                            || remaining.StartsWith(prefix + ".", StringComparison.Ordinal)
                            || remaining.StartsWith(prefix + "[", StringComparison.Ordinal))

                    match matching with
                    | [] -> ""
                    | values ->
                        let name, child = values |> List.maxBy (fun (name, _) -> name.Length)
                        let segment = "/" + name.Replace("~", "~0").Replace("/", "~1")
                        follow (remaining.Substring(name.Length + 1)) child (segment :: segments)
                | JsonValue.Array items when remaining.StartsWith("[", StringComparison.Ordinal) ->
                    let ending = remaining.IndexOf ']'

                    if ending < 2 then
                        ""
                    else
                        let index = remaining.Substring(1, ending - 1)

                        match Int32.TryParse index with
                        | true, at when at >= 0 ->
                            items
                            |> List.tryItem at
                            |> Option.map (fun child ->
                                follow
                                    (remaining.Substring(ending + 1))
                                    child
                                    (("/" + index) :: segments))
                            |> Option.defaultValue ""
                        | _ -> ""
                | _ -> ""

        if String.IsNullOrEmpty path || path[0] <> '$' || path.Length > 256 then
            ""
        else
            follow (path.Substring 1) value []

    let invalidStructure context value (problem: Problem) =
        let reason =
            match problem.Reason with
            | "unexpected object member" -> BodyProblemReason.MemberUnknown
            | reason when reason.StartsWith("missing member ", StringComparison.Ordinal) ->
                BodyProblemReason.MemberMissing
            | "missing or duplicate member" -> BodyProblemReason.MemberMissing
            | _ -> BodyProblemReason.Schema

        inputProblem context (HostInputProblem.Body(pointerFor problem.Path value, reason))

    let actorAdmission context =
        function
        | ActorAdmissionFailure.Stopping -> hostFailure context HostFailureReason.RuntimeStopping
        | ActorAdmissionFailure.WitnessUnavailable ->
            hostFailure context HostFailureReason.WitnessUnavailable
        | ActorAdmissionFailure.WitnessInactive ->
            hostFailure context HostFailureReason.WitnessInactive
        | ActorAdmissionFailure.RegisterUnavailable ->
            hostFailure context HostFailureReason.RegisterUnavailable

    let methodRejected (context: HttpContext) first remaining =
        context.Response.Headers.Allow <- String.concat ", " (first :: remaining)
        failure context HostFailureReason.MethodRejected None

    let bodyFailureReason (context: HttpContext) =
        function
        | BodyProblem.BodyCancelled when (HttpBody.stoppingToken context).IsCancellationRequested ->
            HostFailureReason.RuntimeStopping
        | BodyProblem.BodyCancelled when StorageFailureLog.clientDisconnected () ->
            raise (OperationCanceledException(context.RequestAborted))
        | BodyProblem.BodyTooLarge -> HostFailureReason.BodyTooLarge
        | BodyProblem.BodyCancelled
        | BodyProblem.BodyUnreadable -> HostFailureReason.InputInvalid

    /// The one mapping from refusing checks to wire refusal codes. Several checks deliberately
    /// share a wire code; the request log keeps the check itself in its `gate` field.
    let gateReason =
        function
        | GateFailure.HostMismatch
        | GateFailure.PeerRejected
        | GateFailure.NotHttps -> HostFailureReason.ConnectionRejected
        | GateFailure.TargetRejected -> HostFailureReason.EndpointMissing
        | GateFailure.OriginRejected
        | GateFailure.FetchMetadataRejected
        | GateFailure.BearerOriginPresent -> HostFailureReason.OriginRejected
        | GateFailure.UnsupportedMediaType -> HostFailureReason.MediaTypeRejected
        | GateFailure.BodyTooLarge -> HostFailureReason.BodyTooLarge
        | GateFailure.SignInUnavailable
        | GateFailure.CredentialMissing
        | GateFailure.CredentialsMixed
        | GateFailure.BearerNotAccepted
        | GateFailure.SessionInvalid
        | GateFailure.BearerInvalid -> HostFailureReason.SessionRejected
        | GateFailure.IdentityProviderUnavailable -> HostFailureReason.IdentityProviderUnavailable
        | GateFailure.IdentityProviderUntrusted -> HostFailureReason.IdentityProviderUntrusted
        | GateFailure.AdmissionRejected -> HostFailureReason.RateLimited
        | GateFailure.AntiforgeryRejected -> HostFailureReason.AntiforgeryRejected

    let gateFailure context failure =
        RequestLog.gate failure context
        hostFailure context (gateReason failure)

    let inputFailure context problem =
        hostFailure context (bodyFailureReason context problem)

    let reply (reply: ClassifiedReply) context =
        RequestLog.classifiedReply reply context
        WebWire.reply reply.Wire

    let classifyRouteReply (result: RouteReply) context =
        match result.Response with
        | RouteBody.Json value -> RequestLog.classifiedReply value context
        | RouteBody.Csv _
        | RouteBody.Attachment _ ->
            RequestLog.reply ClaimGrind.Application.Contracts.ReplyKind.Succeeded context

    let renderActorReply (result: RouteReply) =
        match result.Response with
        | RouteBody.Json value -> WebWire.reply value.Wire
        | RouteBody.Csv(body, filename, installation) ->
            WebWire.csv body.Value filename installation
        | RouteBody.Attachment(transfer, content, installation) ->
            WebWire.attachment transfer content.Value installation

    let actorReply (result: RouteReply) context =
        classifyRouteReply result context
        renderActorReply result

    let abort cause (context: HttpContext) =
        RequestLog.interrupted cause context
        context.Abort()

    let handleFailures
        (report: exn -> unit)
        (stopping: CancellationToken)
        (context: HttpContext)
        (next: RequestDelegate)
        : Task =
        task {
            use _request = StorageFailureLog.withinRequest context.RequestAborted stopping

            let abandon () =
                if not (RequestLog.hasReply context) then
                    RequestLog.abandoned context

                abort DeliveryInterruption.ClientDisconnected context

            try
                do! next.Invoke context

                if
                    context.Response.StatusCode = 405
                    && not context.Response.HasStarted
                    && not (RequestLog.hasReply context)
                then
                    match context.Response.Headers.Allow |> Seq.map string |> Seq.toList with
                    | first :: rest when not (String.IsNullOrWhiteSpace first) ->
                        do! (methodRejected context first rest).ExecuteAsync context
                    | _ -> ()
            with
            | :? OperationCanceledException as cancelled when
                StorageFailureLog.clientDisconnected ()
                && cancelled.CancellationToken = context.RequestAborted
                ->
                abandon ()
            | error ->
                report error

                if context.Response.HasStarted then
                    abort DeliveryInterruption.WriteFailed context
                else
                    let reason =
                        match context.Items.TryGetValue dispatchKey with
                        | true, (:? Invocation as invocation) when invocation = Settled ->
                            HostFailureReason.CompletedResponseFailed
                        | true, _ -> HostFailureReason.DispatchUnconfirmed
                        | _ ->
                            AuthDependencyFailure.tryFind error
                            |> Option.defaultValue HostFailureReason.BeforeDispatchFailed

                    try
                        context.Response.Clear()
                        do! (hostFailure context reason).ExecuteAsync context
                    with _ ->
                        abort DeliveryInterruption.WriteFailed context
        }
