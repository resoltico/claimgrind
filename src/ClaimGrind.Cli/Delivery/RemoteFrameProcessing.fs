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

type private RemoteSessionHolder(load: unit -> Result<RemoteConfiguration, ClientFailure>) =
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
        IsCurrent: AccessToken -> bool
        Clock: TimeProvider
        JournalDirectory: unit -> Result<string, ClientFailure>
    }

module private FrameInvocation =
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

    let rec prepared
        transferClient
        (access: AuthenticatedFrameAccess)
        (token: AccessToken)
        frame
        beforeSend
        consent
        cancelled
        =
        task {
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
                                ClientFailure.Cancelled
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
                            return!
                                handoff
                                    transferClient
                                    access
                                    token
                                    target
                                    context
                                    bound
                                    beforeSend
                                    cancelled

        }

    and private handoff
        transferClient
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
                    CliReply.local ClientFailure.Cancelled
                    |> CliReply.forAttempt frame DeliveryState.NotSent
            else
                match
                    directory
                    |> Result.bind (fun directory ->
                        RecoveryJournal.save directory identity
                        |> Result.map (fun () -> directory)
                        |> Result.mapError (fun () -> ClientFailure.RecoveryUnavailable))
                with
                | Error problem ->
                    return CliReply.prepareLocal frame PreparationStep.Recovery problem
                | Ok _ when not (current ()) ->
                    return
                        CliReply.local ClientFailure.Cancelled
                        |> CliReply.forAttempt frame DeliveryState.NotSent
                | Ok directory ->
                    let client =
                        if (Frames.upload frame).IsSome then
                            transferClient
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

    let private authenticated
        (holder: RemoteSessionHolder)
        (cancelled: CancellationToken)
        reject
        run
        =
        task {
            if cancelled.IsCancellationRequested then
                return reject ClientFailure.Cancelled
            elif not CliIdentity.supportsRemote then
                return
                    reject (
                        ClientFailure.ConfigurationIssue(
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
                        return reject ClientFailure.Cancelled
                    | Error AccessFailure.OidcCredentialUnavailable ->
                        return
                            reject (
                                ClientFailure.ConfigurationIssue(
                                    CliSetting.SecretFile,
                                    ConfigurationIssue.PrivateInputRefused
                                )
                            )
                    | Error AccessFailure.OidcInteractionTimeout ->
                        return reject ClientFailure.AuthenticationTimeout
                    | Error AccessFailure.OidcIssuerMismatch ->
                        return
                            reject (
                                ClientFailure.ConfigurationIssue(
                                    CliSetting.Issuer,
                                    ConfigurationIssue.IssuerExactMatch
                                )
                            )
                    | Error AccessFailure.OidcMetadataUnavailable ->
                        return reject ClientFailure.IdentityProviderUnavailable
                    | Error _ -> return reject ClientFailure.Authentication
                    | Ok token -> return! run access token
        }

    let invoke holder frame beforeSend consent cancelled =
        authenticated
            holder
            cancelled
            (CliReply.prepareLocal frame PreparationStep.Authentication)
            (fun access token ->
                let transport =
                    {
                        Configuration = access.Configuration
                        Client = access.Client
                        IsCurrent = access.IsCurrent
                        Clock = TimeProvider.System
                        JournalDirectory =
                            fun () ->
                                RecoveryJournal.location (fun name ->
                                    Environment.GetEnvironmentVariable name |> Option.ofObj)
                    }

                task {
                    let! reply =
                        prepared
                            access.TransferClient
                            transport
                            token
                            frame
                            beforeSend
                            consent
                            cancelled

                    if access.IsCurrent token then
                        let! renew =
                            task {
                                if RemoteServiceCall.signInRequired reply then
                                    return true
                                else
                                    match reply.Frame.Result with
                                    | FrameResult.Reply value when value.Class = ReplyKind.Rejected ->
                                        let target: RemoteServiceCall.Access =
                                            {
                                                Service = access.Configuration.Service
                                                InstallationId = None
                                                Authorization = token.Authorization
                                            }

                                        match!
                                            RemoteServiceCall.context
                                                access.Client
                                                target
                                                cancelled
                                        with
                                        | Error status ->
                                            return RemoteServiceCall.signInRequired status
                                        | Ok _ -> return false
                                    | _ -> return false
                            }

                        if renew && access.IsCurrent token then
                            do! access.DiscardTokens cancelled

                    return reply
                })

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
                            CaseReference.identity selected = CaseReference.identity page.Reference)

                if not caseMatches then
                    Error(AttachmentDownloadFailure.Local ClientFailure.InvalidResponse)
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
            | _ -> Error(AttachmentDownloadFailure.Local ClientFailure.InvalidResponse)
        | _ -> Error(AttachmentDownloadFailure.Access listed)

    let download holder (selection: AttachmentReadRequest) (cancelled: CancellationToken) =
        let local = AttachmentDownloadFailure.Local >> Error

        authenticated holder cancelled local (fun access token ->
            task {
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
                    if current () && RemoteServiceCall.signInRequired reply then
                        do! access.DiscardTokens cancelled

                    return Error(AttachmentDownloadFailure.Access reply)
                | Ok _ when not (current ()) -> return local ClientFailure.Cancelled
                | Ok context ->
                    let bound =
                        { target with
                            InstallationId = Some context.InstallationId
                        }

                    match Frames.create Api.caseAttachments { Target = selection.Target } with
                    | Error _ -> return local ClientFailure.InvalidFrame
                    | Ok request ->
                        let! listed =
                            RemoteServiceCall.send access.Client bound request ignore cancelled

                        if not (current ()) then
                            return local ClientFailure.Cancelled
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

                                return if current () then result else local ClientFailure.Cancelled
            })

    let export
        holder
        frame
        selection
        (window: ExportPageWindow option)
        publish
        (cancelled: CancellationToken)
        =
        let local = ExportDownloadFailure.Local >> Error

        authenticated holder cancelled local (fun access token ->
            task {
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
                    if current () && RemoteServiceCall.signInRequired reply then
                        do! access.DiscardTokens cancelled

                    return
                        Error(
                            ExportDownloadFailure.Service(
                                CliReply.prepareFrom frame PreparationStep.Context reply
                            )
                        )
                | Ok _ when not (current ()) -> return local ClientFailure.Cancelled
                | Ok context when
                    Frames.installationId frame |> Option.exists ((<>) context.InstallationId)
                    ->
                    return local ClientFailure.InstallationMismatch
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
                            result <- local ClientFailure.Cancelled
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
                                result <- local ClientFailure.InvalidResponse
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
                -> (Invocation -> unit)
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
            Invoke = FrameInvocation.invoke holder
            Download = FrameInvocation.download holder
            Export = FrameInvocation.export holder
            Discard = holder.Discard
            Owned = holder
        }

type RemoteFrameProcessor
    private (streams: RemoteStreams, language, render, transport: RemoteTransport) =
    let input = streams.Input

    let delivery =
        ClaimGrind.Cli.FrameDelivery(streams.Output, streams.Errors, language, render)

    let invoke = transport.Invoke

    let exchangePrepared frame consent stopped =
        delivery.Prepare frame

        task {
            let mutable dispatched = frame
            let mutable handedOff = false

            try
                let! reply =
                    invoke
                        frame
                        (fun prepared ->
                            dispatched <- prepared
                            delivery.Prepare prepared
                            delivery.BeforeDispatch prepared
                            handedOff <- true)
                        consent
                        stopped

                return dispatched, CliReply.forAttempt dispatched reply.Frame.Delivery reply
            with :? OperationCanceledException when not handedOff ->
                return
                    dispatched,
                    CliReply.prepareLocal
                        dispatched
                        PreparationStep.Authentication
                        ClientFailure.Cancelled
        }

    let exchange frame consent stopped =
        task { let! _, reply = exchangePrepared frame consent stopped in return reply }

    let interpret frame stopped =
        match frame with
        | InputFrame.EndOfInput -> None
        | InputFrame.TooLarge ->
            Some(CliReply.protocol (CliFailure.InvalidFrame InvalidFrameReason.TooLarge))
        | InputFrame.Bytes bytes ->
            match Frames.admitWithReason bytes with
            | Error reason -> Some(CliReply.protocol (CliFailure.InvalidFrame reason))
            | Ok frame ->
                Some(exchange frame None stopped |> fun value -> value.GetAwaiter().GetResult())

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
                    fun frame beforeSend consent token ->
                        match consent with
                        | None -> invoke frame (fun () -> beforeSend frame) token
                        | Some _ ->
                            Task.FromResult(
                                CliReply.local ClientFailure.Unexpected
                                |> CliReply.forAttempt frame DeliveryState.NotSent
                            )
                Download =
                    defaultArg download (fun _ _ ->
                        Task.FromResult(
                            Error(AttachmentDownloadFailure.Local ClientFailure.Unexpected)
                        ))
                Export =
                    fun _ _ _ _ _ ->
                        Task.FromResult(Error(ExportDownloadFailure.Local ClientFailure.Unexpected))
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
                Invoke =
                    fun frame beforeSend consent cancelled ->
                        FrameInvocation.prepared
                            access.Client
                            access
                            token
                            frame
                            beforeSend
                            consent
                            cancelled
                Download =
                    fun _ _ ->
                        Task.FromResult(
                            Error(AttachmentDownloadFailure.Local ClientFailure.Unexpected)
                        )
                Export =
                    fun _ _ _ _ _ ->
                        Task.FromResult(Error(ExportDownloadFailure.Local ClientFailure.Unexpected))
                Discard = fun _ -> Task.FromResult()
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
        exchange frame None stopped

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

            match interpret (FrameReader.readDocument input) stopped with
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

                match interpret incoming stopped with
                | None -> running <- false
                | Some reply ->
                    delivery.Write reply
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
