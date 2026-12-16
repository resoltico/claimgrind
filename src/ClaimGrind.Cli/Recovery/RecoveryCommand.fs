namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open System
open System.Threading
open System.Text
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

[<NoEquality; NoComparison>]
type internal RecoveryCommandResult =
    {
        Bytes: byte array
        ExitCode: int
        MayChange: bool
    }

/// Checks identity-only journal entries until the service gives a final answer.
module internal RecoveryCommand =
    let private reply (options: RecoveryInvocation) mayChange (value: CliReply) =
        {
            Bytes =
                if options.Text then
                    ReplyText.bytes options.Rendering value.Frame
                else
                    Array.append value.Bytes [| byte '\n' |]
            ExitCode = value.ExitCode
            MayChange = mayChange
        }

    let private failure options reason =
        reply options false (CliReply.local reason)

    let private listing (options: RecoveryInvocation) (listing: RecoveryListing) =
        let bytes =
            if not options.Text then
                Array.append (Codec.encode CliSchemas.recoveryList listing) [| byte '\n' |]
            else
                let rows =
                    match listing.Records with
                    | [] -> [ MessageCatalogs.renderCli options.Language CliMessage.RecoveryEmpty ]
                    | records ->
                        records
                        |> List.map (fun (record: RecoveryIdentity) ->
                            MessageCatalogs.renderCli
                                options.Language
                                (CliMessage.RecoveryAttempt(
                                    record.AttemptId.ToString("D"),
                                    TerminalText.data (
                                        TaskDeclarations.find record.Task
                                        |> Option.bind _.Subject
                                        |> Option.map ActSubject.token
                                        |> Option.defaultValue "?"
                                    ),
                                    TerminalText.data record.Task,
                                    record.OperationId.ToString("D")
                                )))

                let rows =
                    if listing.Damaged = 0 then
                        rows
                    else
                        rows
                        @ [
                            MessageCatalogs.renderCli
                                options.Language
                                (CliMessage.Failure CliFailure.RecoveryUnavailable)
                        ]

                Encoding.UTF8.GetBytes(String.concat "\n" rows + "\n")

        {
            Bytes = bytes
            ExitCode = 0
            MayChange = false
        }

    let private directory () =
        RecoveryJournal.location (fun name ->
            Environment.GetEnvironmentVariable name |> Option.ofObj)

    let private perform
        (access: RemoteAccessSession)
        (token: AccessToken)
        (options: RecoveryInvocation)
        attempt
        (console: InteractiveConsole)
        (cancelled: CancellationToken)
        =
        task {
            let target: RemoteServiceCall.Access =
                {
                    Service = access.Configuration.Service
                    InstallationId = None
                    Authorization = token.Authorization
                }

            match! RemoteServiceCall.context access.Client target cancelled with
            | Error failureReply -> return reply options false failureReply
            | Ok context ->
                let scope: RecoveryScope =
                    {
                        ServiceOrigin = target.Service.GetLeftPart(UriPartial.Authority)
                        InstallationId = context.InstallationId
                        ActorId = ActorId.value context.ActorId
                    }

                match directory () with
                | Error problem -> return failure options problem
                | Ok directory ->
                    match RecoveryJournal.find directory scope attempt with
                    | Error() -> return failure options CliFailure.RecoveryUnavailable
                    | Ok None ->
                        return failure options (CliFailure.InvalidFrame InvalidFrameReason.Schema)
                    | Ok(Some record) ->
                        let frame =
                            Frames.create
                                Api.operationGet
                                {
                                    OperationLookup.OperationId = record.OperationId
                                }

                        match frame with
                        | Error _ ->
                            return
                                failure options (CliFailure.InvalidFrame InvalidFrameReason.Schema)
                        | Ok frame ->
                            let frame =
                                if options.Text then
                                    Frames.withRepresentation Representation.Human frame
                                else
                                    frame

                            let mutable completed = None

                            while completed.IsNone do
                                let! response =
                                    RemoteServiceCall.send
                                        access.Client
                                        { target with
                                            InstallationId = Some context.InstallationId
                                        }
                                        frame
                                        (fun () ->
                                            cancelled.ThrowIfCancellationRequested()

                                            if not (access.IsCurrent token) then
                                                raise (OperationCanceledException()))
                                        cancelled

                                let outcome =
                                    match response.Frame.Result with
                                    | FrameResult.Reply value ->
                                        Some(
                                            (ChangeConsequence.reply value.Class |> fst).Settlement
                                        )
                                    | _ -> None

                                match outcome with
                                | Some OperationSettlement.Pending when
                                    console.IsInteractive
                                    && access.Configuration.Mode = RemoteClientMode.Interactive
                                    ->
                                    console.Write (reply options false response).Bytes
                                    do! System.Threading.Tasks.Task.Delay(1000, cancelled)
                                | Some settlement when OperationSettlement.isFinal settlement ->
                                    if access.IsCurrent token then
                                        match RecoveryJournal.remove directory record with
                                        | Ok() -> ()
                                        | Error() ->
                                            MessageCatalogs.renderCli
                                                options.Language
                                                CliMessage.RecoveryCleanupUnavailable
                                            |> fun text -> Encoding.UTF8.GetBytes(text + "\n")
                                            |> console.Write

                                    completed <- Some response
                                | _ -> completed <- Some response

                            let response = completed |> Option.get
                            return reply options false response
        }

    let run (options: RecoveryInvocation) console cancelled =
        task {
            try
                match options.Action with
                | RecoveryAction.List ->
                    match directory () with
                    | Error reason -> return failure options reason
                    | Ok directory ->
                        match RecoveryJournal.list directory None with
                        | Ok records -> return listing options records
                        | Error() -> return failure options CliFailure.RecoveryUnavailable
                | RecoveryAction.Attempt(RecoveryAttemptAction.Check, attempt) ->
                    match RemoteConfiguration.load () with
                    | Error reason -> return failure options reason
                    | Ok configuration ->
                        match RemoteAccessSession.Open configuration with
                        | Error reason -> return failure options reason
                        | Ok access ->
                            use access = access

                            match! access.Token cancelled with
                            | Error AccessFailure.OidcMetadataUnavailable ->
                                return failure options CliFailure.IdentityProviderUnavailable
                            | Error _ -> return failure options CliFailure.AuthenticationFailed
                            | Ok token ->
                                return! perform access token options attempt console cancelled
            with :? OperationCanceledException ->
                return failure options CliFailure.Cancelled
        }
