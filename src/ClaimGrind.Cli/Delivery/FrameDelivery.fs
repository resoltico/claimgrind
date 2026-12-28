namespace ClaimGrind.Cli

open ClaimGrind.CommandLine
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.IO
open System.Threading.Tasks

/// What the current reply said about a change, and whether its reader has all of it.
[<RequireQualifiedAccess>]
type private RecordedChange =
    | None
    | Undelivered of operation: Guid
    | Reported of exitCode: int

/// The current request stays frozen until its complete reply is flushed.
type FrameDelivery(output: Stream, errors: Stream, language: string, render: CliReply -> byte array)
    =
    let gate = obj ()
    let mutable currentLanguage = language
    let mutable textFailure = None
    let mutable interrupted = false
    let mutable potentiallyChanged = false
    let mutable recorded = RecordedChange.None
    let mutable dispatched = false
    let mutable pending: Invocation option = None
    let mutable confirmation: TaskCompletionSource<string option> option = None

    let advance action =
        lock gate (fun () ->
            if interrupted then
                raise (OperationCanceledException())
            else
                action ())

    let retryFrame () =
        lock gate (fun () ->
            match pending with
            | None -> ()
            | Some frame when Api.terminatesSessions (Frames.endpoint frame) ->
                let message =
                    MessageCatalogs.renderCli currentLanguage CliMessage.OperationalUnresolved

                errors.Write(System.Text.Encoding.UTF8.GetBytes(message + "\n"))

                if (Frames.installationId frame).IsSome then
                    let bytes = Frames.terminationRecovery frame |> Frames.encodeInvocation
                    errors.Write bytes
                    errors.WriteByte(byte '\n')
            | Some frame when Api.effect (Frames.endpoint frame) = EndpointEffect.OperationalWrite ->
                let message =
                    MessageCatalogs.renderCli currentLanguage CliMessage.OperationalUnresolved

                errors.Write(System.Text.Encoding.UTF8.GetBytes(message + "\n"))
            | Some frame ->
                let status =
                    CommandGrammar.commandText (QueryTaskId.key QueryTaskId.OperationGet)
                    + " "
                    + (Frames.operationId frame
                       |> Option.map string
                       |> Option.defaultValue "OPERATION_ID")

                match Frames.upload frame with
                | Some _ ->
                    let message =
                        MessageCatalogs.renderCli
                            currentLanguage
                            (CliMessage.AttachmentUnresolved status)

                    errors.Write(System.Text.Encoding.UTF8.GetBytes(message + "\n"))
                | None ->
                    let message =
                        MessageCatalogs.renderCli
                            currentLanguage
                            (CliMessage.UnresolvedDelivery(
                                CliIdentity.programName + " call",
                                status
                            ))

                    errors.Write(System.Text.Encoding.UTF8.GetBytes(message + "\n"))
                    errors.Write(Frames.encodeInvocation frame)
                    errors.WriteByte(byte '\n')

                errors.Flush())

    /// The reply confirmed a change and did not reach its reader whole, so stderr names the change.
    let reportRecorded (operation: Guid) =
        let code = CliFailure.exitCode CliFailure.OutputFailed |> ExitCode.value
        recorded <- RecordedChange.Reported code

        try
            let message =
                MessageCatalogs.render
                    currentLanguage
                    "notice.accepted"
                    (Map.ofList [ "operationId", operation.ToString "D" ])

            errors.Write(System.Text.Encoding.UTF8.GetBytes(message + "\n"))
            errors.Flush()
        with _ ->
            ()

        code

    let writeWith text (renderReply: CliReply -> byte array) (reply: CliReply) =
        let destination =
            if text && reply.ExitCode <> ExitCode.value ExitCode.Success then
                errors
            else
                output

        let consequence = Frames.changeConsequence reply.Frame
        let uncertainChange = consequence.MayHaveRecorded && Frames.mayChange reply.Frame

        advance (fun () ->
            if reply.Frame.Delivery = DeliveryState.Delivered && not uncertainChange then
                potentiallyChanged <- false

            recorded <-
                match reply.Frame.OperationId with
                | Some operation when
                    consequence.Settlement = OperationSettlement.Recorded
                    && Frames.isLedgerExecution reply.Frame
                    ->
                    RecordedChange.Undelivered operation
                | _ -> RecordedChange.None)

        CliDiscovery.withOutput (fun () ->
            destination.Write(renderReply reply)
            destination.WriteByte(byte '\n')
            destination.Flush())

        lock gate (fun () ->
            potentiallyChanged <- uncertainChange

            match recorded with
            | RecordedChange.Undelivered _ -> recorded <- RecordedChange.Reported reply.ExitCode
            | RecordedChange.None
            | RecordedChange.Reported _ -> ()

            if uncertainChange && consequence.CanResendExact then
                retryFrame ()

            if pending |> Option.exists (Frames.upload >> Option.isSome) then
                pending <- None)

        reply.AfterPublication |> Option.iter (fun complete -> complete ())

    new(output, errors, language) =
        new FrameDelivery(output, errors, language, (fun reply -> reply.Bytes))

    /// The shell calls this only after the preceding command has fully stopped.
    member internal _.BeginCommand(language) =
        lock gate (fun () ->
            interrupted <- false
            potentiallyChanged <- false
            recorded <- RecordedChange.None
            dispatched <- false
            pending <- None
            confirmation <- None
            currentLanguage <- language
            textFailure <- None)

    member internal _.TextFailures(renderer: CliReply -> byte array) =
        lock gate (fun () -> textFailure <- Some renderer)

    member _.BeginFrame() =
        advance (fun () ->
            potentiallyChanged <- false
            recorded <- RecordedChange.None
            dispatched <- false
            pending <- None
            confirmation <- None)

    member _.Prepare frame =
        advance (fun () ->
            pending <- Some frame
            potentiallyChanged <- false)

    member _.BeforeDispatch frame =
        advance (fun () ->
            if Frames.reportsIdentity frame && not dispatched then
                Frames.operationId frame
                |> Option.iter (fun operation ->
                    let bytes =
                        System.Text.Encoding.UTF8.GetBytes(
                            "operation-id " + operation.ToString("D") + "\n"
                        )

                    errors.Write bytes
                    errors.Flush())

            potentiallyChanged <- Api.effect (Frames.endpoint frame) <> EndpointEffect.Read
            dispatched <- true
            pending <- Some frame)

    /// Nothing of this request was sent yet, so an interruption has nothing to recover.
    member _.AwaitApproval frame =
        advance (fun () ->
            let message =
                MessageCatalogs.renderCli
                    currentLanguage
                    (Frames.requestIdentity frame
                     |> TerminalText.data
                     |> if Frames.readRequiresApproval frame then
                            CliMessage.ReadApprovalSignIn
                        else
                            CliMessage.ApprovalSignIn)

            errors.Write(System.Text.Encoding.UTF8.GetBytes(message + "\n"))
            errors.Flush())

    member _.ApprovalOutsideBatch() =
        advance (fun () ->
            let message =
                MessageCatalogs.renderCli
                    currentLanguage
                    (CliMessage.ApprovalOutsideBatch(CliIdentity.programName + " call"))

            errors.Write(System.Text.Encoding.UTF8.GetBytes(message + "\n"))
            errors.Flush())

    member internal _.ConfirmWith
        (readLine: Task<string option> -> string option, ask: (unit -> string option) -> bool)
        =
        let cancelled =
            TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)

        advance (fun () ->
            if potentiallyChanged then
                invalidOp "Confirmation cannot replace unresolved delivery."

            confirmation <- Some cancelled)

        let approved = ask (fun () -> readLine cancelled.Task)

        lock gate (fun () ->
            if approved && not cancelled.Task.IsCompleted then
                confirmation <- None
                true
            else
                // Keep ownership through the decline's output flush, including repeated signals.
                false)

    member internal this.Confirm(readLine: unit -> string option, ask) =
        this.ConfirmWith(
            (fun cancelled ->
                if cancelled.IsCompleted then
                    None
                else
                    // The standalone console read may remain blocked until the process exits.
                    let input = Task.Run<string option>(Func<string option>(readLine))
                    let completed = Task.WhenAny(input, cancelled).GetAwaiter().GetResult()
                    completed.GetAwaiter().GetResult()),
            ask
        )

    member internal _.TryInterruptConfirmation() =
        lock gate (fun () ->
            confirmation |> Option.map (fun cancelled -> cancelled.TrySetResult None))

    member _.Write(reply: CliReply) = writeWith false render reply
    member internal _.WriteWith(text, renderReply, reply) = writeWith text renderReply reply

    member _.Interrupt() =
        lock gate (fun () ->
            interrupted <- true

            if potentiallyChanged then
                try
                    retryFrame ()
                with _ ->
                    ()

                ExitCode.value ExitCode.OutcomeUnknown
            else
                match recorded with
                | RecordedChange.Undelivered operation -> reportRecorded operation
                | RecordedChange.Reported code -> code
                | RecordedChange.None -> ExitCode.value ExitCode.Cancelled)

    member _.Failure(error: exn) =
        let uncertain, sent, frame =
            lock gate (fun () -> potentiallyChanged, dispatched, pending)

        match error with
        | CliDiscovery.OutputFailed _ when uncertain ->
            // A partial frame cannot be repaired by appending to the failed sink.
            try
                retryFrame ()
            with _ ->
                ()

            ExitCode.value ExitCode.OutcomeUnknown
        | CliDiscovery.OutputFailed _ ->
            lock gate (fun () ->
                match recorded with
                | RecordedChange.Undelivered operation -> reportRecorded operation
                | RecordedChange.Reported _
                | RecordedChange.None ->
                    CliFailure.exitCode CliFailure.OutputFailed |> ExitCode.value)
        | _ ->
            let reply =
                if uncertain then
                    CliReply.unknown (CliReply.local CliFailure.ServiceUnavailable)
                elif error :? OperationCanceledException then
                    CliReply.local CliFailure.Cancelled
                else
                    CliReply.local CliFailure.Internal

            let reply =
                match frame with
                | Some frame ->
                    CliReply.forAttempt
                        frame
                        (if sent then
                             DeliveryState.Uncertain
                         else
                             DeliveryState.NotSent)
                        reply
                | None -> reply

            try
                lock gate (fun () ->
                    let destination, bytes =
                        match textFailure with
                        | Some renderer -> errors, renderer reply
                        | None -> output, reply.Bytes

                    destination.Write bytes
                    destination.WriteByte(byte '\n')
                    destination.Flush()

                    if uncertain then
                        retryFrame ()

                    errors.Flush())
            with _ ->
                ()

            reply.ExitCode
