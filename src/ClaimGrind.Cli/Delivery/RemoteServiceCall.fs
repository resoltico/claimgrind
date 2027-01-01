namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Json
open System
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Threading

module RemoteServiceCall =
    [<NoEquality; NoComparison>]
    type Access =
        {
            Service: Uri
            InstallationId: Guid option
            Authorization: AuthenticationHeaderValue
        }

    [<Literal>]
    let MaximumResponseBytes = Limits.MaximumResponseBytes

    let private invalid frame =
        CliReply.local CliFailure.InvalidResponse
        |> CliReply.transportFailure frame true

    let private encode frame make =
        try
            make ()
        with :? ArgumentException ->
            invalid frame

    let internal singleton (header: string) (headers: HttpHeaders) =
        match headers.TryGetValues header with
        | true, values ->
            match List.ofSeq (nonNull values) with
            | [ value ] -> Some value
            | _ -> None
        | _ -> None

    let internal acceptsJsonMedia (headers: HttpContentHeaders) =
        match headers.NonValidated.TryGetValues "Content-Type" with
        | true, values -> values |> Seq.toList |> HttpJson.acceptsMedia
        | _ -> false

    let internal hostContractIdentity (failure: HostFailure) (response: HttpResponseMessage) =
        if failure.Code = HostFailureCode.ContractMismatch then
            singleton HostFailureReason.ContractIdentityHeader response.Headers
            |> Option.bind (fun value ->
                ResponseScalars.digest.Read "$" (JsonValue.String value) |> Result.toOption)
        else
            None

    /// The reply of a host that did not carry the request out, or an invalid response.
    let internal readHostFailure frame (response: HttpResponseMessage) value =
        match HostFailureCodecs.reply.Read "$" value with
        | Ok failure when HostFailureCodecs.matchesStatus (int response.StatusCode) failure ->
            encode frame (fun () ->
                CliReply.serviceFailure frame failure
                |> CliReply.withHostContractIdentity (hostContractIdentity failure response))
        | _ -> invalid frame

    let internal readResponse frame (response: HttpResponseMessage) cancelled =
        task {
            if not (acceptsJsonMedia response.Content.Headers) then
                return invalid frame
            else
                do! response.Content.LoadIntoBufferAsync(int64 MaximumResponseBytes, cancelled)
                let! bytes = response.Content.ReadAsByteArrayAsync cancelled

                match StrictJson.read MaximumResponseBytes bytes with
                | Ok value ->
                    match ServiceReply.read (Frames.endpoint frame) value with
                    | Ok reply when reply.Status = int response.StatusCode ->
                        return
                            encode frame (fun () ->
                                CliReply.ofReply frame reply
                                |> Result.defaultWith (fun _ -> invalid frame))
                    | _ -> return readHostFailure frame response value
                | Error _ -> return invalid frame
        }

    let internal confirms (installation: Guid) (response: HttpResponseMessage) =
        singleton HttpNames.InstallationHeader response.Headers = Some(installation.ToString("D"))

    let private multipart frame bytes =
        let content = new MultipartFormDataContent()

        let part media name file bytes =
            let body = new ByteArrayContent(bytes: byte array)
            body.Headers.ContentType <- MediaTypeHeaderValue media

            body.Headers.ContentDisposition <-
                ContentDispositionHeaderValue("form-data", Name = name, FileName = file)

            content.Add body

        part
            AttachmentTransport.manifestMediaType
            AttachmentTransport.manifestPartName
            AttachmentTransport.manifestFileName
            (Frames.inputBytes frame)

        part
            AttachmentTransport.downloadMediaType
            AttachmentTransport.filePartName
            AttachmentTransport.fileName
            bytes

        content

    let private retryDelay (reply: CliReply) (response: HttpResponseMessage) =
        let advised () =
            let delay =
                match Option.ofObj response.Headers.RetryAfter with
                | Some header when header.Delta.HasValue -> Some header.Delta.Value
                | Some header when header.Date.HasValue ->
                    Some(header.Date.Value - DateTimeOffset.UtcNow)
                // The typed header is null both when it is absent and when it cannot be read.
                | _ when response.Headers.NonValidated.Contains "Retry-After" -> None
                | _ -> Some(TimeSpan.FromSeconds 1.)

            // A resend sooner than the host advises would be refused again; a longer or unreadable
            // wait is the caller's decision, so the refusal stands.
            delay
            |> Option.filter (fun delay -> delay <= TimeSpan.FromSeconds 5.)
            |> Option.map (fun delay -> max delay TimeSpan.Zero)

        match reply.Frame.Result with
        | FrameResult.HostFailure failure when
            failure.Code = HostFailureCode.RateLimited
            && (ChangeConsequence.hostFailure failure.Phase).CanResendExact
            && not (ChangeConsequence.hostFailure failure.Phase).MayHaveRecorded
            ->
            advised ()
        // The exact request confirms a change the recovery witness has not yet anchored.
        | FrameResult.Reply value when
            (ChangeConsequence.reply value.Class |> fst).Settlement =
                OperationSettlement.Unwitnessed
            ->
            advised ()
        | _ -> None

    let private unwitnessed (reply: CliReply) =
        match reply.Frame.Result with
        | FrameResult.Reply value ->
            (ChangeConsequence.reply value.Class |> fst).Settlement =
                OperationSettlement.Unwitnessed
        | _ -> false

    /// The first reply already says the change was recorded. A resend that does not settle the
    /// operation, such as a refusal before writing, must not replace it.
    let private afterResend (first: CliReply) (resent: CliReply) =
        let settles =
            match resent.Frame.Result with
            | FrameResult.Reply value ->
                ChangeConsequence.settlesRecovery (ChangeConsequence.reply value.Class |> fst)
            | _ -> false

        if unwitnessed first && not settles then first else resent

    let rec private sendAsking
        ask
        (client: HttpClient)
        (access: Access)
        frame
        beforeSend
        (cancelled: CancellationToken)
        (deadline: CancellationToken)
        =
        task {
            let service = access.Service
            let authorization = access.Authorization
            let endpoint = Frames.endpoint frame
            let upload = Frames.upload frame

            let method, path =
                match upload with
                | Some _ -> AttachmentTransport.method, AttachmentTransport.uploadPath
                | None -> Api.method endpoint, Api.path endpoint

            use request = new HttpRequestMessage(method, Uri(service, path))

            access.InstallationId
            |> Option.iter (fun id ->
                request.Headers.Add(HttpNames.InstallationHeader, id.ToString("D")))

            request.Headers.Authorization <- authorization
            request.Headers.Accept.Add(MediaTypeWithQualityHeaderValue "application/json")
            request.Headers.Add(HttpNames.ContractHeader, ContractIdentity.value)

            Frames.approval frame
            |> Option.iter (fun approval ->
                request.Headers.Add(Approval.HeaderName, approval.Value))

            Frames.approvalId frame
            |> Option.iter (fun id -> request.Headers.Add(Approval.IdHeaderName, id.ToString("D")))

            Frames.approvalProof frame
            |> Option.iter (fun proof -> request.Headers.Add(Approval.ProofHeaderName, proof))

            if Api.requiresRepresentation endpoint then
                request.Headers.Add(
                    Representation.HeaderName,
                    Representation.token (Frames.representation frame)
                )

            match upload with
            | Some bytes ->
                request.Content <- multipart frame bytes
                // The server can refuse from the headers alone; a file on its way would hide why.
                // HttpClient waits a second at most, because a proxy may never answer the question.
                request.Headers.ExpectContinue <- Nullable ask
            | None when Api.method endpoint = HttpMethod.Post ->
                let content = new ByteArrayContent(Frames.inputBytes frame)
                content.Headers.ContentType <- MediaTypeHeaderValue "application/json"
                request.Content <- content
            | None -> ()

            deadline.ThrowIfCancellationRequested()
            beforeSend ()

            try
                use! response =
                    client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline)

                if ask && response.StatusCode = HttpStatusCode.ExpectationFailed then
                    // Something on the way cannot pass the question on, and has acted on nothing.
                    return! sendAsking false client access frame beforeSend cancelled deadline
                else
                    let! reply = readResponse frame response deadline

                    let reply =
                        reply
                        |> CliReply.withApprovalProof (
                            singleton Approval.ProofHeaderName response.Headers
                        )

                    match reply.Frame.Result with
                    | FrameResult.Reply _ when
                        upload.IsSome
                        && not (
                            access.InstallationId |> Option.exists (fun id -> confirms id response)
                        )
                        ->
                        return invalid frame, None
                    | _ -> return reply, retryDelay reply response
            with
            | :? OperationCanceledException when cancelled.IsCancellationRequested ->
                return
                    (CliReply.local CliFailure.Cancelled |> CliReply.transportFailure frame true),
                    None
            | :? HttpRequestException
            | :? OperationCanceledException
            | :? IO.IOException
            | :? InvalidOperationException ->
                return
                    (CliReply.local CliFailure.ServiceUnavailable
                     |> CliReply.transportFailure frame true),
                    None
        }

    let private sendBound client access frame beforeSend cancelled =
        task {
            use deadline = HttpRequestDeadline.link client cancelled

            let send () =
                sendAsking
                    (Frames.upload frame).IsSome
                    client
                    access
                    frame
                    beforeSend
                    cancelled
                    deadline.Token

            let! first, retry = send ()

            match retry with
            | None -> return first
            | Some delay ->
                try
                    do! System.Threading.Tasks.Task.Delay(delay, deadline.Token)
                    let! reply, _ = send ()
                    return afterResend first reply
                with :? OperationCanceledException ->
                    return first
        }

    let send (client: HttpClient) (access: Access) frame beforeSend (cancelled: CancellationToken) =
        if Api.requiresInstallation (Frames.endpoint frame) && access.InstallationId.IsNone then
            System.Threading.Tasks.Task.FromResult(
                CliReply.local CliFailure.Internal |> CliReply.transportFailure frame false
            )
        elif
            Api.terminatesSessions (Frames.endpoint frame)
            && Frames.installationId frame <> access.InstallationId
        then
            System.Threading.Tasks.Task.FromResult(
                CliReply.local CliFailure.InstallationMismatch
                |> CliReply.transportFailure frame false
            )
        else
            sendBound client access frame beforeSend cancelled

    /// Whether the service would record the request once the person approves it.
    let reviewed (reply: CliReply) =
        match reply.Frame.Result with
        | FrameResult.Reply value ->
            match ServiceReply.value Api.operationPreview value with
            | Some(RepresentationReply.Data {
                                                Outcome = Outcome.Succeeded(Previewed.Reviewed _)
                                            }) -> true
            | _ -> false
        | _ -> false

    /// Whether the service refused a request only because nobody approved it.
    let approvalRequired (reply: CliReply) =
        match reply.Frame.Result with
        | FrameResult.Reply value ->
            match ServiceReply.value Api.operationExecute value with
            | Some(RepresentationReply.Data {
                                                Outcome = ExecuteResult.Rejected Refusal.ApprovalRequired
                                            }) -> true
            | Some(RepresentationReply.Human {
                                                 Outcome = HumanExecuteResult.Rejected(HumanRejection.Refused advice)
                                             }) -> advice.Action = RecommendedAction.Approve
            | _ ->
                match ServiceReply.value Api.disclosureTrail value with
                | Some(RepresentationReply.Data(Outcome.Rejected Refusal.ApprovalRequired)) -> true
                | Some(RepresentationReply.Human {
                                                     Outcome = HumanReadOutcome.Rejected(HumanRejection.Refused advice)
                                                 }) -> advice.Action = RecommendedAction.Approve
                | _ -> false
        | _ -> false

    let private signInCause =
        function
        | PreparationCause.Requester(RequesterKind.SignInRequired | RequesterKind.SecondFactorRequired)
        | PreparationCause.LocalFailure CliFailure.AuthenticationFailed -> true
        | PreparationCause.HostFailure failure -> failure.Code = HostFailureCode.SessionRejected
        | _ -> false

    let signInRequired (reply: CliReply) =
        match reply.Frame.Result with
        | FrameResult.PreparationFailure value -> signInCause value.Cause
        | FrameResult.HostFailure failure -> failure.Code = HostFailureCode.SessionRejected
        | FrameResult.LocalFailure CliFailure.AuthenticationFailed -> true
        | FrameResult.Reply value ->
            match ServiceReply.value Api.context value with
            | Some(RepresentationReply.Data(Outcome.Succeeded {
                                                                  Requester = RequesterState.SignInRequired | RequesterState.SecondFactorRequired
                                                              })) -> true
            | Some(RepresentationReply.Human {
                                                 Outcome = HumanReadOutcome.Succeeded document
                                             }) ->
                match document.Subject with
                | DocumentSubject.Requester subject ->
                    subject.State = RequesterKind.SignInRequired
                    || subject.State = RequesterKind.SecondFactorRequired
                | _ -> false
            | _ -> false
        | _ -> false

    /// The context read supplies a scope or a compact preparation cause.
    let private select scope (client: HttpClient) (access: Access) (cancelled: CancellationToken) =
        task {
            let invocation =
                Frames.create Api.context ()
                |> Result.defaultWith (fun _ -> invalidOp "The empty context request must admit.")

            let refuse cause =
                Error(CliReply.preparation invocation PreparationStep.Context cause)

            try
                let! reply = send client access invocation ignore cancelled

                if cancelled.IsCancellationRequested then
                    return refuse (PreparationCause.LocalFailure CliFailure.Cancelled)
                else
                    match reply.Frame.Result with
                    | FrameResult.Reply value ->
                        match ServiceReply.value Api.context value with
                        | Some(RepresentationReply.Data(Outcome.Succeeded context)) ->
                            match scope context with
                            | Some scope -> return Ok scope
                            | None ->
                                return
                                    refuse (
                                        PreparationCause.Requester(
                                            RequesterState.kind context.Requester
                                        )
                                    )
                        | Some(RepresentationReply.Data(Outcome.Rejected refusal)) ->
                            return refuse (CliReply.preparationRefusal refusal)
                        | Some(RepresentationReply.Data(Outcome.Failed fault)) ->
                            return refuse (PreparationCause.CoreFault fault)
                        | _ ->
                            return refuse (PreparationCause.LocalFailure CliFailure.InvalidResponse)
                    | _ ->
                        return Error(CliReply.prepareFrom invocation PreparationStep.Context reply)
            with
            | :? OperationCanceledException when cancelled.IsCancellationRequested ->
                return refuse (PreparationCause.LocalFailure CliFailure.Cancelled)
            | :? HttpRequestException
            | :? OperationCanceledException
            | :? IO.IOException ->
                return refuse (PreparationCause.LocalFailure CliFailure.ServiceUnavailable)
        }

    let context client access cancelled =
        select (fun context -> RequesterState.activeScope context.Requester) client access cancelled

    let terminationScope client access cancelled =
        select _.TerminationScope client access cancelled
