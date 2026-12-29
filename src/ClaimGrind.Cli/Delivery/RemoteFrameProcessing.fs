namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.IO
open System.Threading
open System.Threading.Tasks

type private RemoteSessionHolder(load: unit -> Result<RemoteConfiguration, CliFailure>) =
    let mutable session: RemoteAccessSession option = None

    member _.Acquire() =
        match session with
        | Some value -> Ok value
        | None ->
            match load () with
            | Error failure -> Error failure
            | Ok configuration ->
                match RemoteAccessSession.Open configuration with
                | Error failure -> Error failure
                | Ok opened ->
                    session <- Some opened
                    Ok opened

    member _.Discard(cancelled) =
        match session with
        | Some value -> value.DiscardTokens cancelled
        | None -> Task.FromResult()

    interface IDisposable with
        member _.Dispose() =
            session |> Option.iter (fun value -> (value :> IDisposable).Dispose())
            session <- None

/// Already-authenticated transport inputs; tests can replace HTTP without bypassing routing/recovery.
[<NoEquality; NoComparison>]
type internal AuthenticatedFrameAccess =
    {
        Configuration: RemoteConfiguration
        Client: System.Net.Http.HttpClient
        TransferClient: System.Net.Http.HttpClient
        IsCurrent: AccessToken -> bool
        Discard: CancellationToken -> Task<unit>
        Clock: TimeProvider
        JournalDirectory: unit -> Result<string, CliFailure>
        /// Only a person can approve a request, for the credential it will be sent with. The error is
        /// the setting that this needs and that is missing.
        Approve:
            Result<
                AccessToken
                    -> (PrincipalKey -> ApprovalFingerprint option)
                    -> CancellationToken
                    -> Task<Result<AccessToken * ApprovalToken, CliFailure>>,
                CliFailure
             > option
    }

/// How a caller follows one request while it is prepared and sent.
[<NoEquality; NoComparison>]
type internal RequestProgress =
    {
        Sending: Invocation -> unit
        /// The person is about to be asked to approve the request. A caller without it, such as a
        /// batch, gets the service's refusal instead.
        Approving: (Invocation -> unit) option
    }

/// What an answer says about the sign-in it was sent with.
[<RequireQualifiedAccess>]
type private SignInEvidence =
    | Accepted
    /// A refusal does not say whether the sign-in caused it; the requester context does.
    | Doubted
    | Ended

module private SignInEvidence =
    let ofReply (reply: CliReply) =
        if RemoteServiceCall.signInRequired reply then
            SignInEvidence.Ended
        else
            match reply.Frame.Result with
            | FrameResult.Reply value when value.Class = ReplyKind.Rejected ->
                SignInEvidence.Doubted
            | _ -> SignInEvidence.Accepted

    let ofHost (failure: HostFailure) =
        if failure.Code = HostFailureCode.SessionRejected then
            SignInEvidence.Ended
        else
            SignInEvidence.Accepted

    let ofDownload =
        function
        | Error(AttachmentDownloadFailure.Access reply) -> ofReply reply
        | Error(AttachmentDownloadFailure.Host(failure, _)) -> ofHost failure
        | Error(AttachmentDownloadFailure.Refused(AttachmentTransferFailure.Rejected _)) ->
            SignInEvidence.Doubted
        | Error(AttachmentDownloadFailure.Refused(AttachmentTransferFailure.Failed _))
        | Error(AttachmentDownloadFailure.Local _)
        | Ok _ -> SignInEvidence.Accepted

    let ofExport =
        function
        | Error(ExportDownloadFailure.Service reply) -> ofReply reply
        | Error(ExportDownloadFailure.Export(ExportFailure.Rejected _)) -> SignInEvidence.Doubted
        | Error(ExportDownloadFailure.Export _)
        | Error(ExportDownloadFailure.Local _)
        | Ok _ -> SignInEvidence.Accepted

