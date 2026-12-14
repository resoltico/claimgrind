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

    let private failure context reason =
        HttpHeaders.noStore context
        HttpBody.closeIfDeclaredOverTransportLimit context

        if reason = HostFailureReason.RateLimited then
            context.Response.Headers.RetryAfter <- "1"

        if reason = HostFailureReason.ContractMismatch then
            context.Response.Headers[HostFailureReason.ContractIdentityHeader] <-
                ContractIdentity.value

        RequestLog.hostReason reason context
        WebWire.hostFailure reason

    let hostFailure context reason =
        if reason = HostFailureReason.MethodRejected then
            invalidArg (nameof reason) "Method refusals require an Allow header."

        failure context reason

    let actorAdmission context =
        function
        | ActorAdmissionFailure.Stopping -> hostFailure context HostFailureReason.RuntimeStopping
        | ActorAdmissionFailure.WitnessBusy -> hostFailure context HostFailureReason.RateLimited
        | ActorAdmissionFailure.WitnessUnavailable ->
            hostFailure context HostFailureReason.WitnessUnavailable
        | ActorAdmissionFailure.WitnessInactive ->
            hostFailure context HostFailureReason.WitnessInactive

    let methodRejected (context: HttpContext) first remaining =
        context.Response.Headers.Allow <- String.concat ", " (first :: remaining)
        failure context HostFailureReason.MethodRejected

    let bodyFailureReason (context: HttpContext) =
        function
        | BodyProblem.BodyCancelled when (HttpBody.stoppingToken context).IsCancellationRequested ->
            HostFailureReason.RuntimeStopping
        | BodyProblem.BodyCancelled when StorageFailureLog.clientDisconnected () ->
            raise (OperationCanceledException(context.RequestAborted))
        | BodyProblem.BodyTooLarge -> HostFailureReason.BodyTooLarge
        | BodyProblem.BodyCancelled
        | BodyProblem.BodyUnreadable -> HostFailureReason.InputInvalid

    let gateFailure context =
        function
        | GateFailure.UntrustedConnection ->
            hostFailure context HostFailureReason.ConnectionRejected
        | GateFailure.OriginRejected
        | GateFailure.FetchMetadataRejected -> hostFailure context HostFailureReason.OriginRejected
        | GateFailure.UnsupportedMediaType ->
            hostFailure context HostFailureReason.MediaTypeRejected
        | GateFailure.BodyTooLarge -> hostFailure context HostFailureReason.BodyTooLarge
        | GateFailure.SessionRejected -> hostFailure context HostFailureReason.SessionRejected
        | GateFailure.IdentityProviderUnavailable ->
            hostFailure context HostFailureReason.IdentityProviderUnavailable
        | GateFailure.IdentityProviderUntrusted ->
            hostFailure context HostFailureReason.IdentityProviderUntrusted
        | GateFailure.AdmissionRejected -> hostFailure context HostFailureReason.RateLimited
        | GateFailure.AntiforgeryRejected ->
            hostFailure context HostFailureReason.AntiforgeryRejected

    let inputFailure context problem =
        hostFailure context (bodyFailureReason context problem)

    let reply (reply: ClassifiedReply) context =
        RequestLog.reply reply.Class context
        WebWire.reply reply.Wire

    let recordActorReply (result: RouteReply) context =
        result.RecordedBy
        |> Option.iter (fun actor -> RequestLog.actor (ActorId.value actor) context)

        match result.Response with
        | RouteBody.Json value -> RequestLog.reply value.Class context
        | RouteBody.Csv _
        | RouteBody.Attachment _ ->
            RequestLog.reply ClaimGrind.Application.Contracts.ReplyKind.Succeeded context

    let renderActorReply (result: RouteReply) =
        match result.Response with
        | RouteBody.Json value -> WebWire.reply value.Wire
        | RouteBody.Csv(body, filename, installation) ->
            WebWire.csv body.Value.Bytes filename installation body.Value.NextCursor
        | RouteBody.Attachment(transfer, content, installation) ->
            WebWire.attachment transfer content.Value installation

    let actorReply (result: RouteReply) context =
        recordActorReply result context
        renderActorReply result

    let abort cause (context: HttpContext) =
        RequestLog.interrupted cause context
        context.Abort()

    let handleFailures
        (sink: TextWriter)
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
                RequestLog.reportException sink error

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
