namespace ClaimGrind.Server

open ClaimGrind.Domain

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Server.Composition
open ClaimGrind.Wire

module internal AttachmentRoutes =
    let private failure value =
        let classification, fault =
            match value with
            | AttachmentTransferFailure.Rejected _ -> ReplyKind.Rejected, None
            | AttachmentTransferFailure.Failed fault -> ReplyKind.Failed, Some fault

        {
            RouteReply.Response =
                RouteBody.Json
                    {
                        Class = classification
                        Fault = fault
                        Wire = AttachmentTransport.failure.Write value
                    }
        }

    let private uploadReply selection (released: Released<ExecuteReply>) =
        let outcome = released.Value

        let represented =
            match selection with
            | Representation.Human -> RepresentationReply.Human(HumanReplies.execute outcome)
            | Representation.Data -> RepresentationReply.Data outcome

        {
            RouteReply.Response = RouteBody.Json(Endpoint.reply Api.operationExecute represented)
        }

    [<NoComparison; NoEquality>]
    type private Intake =
        | Upload of OperationSubmission * ReadOnlyMemory<byte>
        | Read of AttachmentReadRequest

    let private intake transfer manifestLimit context token =
        task {
            match transfer with
            | AttachmentTransfer.Upload ->
                HttpBody.setTransportLimit
                    (AttachmentTransport.maximumUploadBytes manifestLimit)
                    context

                let! result =
                    AttachmentMultipart.read
                        (AttachmentMultipart.boundary context |> Option.get)
                        manifestLimit
                        Service.attachmentUploadIntent
                        context.Request.Body
                        token

                return
                    result
                    |> Result.map Upload
                    |> Result.mapError (RouteSupport.bodyFailureReason context)
            | AttachmentTransfer.Download
            | AttachmentTransfer.Preview ->
                HttpBody.setTransportLimit manifestLimit context

                match! HttpBody.readWithin manifestLimit context.Request.Body token with
                | Error problem -> return Error(RouteSupport.bodyFailureReason context problem)
                | Ok bytes ->
                    return
                        Codec.decode manifestLimit AttachmentTransport.request bytes
                        |> Result.map Read
                        |> Result.mapError (fun _ -> HostFailureReason.InputInvalid)
        }

    /// The answer to a sign-in that stated no accepted method, in the shape the transfer expects.
    let private unprovenReply representation context input =
        match input with
        | Upload(submission, _) ->
            RequestLog.operation submission.OperationId context
            uploadReply representation (Service.Disclosure.unprovenExecute submission)
        | Read _ ->
            HumanReplies.transferRejection Service.Disclosure.unprovenRefusal
            |> AttachmentTransferFailure.Rejected
            |> failure

    let private invoke
        transfer
        representation
        installation
        input
        services
        (context: HttpContext)
        (token: CancellationToken)
        =
        task {
            token.ThrowIfCancellationRequested()
            RouteSupport.markDispatched context

            match input with
            | Upload(submission, bytes) ->
                RequestLog.operation submission.OperationId context

                let! outcome =
                    Service.Disclosure.executeAttachmentUpload
                        services
                        submission
                        bytes
                        CancellationToken.None

                RouteSupport.markCompleted context
                return Ok(uploadReply representation outcome)
            | Read request ->
                let services = Service.withReadCancellation context.RequestAborted services

                let action =
                    match transfer with
                    | AttachmentTransfer.Download -> Service.Disclosure.downloadAttachment
                    | AttachmentTransfer.Preview -> Service.Disclosure.previewAttachment
                    | AttachmentTransfer.Upload ->
                        invalidArg (nameof transfer) "Upload uses a manifest."

                let! outcome = action services request token
                RouteSupport.markCompleted context

                return
                    Ok(
                        match outcome with
                        | Outcome.Succeeded content ->
                            {
                                RouteReply.Response =
                                    RouteBody.Attachment(transfer, content, installation)
                            }
                        | Outcome.Rejected refusal ->
                            failure (
                                AttachmentTransferFailure.Rejected(
                                    HumanReplies.transferRejection refusal
                                )
                            )
                        | Outcome.Failed fault -> failure (AttachmentTransferFailure.Failed fault)
                    )
        }

    /// How a transfer ends, once its body and its work are done with.
    [<RequireQualifiedAccess; NoComparison; NoEquality>]
    type private Ending =
        /// Refused before a byte of its body was read.
        | Unread of IResult
        /// Refused while its body was arriving; the rest is still to be received.
        | PartWay of IResult
        /// Answered by the core, or refused after its body was read.
        | Answered of IResult
        /// The reply carries the file.
        | File of IResult

    /// Receives a transfer and carries it out, and returns only its ending. The bytes of an upload stay in
    /// here, so that the caller can give the transfer place back before it writes the reply.
    let private carryOut
        transfer
        manifestLimit
        representation
        (installation: Guid)
        withActor
        signedIn
        (context: HttpContext)
        (deadline: CancellationToken)
        =
        task {
            let identity = SignedIn.key signedIn
            let upload = transfer = AttachmentTransfer.Upload
            let uploads = context.RequestServices.GetRequiredService<UploadBudget>()
            let changes = context.RequestServices.GetRequiredService<ChangeBudget>()

            // An upload is refused before its body is read unless its principal's budget
            // holds the declared length, or the largest upload when none is declared.
            let budgetWait =
                if upload then
                    let largest = AttachmentTransport.maximumUploadBytes manifestLimit |> int64

                    let declared =
                        context.Request.ContentLength
                        |> Option.ofNullable
                        |> Option.defaultValue largest

                    uploads.SecondsUntil(identity, min declared largest)
                else
                    None

            // An upload is a change too: its entry costs the minimum change. Only the place's
            // holder spends the principal's uploads, so the budget still holds the file.
            let charge =
                function
                | Upload(_, bytes) ->
                    changes.TryCharge(identity, 0L)
                    |> Result.bind (fun () -> uploads.TryCharge(identity, int64 bytes.Length))
                | Read _ -> Ok()

            match budgetWait with
            | Some seconds -> return Ending.Unread(RouteSupport.rateLimitedFor context seconds)
            | None ->
                match! intake transfer manifestLimit context deadline with
                | Error reason ->
                    if reason <> HostFailureReason.RuntimeStopping then
                        deadline.ThrowIfCancellationRequested()

                    return Ending.PartWay(RouteSupport.hostFailure context reason)
                | Ok input ->
                    deadline.ThrowIfCancellationRequested()

                    let! outcome =
                        task {
                            match signedIn with
                            | SignedIn.Unproven _ ->
                                return
                                    charge input
                                    |> Result.map (fun () ->
                                        unprovenReply representation context input)
                                    |> Result.mapError (RouteSupport.rateLimitedFor context)
                                    |> Ok
                            | SignedIn.Proven principal ->
                                let admission =
                                    context.RequestServices.GetRequiredService<PrincipalAdmission>()

                                let workload =
                                    if upload then
                                        RequestWorkload.Write
                                    else
                                        RequestWorkload.Read

                                match! admission.Acquire(identity, workload, deadline) with
                                | None ->
                                    return
                                        RouteSupport.hostFailure
                                            context
                                            HostFailureReason.RateLimited
                                        |> Error
                                        |> Ok
                                | Some provider ->
                                    use _provider = provider

                                    return!
                                        withActor identity deadline (fun core ->
                                            let core =
                                                AuthenticatedPrincipals.serviceContext
                                                    principal
                                                    core

                                            match charge input with
                                            | Error seconds ->
                                                RouteSupport.rateLimitedFor context seconds
                                                |> Error
                                                |> Task.FromResult
                                            | Ok() ->
                                                invoke
                                                    transfer
                                                    representation
                                                    installation
                                                    input
                                                    core
                                                    context
                                                    deadline)
                        }

                    match outcome with
                    | Ok(Ok result) -> RouteSupport.classifyRouteReply result context
                    | _ -> ()

                    deadline.ThrowIfCancellationRequested()

                    match outcome with
                    | Ok(Error refusal) -> return Ending.Answered refusal
                    | Error refusal ->
                        return Ending.Answered(RouteSupport.actorAdmission context refusal)
                    | Ok(Ok result) ->
                        context.Response.Headers["ClaimGrind-Installation"] <-
                            installation.ToString("D")

                        let reply = RouteSupport.renderActorReply result

                        match result.Response with
                        | RouteBody.Attachment _ -> return Ending.File reply
                        | _ -> return Ending.Answered reply
        }

    let handle
        transfer
        (configuration: WriterConfiguration)
        installationId
        withActor
        (context: HttpContext)
        : Task =
        task {
            HttpHeaders.noStore context

            let manifestLimit = Limits.MaximumRequestBytes
            let upload = transfer = AttachmentTransfer.Upload

            let send (result: IResult) = result.ExecuteAsync context

            let gate =
                if upload then
                    ApiRoutes.admitPost
                        (RequestGate.actorUpload (fun context ->
                            (AttachmentMultipart.boundary context).IsSome
                            && AttachmentMultipart.acceptsIdentity context))
                        (AttachmentTransport.maximumUploadBytes manifestLimit)
                        configuration
                else
                    ApiRoutes.admit configuration

            let representation =
                if upload then
                    ApiRoutes.representation context
                elif ApiRoutes.withoutRepresentation context then
                    Ok Representation.defaultSelection
                else
                    Error()

            match representation, ApiRoutes.installationBinding context with
            | _ when not (ApiRoutes.handshake context) ->
                do! send (RouteSupport.hostFailure context HostFailureReason.ContractMismatch)
            | Error(), _
            | _, None -> do! send (RouteSupport.hostFailure context HostFailureReason.InputInvalid)
            | Ok representation, Some installation ->
                match! gate context with
                | Error problem -> do! send (RouteSupport.gateFailure context problem)
                | Ok _ when installation <> installationId ->
                    do!
                        send (
                            RouteSupport.hostFailure context HostFailureReason.InstallationMismatch
                        )
                | Ok signedIn ->
                    let identity = SignedIn.key signedIn

                    let transferAdmission =
                        context.RequestServices.GetRequiredService<AttachmentTransferAdmission>()

                    match transferAdmission.TryAcquire identity with
                    | None ->
                        do! send (RouteSupport.hostFailure context HostFailureReason.RateLimited)
                    | Some lease ->
                        let stopping =
                            context.RequestServices
                                .GetRequiredService<IHostApplicationLifetime>()
                                .ApplicationStopping

                        use deadline =
                            CancellationTokenSource.CreateLinkedTokenSource(
                                context.RequestAborted,
                                stopping
                            )

                        let interrupt () =
                            let cause =
                                if stopping.IsCancellationRequested then
                                    DeliveryInterruption.HostStopping
                                elif context.RequestAborted.IsCancellationRequested then
                                    DeliveryInterruption.ClientDisconnected
                                else
                                    DeliveryInterruption.TransferDeadline

                            RouteSupport.abort cause context

                        deadline.CancelAfter AdmissionPolicy.attachmentTransferDeadline

                        let answer reply =
                            task {
                                use _abort = deadline.Token.Register(Action interrupt)
                                do! send reply

                                if not (StorageFailureLog.clientDisconnected ()) then
                                    do! context.Response.CompleteAsync()
                            }

                        try
                            use place = lease

                            let! ending =
                                carryOut
                                    transfer
                                    manifestLimit
                                    representation
                                    installation
                                    withActor
                                    signedIn
                                    context
                                    deadline.Token

                            // Whoever reads the reply may send the next transfer at once. A reply that
                            // carries a file keeps the place until the file is written.
                            match ending with
                            | Ending.File _ -> ()
                            | Ending.Unread _
                            | Ending.PartWay _
                            | Ending.Answered _ -> place.Dispose()

                            match ending with
                            | Ending.Unread reply -> do! send reply
                            | Ending.PartWay reply ->
                                do! send reply

                                do!
                                    HttpBody.receiveRefusedTransfer
                                        identity
                                        (AttachmentTransport.maximumUploadBytes manifestLimit)
                                        context
                                        deadline.Token
                            | Ending.Answered reply
                            | Ending.File reply -> do! answer reply
                        with :? OperationCanceledException as error when
                            error.CancellationToken = deadline.Token
                            && deadline.IsCancellationRequested ->
                            if StorageFailureLog.clientDisconnected () then
                                context.RequestAborted.ThrowIfCancellationRequested()
                            else
                                interrupt ()
        }