module private FrameInvocation =
    /// Every request sequence ends here, whichever of its requests was refused, so that one ended
    /// sign-in is refused once and the next command starts a new one.
    let private settle
        (access: AuthenticatedFrameAccess)
        (credential: unit -> AccessToken)
        (cancelled: CancellationToken)
        evidence
        (pending: Task<'result>)
        =
        task {
            let! result = pending
            let token = credential ()

            let current () =
                not cancelled.IsCancellationRequested && access.IsCurrent token

            if current () then
                let! ended =
                    task {
                        match evidence result with
                        | SignInEvidence.Accepted -> return false
                        | SignInEvidence.Ended -> return true
                        | SignInEvidence.Doubted ->
                            let target: RemoteServiceCall.Access =
                                {
                                    Service = access.Configuration.Service
                                    InstallationId = None
                                    Authorization = token.Authorization
                                }

                            match! RemoteServiceCall.context access.Client target cancelled with
                            | Error status -> return RemoteServiceCall.signInRequired status
                            | Ok _ -> return false
                    }

                if ended && current () then
                    do! access.Discard cancelled

            return result
        }

    let private termination
        (access: AuthenticatedFrameAccess)
        (target: RemoteServiceCall.Access)
        frame
        beforeSend
        cancelled
        =
        task {
            let target =
                { target with
                    InstallationId = Frames.installationId frame
                }

            match! RemoteServiceCall.terminationScope access.Client target cancelled with
            | Error reply -> return CliReply.prepareFrom frame PreparationStep.Context reply
            | Ok scope ->
                match Frames.bindInstallation scope.InstallationId frame with
                | Error failure ->
                    return CliReply.prepareLocal frame PreparationStep.InstallationBinding failure
                | Ok bound ->
                    return!
                        RemoteServiceCall.send
                            access.Client
                            { target with
                                InstallationId = Some scope.InstallationId
                            }
                            bound
                            (fun () -> beforeSend bound)
                            cancelled
        }

    /// Asks the person to approve a command that the core declares to need it. A free review comes
    /// first, so nobody approves a request that would be refused anyway, or that has its receipt.
    let private approved
        (access: AuthenticatedFrameAccess)
        (token: AccessToken)
        (target: RemoteServiceCall.Access)
        frame
        progress
        cancelled
        =
        task {
            match access.Approve, progress.Approving with
            | Some(Error missing), Some _ when Frames.requiresApproval frame ->
                return Error(frame, missing)
            | Some(Ok approve), Some approving when Frames.requiresApproval frame ->
                // The whole lifetime of a new ID is left for the person to approve it.
                let frame =
                    Frames.renewProvisional
                        (fun () -> Guid.CreateVersion7(access.Clock.GetUtcNow()))
                        frame

                match Frames.review frame with
                | None -> return Ok(token, frame)
                | Some review ->
                    let! answer =
                        RemoteServiceCall.send access.Client target review ignore cancelled

                    if not (RemoteServiceCall.reviewed answer) then
                        // The execution gets the service's own refusal, or its receipt.
                        return Ok(token, frame)
                    else
                        approving frame

                        match! approve token (Frames.fingerprint frame) cancelled with
                        | _ when cancelled.IsCancellationRequested ->
                            return Error(frame, CliFailure.Cancelled)
                        | Error failure -> return Error(frame, failure)
                        | Ok(current, approval) ->
                            return Ok(current, Frames.withApproval approval frame)
            | _ -> return Ok(token, frame)
        }

    /// Sends a read that the core declares to need an approval. Without one, the service answers whether
    /// this requester needs it and whether anything else is wrong, so it is asked first.
    let private approvedRead
        (access: AuthenticatedFrameAccess)
        (current: AccessToken ref)
        (target: RemoteServiceCall.Access)
        frame
        progress
        cancelled
        =
        let send (target: RemoteServiceCall.Access) frame =
            RemoteServiceCall.send
                access.Client
                target
                frame
                (fun () -> progress.Sending frame)
                cancelled

        task {
            match access.Approve, progress.Approving with
            | Some approve, Some approving ->
                match approve with
                | Error missing ->
                    return CliReply.prepareLocal frame PreparationStep.Approval missing
                | Ok approve ->
                    let! answer = send target frame

                    if not (RemoteServiceCall.approvalRequired answer) then
                        return answer
                    else
                        // Drawn at random, because the provider sees the fingerprint that covers it.
                        let frame = Frames.withApprovalId (Guid.NewGuid()) frame
                        approving frame

                        match! approve current.Value (Frames.readFingerprint frame) cancelled with
                        | _ when cancelled.IsCancellationRequested ->
                            return
                                CliReply.prepareLocal
                                    frame
                                    PreparationStep.Approval
                                    CliFailure.Cancelled
                        | Error failure ->
                            return CliReply.prepareLocal frame PreparationStep.Approval failure
                        | Ok(token, approval) ->
                            current.Value <- token

                            return!
                                Frames.withApproval approval frame
                                |> send
                                    { target with
                                        Authorization = token.Authorization
                                    }
            | _ -> return! send target frame
        }

    /// An approval names the installation. A read that already has a proof goes on with it alone: nobody
    /// is asked to sign in again half-way.
    let private asksForApproval frame =
        Frames.readRequiresApproval frame && (Frames.approvalProof frame).IsNone

    let rec private prepared
        (access: AuthenticatedFrameAccess)
        (current: AccessToken ref)
        frame
        (progress: RequestProgress)
        consent
        cancelled
        =
        task {
            let token = current.Value
            let beforeSend = progress.Sending

            let target: RemoteServiceCall.Access =
                {
                    Service = access.Configuration.Service
                    InstallationId = None
                    Authorization = token.Authorization
                }

            if Api.terminatesSessions (Frames.endpoint frame) then
                return! termination access target frame beforeSend cancelled
            elif
                not (Api.requiresInstallation (Frames.endpoint frame))
                && (Frames.endpoint frame).Id
                   <> EndpointId.Actor(ActorEndpoint.Operation OperationEndpoint.Preview)
                && not (asksForApproval frame)
            then
                return!
                    RemoteServiceCall.send
                        access.Client
                        target
                        frame
                        (fun () -> beforeSend frame)
                        cancelled
            else
                match! RemoteServiceCall.context access.Client target cancelled with
                | Error reply -> return CliReply.prepareFrom frame PreparationStep.Context reply
                | Ok context ->
                    match Frames.bindInstallation context.InstallationId frame with
                    | Error reason ->
                        return
                            CliReply.prepareLocal frame PreparationStep.InstallationBinding reason
                    | Ok _ when
                        consent
                        |> Option.exists (fun confirm ->
                            not (confirm access.Configuration.Mode context))
                        ->
                        return
                            CliReply.prepareLocal
                                frame
                                PreparationStep.Confirmation
                                CliFailure.Cancelled
                    | Ok bound ->
                        let bound =
                            if
                                (Frames.endpoint bound).Id =
                                    EndpointId.Actor(
                                        ActorEndpoint.Operation OperationEndpoint.Preview
                                    )
                            then
                                Frames.freeze bound
                            else
                                bound

                        match Api.effect (Frames.endpoint bound) with
                        | EndpointEffect.Read when Frames.readRequiresApproval bound ->
                            return!
                                approvedRead
                                    access
                                    current
                                    { target with
                                        InstallationId = Some context.InstallationId
                                    }
                                    bound
                                    progress
                                    cancelled
                        | EndpointEffect.Read
                        | EndpointEffect.OperationalWrite ->
                            return!
                                RemoteServiceCall.send
                                    access.Client
                                    { target with
                                        InstallationId = Some context.InstallationId
                                    }
                                    bound
                                    (fun () -> beforeSend bound)
                                    cancelled
                        | EndpointEffect.LedgerExecution ->
                            let target =
                                { target with
                                    InstallationId = Some context.InstallationId
                                }

                            match! approved access token target bound progress cancelled with
                            | Error(frame, failure) ->
                                return CliReply.prepareLocal frame PreparationStep.Approval failure
                            | Ok(token, frame) ->
                                current.Value <- token

                                return!
                                    handoff
                                        access
                                        token
                                        { target with
                                            Authorization = token.Authorization
                                        }
                                        context
                                        frame
                                        beforeSend
                                        cancelled

        }

    and private handoff
        (access: AuthenticatedFrameAccess)
        (token: AccessToken)
        (target: RemoteServiceCall.Access)
        (context: ActorContext)
        frame
        beforeSend
        (cancelled: CancellationToken)
        =
        task {
            let frame = Frames.refreshProvisional access.Clock Guid.CreateVersion7 frame

            let current () =
                not cancelled.IsCancellationRequested && access.IsCurrent token

            let kind =
                Frames.value Api.operationExecute frame
                |> Option.map (fun (input: OperationSubmission) -> input.Task)
                |> Option.defaultWith (fun () ->
                    invalidOp "A mutation handoff requires its admitted typed operation.")

            let identity: RecoveryIdentity =
                {
                    ServiceOrigin = access.Configuration.Service.GetLeftPart(UriPartial.Authority)
                    InstallationId = context.InstallationId
                    ActorId = ActorId.value context.ActorId
                    AttemptId = Frames.attemptId frame
                    OperationId = Frames.operationId frame |> Option.defaultValue Guid.Empty
                    Task = TaskId.token kind
                }

            let directory = access.JournalDirectory()

            if not (current ()) then
                return
                    CliReply.local CliFailure.Cancelled
                    |> CliReply.forAttempt frame DeliveryState.NotSent
            else
                match
                    directory
                    |> Result.bind (fun directory ->
                        RecoveryJournal.save directory identity
                        |> Result.map (fun () -> directory)
                        |> Result.mapError (fun () -> CliFailure.RecoveryUnavailable))
                with
                | Error problem ->
                    return CliReply.prepareLocal frame PreparationStep.Recovery problem
                | Ok _ when not (current ()) ->
                    return
                        CliReply.local CliFailure.Cancelled
                        |> CliReply.forAttempt frame DeliveryState.NotSent
                | Ok directory ->
                    let client =
                        if (Frames.upload frame).IsSome then
                            access.TransferClient
                        else
                            access.Client

                    let! reply =
                        RemoteServiceCall.send
                            client
                            { target with
                                InstallationId = Some context.InstallationId
                            }
                            frame
                            (fun () ->
                                cancelled.ThrowIfCancellationRequested()

                                if not (access.IsCurrent token) then
                                    raise (OperationCanceledException())

                                beforeSend frame)
                            cancelled

                    let consequence = Frames.changeConsequence reply.Frame

                    if ChangeConsequence.settlesRecovery consequence then
                        return
                            { reply with
                                AfterPublication =
                                    Some(fun () ->
                                        RecoveryJournal.remove directory identity |> ignore)
                            }
                    else
                        if
                            not (
                                ChangeConsequence.keepRecovery
                                    (not (Frames.mintedIdentity frame))
                                    consequence
                            )
                        then
                            RecoveryJournal.remove directory identity |> ignore

                        return reply
        }

    let authenticated (holder: RemoteSessionHolder) (cancelled: CancellationToken) reject run =
        task {
            if cancelled.IsCancellationRequested then
                return reject CliFailure.Cancelled
            elif not CliIdentity.supportsRemote then
                return
                    reject (
                        CliFailure.ConfigurationIssue(
                            CliSetting.Profile,
                            ConfigurationIssue.PlatformUnsupported
                        )
                    )
            else
                match holder.Acquire() with
                | Error failure -> return reject failure
                | Ok access ->
                    match! access.Token cancelled with
                    | Error _ when cancelled.IsCancellationRequested ->
                        return reject CliFailure.Cancelled
                    | Error failure -> return reject (AccessFailure.reported failure)
                    | Ok token ->
                        return!
                            run
                                {
                                    Configuration = access.Configuration
                                    Client = access.Client
                                    TransferClient = access.TransferClient
                                    IsCurrent = access.IsCurrent
                                    Discard = access.DiscardTokens
                                    Clock = TimeProvider.System
                                    JournalDirectory =
                                        fun () ->
                                            RecoveryJournal.location (fun name ->
                                                Environment.GetEnvironmentVariable name
                                                |> Option.ofObj)
                                    Approve =
                                        match access.Configuration.Mode with
                                        | RemoteClientMode.Automation -> None
                                        | RemoteClientMode.Interactive ->
                                            match access.Configuration.ApprovalClientId with
                                            | Some client ->
                                                Some(
                                                    Ok(fun token request cancelled ->
                                                        access.Approve
                                                            client
                                                            (token, request)
                                                            cancelled)
                                                )
                                            | None ->
                                                CliFailure.ConfigurationIssue(
                                                    CliSetting.ApprovalClientId,
                                                    ConfigurationIssue.Missing
                                                )
                                                |> Error
                                                |> Some
                                }
                                token
        }

    let invoke access token frame progress consent cancelled =
        // An approval can outlast the credential it was asked for with.
        let current = ref token

        prepared access current frame progress consent cancelled
        |> settle access (fun () -> current.Value) cancelled SignInEvidence.ofReply

    let private expectedAttachment (selection: AttachmentReadRequest) (listed: CliReply) =
        match listed.Frame.Result with
        | FrameResult.Reply reply ->
            match ServiceReply.value Api.caseAttachments reply with
            | Some(RepresentationReply.Data(Outcome.Succeeded page)) ->
                let caseMatches =
                    match selection.Target with
                    | CaseSelector.Id caseId -> caseId = page.CaseId
                    | CaseSelector.Reference reference ->
                        CaseReference.parse reference
                        |> Result.exists (fun selected ->
                            CaseReference.identity selected =
                                CaseReference.identity page.CaseReference)

                if not caseMatches then
                    Error(AttachmentDownloadFailure.Local CliFailure.InvalidResponse)
                else
                    match
                        page.Items
                        |> List.tryFind (fun row -> row.AttachmentId = selection.AttachmentId)
                    with
                    | Some row ->
                        let exact =
                            { selection with
                                Target = CaseSelector.Id page.CaseId
                            }

                        Ok(exact, row.Delivery)
                    | None ->
                        Refusal.Access AccessRefusal.ResourceUnavailable
                        |> HumanReplies.transferRejection
                        |> AttachmentTransferFailure.Rejected
                        |> AttachmentDownloadFailure.Refused
                        |> Error
            | Some(RepresentationReply.Data _) -> Error(AttachmentDownloadFailure.Access listed)
            | _ -> Error(AttachmentDownloadFailure.Local CliFailure.InvalidResponse)
        | _ -> Error(AttachmentDownloadFailure.Access listed)

    let download
        (access: AuthenticatedFrameAccess)
        (token: AccessToken)
        (selection: AttachmentReadRequest)
        (cancelled: CancellationToken)
        =
        let local = AttachmentDownloadFailure.Local >> Error

        settle
            access
            (fun () -> token)
            cancelled
            SignInEvidence.ofDownload
            (task {
                let target: RemoteServiceCall.Access =
                    {
                        Service = access.Configuration.Service
                        InstallationId = None
                        Authorization = token.Authorization
                    }

                let current () =
                    not cancelled.IsCancellationRequested && access.IsCurrent token

                match! RemoteServiceCall.context access.Client target cancelled with
                | Error reply -> return Error(AttachmentDownloadFailure.Access reply)
                | Ok _ when not (current ()) -> return local CliFailure.Cancelled
                | Ok context ->
                    let bound =
                        { target with
                            InstallationId = Some context.InstallationId
                        }

                    match Frames.create Api.caseAttachments { Target = selection.Target } with
                    | Error _ -> return local (CliFailure.InvalidFrame InvalidFrameReason.Schema)
                    | Ok request ->
                        let! listed =
                            RemoteServiceCall.send access.Client bound request ignore cancelled

                        if not (current ()) then
                            return local CliFailure.Cancelled
                        else
                            match expectedAttachment selection listed with
                            | Error refusal -> return Error refusal
                            | Ok(exact, name) ->
                                let! result =
                                    AttachmentBinaryCall.download
                                        access.TransferClient
                                        bound
                                        exact
                                        name
                                        cancelled

                                return if current () then result else local CliFailure.Cancelled
            })

    let export
        (access: AuthenticatedFrameAccess)
        (token: AccessToken)
        frame
        selection
        (window: ExportPageWindow option)
        publish
        (cancelled: CancellationToken)
        =
        let local = ExportDownloadFailure.Local >> Error

        settle
            access
            (fun () -> token)
            cancelled
            SignInEvidence.ofExport
            (task {
                let target: RemoteServiceCall.Access =
                    {
                        Service = access.Configuration.Service
                        InstallationId = None
                        Authorization = token.Authorization
                    }

                let current () =
                    not cancelled.IsCancellationRequested && access.IsCurrent token

                match! RemoteServiceCall.context access.Client target cancelled with
                | Error reply ->
                    return
                        Error(
                            ExportDownloadFailure.Service(
                                CliReply.prepareFrom frame PreparationStep.Context reply
                            )
                        )
                | Ok _ when not (current ()) -> return local CliFailure.Cancelled
                | Ok context when
                    Frames.installationId frame |> Option.exists ((<>) context.InstallationId)
                    ->
                    return local CliFailure.InstallationMismatch
                | Ok context ->
                    let target =
                        { target with
                            InstallationId = Some context.InstallationId
                        }

                    let seen = Collections.Generic.HashSet<string>(StringComparer.Ordinal)

                    window |> Option.bind _.After |> Option.iter (seen.Add >> ignore)

                    let mutable currentWindow = window
                    let mutable complete = false
                    let mutable result = Ok()

                    while not complete do
                        match!
                            ExportBinaryCall.download
                                access.TransferClient
                                target
                                frame
                                selection
                                currentWindow
                                cancelled
                        with
                        | _ when not (current ()) ->
                            result <- local CliFailure.Cancelled
                            complete <- true
                        | Error refusal ->
                            result <- Error refusal
                            complete <- true
                        | Ok(bytes, None) ->
                            publish bytes
                            complete <- true
                        | Ok(bytes, Some cursor) ->
                            match currentWindow with
                            | Some page when seen.Add cursor ->
                                publish bytes
                                currentWindow <- Some { page with After = Some cursor }
                            | _ ->
                                result <- local CliFailure.InvalidResponse
                                complete <- true

                    return result
            })

[<NoEquality; NoComparison>]
type internal RemoteStreams =
    {
        Input: Stream
        Output: Stream
        Errors: Stream
    }

[<NoEquality; NoComparison>]
type private RemoteTransport =
    {
        Invoke:
            Invocation
                -> RequestProgress
                -> (RemoteClientMode -> ActorContext -> bool) option
                -> CancellationToken
                -> Task<CliReply>
        Download:
            AttachmentReadRequest
                -> CancellationToken
                -> Task<Result<byte array, AttachmentDownloadFailure>>
        Export:
            Invocation
                -> ExportSelection
                -> ExportPageWindow option
                -> (byte array -> unit)
                -> CancellationToken
                -> Task<Result<unit, ExportDownloadFailure>>
        Discard: CancellationToken -> Task<unit>
        Owned: IDisposable
    }

module private RemoteTransport =
    let create load =
        let holder = new RemoteSessionHolder(load)

        {
            Invoke =
                fun frame progress consent cancelled ->
                    FrameInvocation.authenticated
                        holder
                        cancelled
                        (CliReply.prepareLocal frame PreparationStep.Authentication)
                        (fun access token ->
                            FrameInvocation.invoke access token frame progress consent cancelled)
            Download =
                fun selection cancelled ->
                    FrameInvocation.authenticated
                        holder
                        cancelled
                        (AttachmentDownloadFailure.Local >> Error)
                        (fun access token ->
                            FrameInvocation.download access token selection cancelled)
            Export =
                fun frame selection window publish cancelled ->
                    FrameInvocation.authenticated
                        holder
                        cancelled
                        (ExportDownloadFailure.Local >> Error)
                        (fun access token ->
                            FrameInvocation.export
                                access
                                token
                                frame
                                selection
                                window
                                publish
                                cancelled)
            Discard = holder.Discard
            Owned = holder
        }

type RemoteFrameProcessor
    private (streams: RemoteStreams, language, render, transport: RemoteTransport) =
    let input = streams.Input

    let delivery =
        ClaimGrind.Cli.FrameDelivery(streams.Output, streams.Errors, language, render)

    let invoke = transport.Invoke

    let exchangeAs approving frame consent stopped =
        delivery.Prepare frame

        task {
            let mutable dispatched = frame
            let mutable handedOff = false

            try
                let! reply =
                    invoke
                        frame
                        {
                            Sending =
                                fun prepared ->
                                    dispatched <- prepared
                                    delivery.Prepare prepared
                                    delivery.BeforeDispatch prepared
                                    handedOff <- true
                            Approving =
                                if approving then
                                    Some(fun prepared ->
                                        dispatched <- prepared
                                        delivery.AwaitApproval prepared)
                                else
                                    None
                        }
                        consent
                        stopped

                return dispatched, CliReply.forAttempt dispatched reply.Frame.Delivery reply
            with :? OperationCanceledException when not handedOff ->
                return
                    dispatched,
                    CliReply.prepareLocal
                        dispatched
                        PreparationStep.Authentication
                        CliFailure.Cancelled
        }

    let exchangePrepared frame consent stopped = exchangeAs true frame consent stopped

    let exchange approving frame consent stopped =
        task { let! _, reply = exchangeAs approving frame consent stopped in return reply }

    let interpret approving frame stopped =
        match frame with
        | InputFrame.EndOfInput -> None
        | InputFrame.TooLarge ->
            Some(CliReply.local (CliFailure.InvalidFrame InvalidFrameReason.TooLarge))
        | InputFrame.Bytes bytes ->
            match Frames.admitWithReason bytes with
            | Error reason -> Some(CliReply.local (CliFailure.InvalidFrame reason))
            | Ok frame ->
                Some(
                    exchange approving frame None stopped
                    |> fun value -> value.GetAwaiter().GetResult()
                )

    new
        (
            input: Stream,
            output: Stream,
            errors: Stream,
            language: string,
            render: CliReply -> byte array
        ) =
        new RemoteFrameProcessor(
            {
                Input = input
                Output = output
                Errors = errors
            },
            language,
            render,
            RemoteTransport.create RemoteConfiguration.load
        )

    new(input: Stream, output: Stream, errors: Stream, language: string) =
        new RemoteFrameProcessor(
            input,
            output,
            errors,
            language,
            (fun (reply: CliReply) -> reply.Bytes)
        )

    static member internal ForStructured(streams, language, render, preferences) =
        new RemoteFrameProcessor(
            streams,
            language,
            render,
            RemoteTransport.create (fun () -> RemoteConfiguration.loadWithPreferences preferences)
        )

    static member internal ForShell(streams, configuration) =
        new RemoteFrameProcessor(
            streams,
            "en",
            (fun (reply: CliReply) -> reply.Bytes),
            RemoteTransport.create (fun () -> Ok configuration)
        )

    static member internal ForTest(input, output, errors, invoke, discard, ?download) =
        new RemoteFrameProcessor(
            {
                Input = input
                Output = output
                Errors = errors
            },
            "en",
            (fun (reply: CliReply) -> reply.Bytes),
            {
                Invoke =
                    fun frame progress consent token ->
                        match consent with
                        | None -> invoke frame (fun () -> progress.Sending frame) token
                        | Some _ ->
                            Task.FromResult(
                                CliReply.local CliFailure.Internal
                                |> CliReply.forAttempt frame DeliveryState.NotSent
                            )
                Download =
                    defaultArg download (fun _ _ ->
                        Task.FromResult(Error(AttachmentDownloadFailure.Local CliFailure.Internal)))
                Export =
                    fun _ _ _ _ _ ->
                        Task.FromResult(Error(ExportDownloadFailure.Local CliFailure.Internal))
                Discard = discard
                Owned =
                    { new IDisposable with
                        member _.Dispose() = ()
                    }
            }
        )

    static member internal ForAuthenticatedTest
        (streams, access: AuthenticatedFrameAccess, token: AccessToken)
        =
        new RemoteFrameProcessor(
            streams,
            "en",
            (fun (reply: CliReply) -> reply.Bytes),
            {
                Invoke = FrameInvocation.invoke access token
                Download = FrameInvocation.download access token
                Export = FrameInvocation.export access token
                Discard = access.Discard
                Owned =
                    { new IDisposable with
                        member _.Dispose() = ()
                    }
            }
        )

    member internal _.BeginCommand(language) = delivery.BeginCommand(language)
    member internal _.DiscardAuthentication(cancelled) = transport.Discard cancelled

    /// Multi-step CLI flows share authentication and the same frozen-delivery state.
    member internal _.Exchange(frame, stopped) =
        delivery.BeginFrame()
        exchange true frame None stopped

    member internal _.ExchangePrepared(frame, stopped) =
        delivery.BeginFrame()
        exchangePrepared frame None stopped

    member internal _.Download(selection, cancelled) = transport.Download selection cancelled

    member internal _.Export(frame, selection, window, publish, cancelled) =
        transport.Export frame selection window publish cancelled

    member internal _.Deliver(text, renderReply, reply) =
        delivery.WriteWith(text, renderReply, reply)

    member internal _.TextFailures(renderer) = delivery.TextFailures renderer
    member internal _.Failure(error) = delivery.Failure error

    member internal _.Confirm(readLine, ask) = delivery.Confirm(readLine, ask)
    member internal _.ConfirmWith(readLine, ask) = delivery.ConfirmWith(readLine, ask)
    member internal _.TryInterruptConfirmation() = delivery.TryInterruptConfirmation()
    member _.Interrupt() = delivery.Interrupt()

    member _.Call(stopped) =
        try
            delivery.BeginFrame()

            match interpret true (FrameReader.readDocument input) stopped with
            | None -> ExitCode.value ExitCode.Success
            | Some reply ->
                delivery.Write reply

                reply.ExitCode
        with error ->
            delivery.Failure error

    member _.Session(stopped: CancellationToken) =
        let aggregate prior current =
            match prior, current with
            | ExitCode.OutcomeUnknown, _
            | _, ExitCode.OutcomeUnknown -> ExitCode.OutcomeUnknown
            | ExitCode.Configuration, _
            | _, ExitCode.Configuration -> ExitCode.Configuration
            | ExitCode.Usage, _
            | _, ExitCode.Usage -> ExitCode.Usage
            | ExitCode.Failed, _
            | _, ExitCode.Failed -> ExitCode.Failed
            | ExitCode.Rejected, _
            | _, ExitCode.Rejected -> ExitCode.Rejected
            | ExitCode.Success, ExitCode.Success -> ExitCode.Success
            | _ -> invalidOp "Terminal outcomes cannot be aggregated."

        try
            let mutable running = true
            let mutable completed = ExitCode.Success
            let mutable terminal = None

            while running && not stopped.IsCancellationRequested do
                delivery.BeginFrame()
                let incoming = FrameReader.readLine input

                match interpret false incoming stopped with
                | None -> running <- false
                | Some reply ->
                    delivery.Write reply

                    // A repeated request has its receipt and needs none, so the refusal decides.
                    if RemoteServiceCall.approvalRequired reply then
                        delivery.ApprovalOutsideBatch()

                    let verdict = Frames.verdict reply.Frame

                    match verdict with
                    | ExitCode.Cancelled
                    | ExitCode.InternalError ->
                        terminal <- Some verdict
                        running <- false
                    | ExitCode.OutcomeUnknown when Frames.mayChange reply.Frame ->
                        terminal <- Some verdict
                        running <- false
                    | outcome ->
                        completed <- aggregate completed outcome
                        running <- incoming <> InputFrame.TooLarge

            match terminal with
            | Some verdict -> ExitCode.value verdict
            | None when stopped.IsCancellationRequested -> delivery.Interrupt()
            | None -> ExitCode.value completed
        with error ->
            delivery.Failure error

    interface IDisposable with
        member _.Dispose() = transport.Owned.Dispose()
