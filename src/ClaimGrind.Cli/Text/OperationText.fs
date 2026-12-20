namespace ClaimGrind.Cli

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Application.Contracts

/// Human operation text renders supplied core documents and messages, never DATA results.
module internal OperationText =
    let reviewComplete language (review: HumanReview) =
        let templates = MessageCatalogs.templates language

        let message key arguments =
            Map.tryFind key templates
            |> Option.exists (fun template -> Template.arguments template = arguments)

        let plain key = message key Set.empty

        let value =
            function
            | PresentedValue.Absent key
            | PresentedValue.Message key -> plain key
            | _ -> true

        let regions = review.Document.Screen.Regions

        let renderable (region: Region) =
            (region.TitleId |> Option.forall plain)
            && (match region.Content with
                | RegionContent.Entries entries ->
                    (region.Role <> RegionRole.Identity || not entries.IsEmpty)
                    && (entries
                        |> List.forall (fun entry -> plain entry.LabelId && value entry.Value))
                | RegionContent.Notice notices ->
                    notices
                    |> List.forall (fun notice ->
                        message notice.MessageId (notice.Arguments |> Map.keys |> Set.ofSeq)
                        && (notice.Arguments |> Map.values |> Seq.forall value)
                        && (notice.Reason |> Option.forall value))
                | _ -> false)

        HumanReview.hasReviewedSubject review
        && HumanReview.hasRequiredContext review
        && (regions |> List.forall renderable)
        && plain "label.review.acknowledgement"
        && message "label.review.exactInstruction" (Set.singleton "target")
        && (review.Presentation.Changes
            |> List.forall (fun change ->
                plain change.LabelId
                && (change.GroupId |> Option.forall plain)
                && value change.Before
                && value change.After))
        && (review.Presentation.NotEntered |> List.forall plain)

    let receiptLinesWithDetails
        details
        (rendering: RenderingContext)
        alreadyRecorded
        (receipt: HumanDocument)
        =
        (if alreadyRecorded then
             [ ReplyTextFormat.label rendering "label.alreadyRecorded" ]
         else
             [])
        @ (let document =
            if details then
                receipt
            else
                let regions =
                    receipt.Screen.Regions
                    |> List.filter (fun region ->
                        region.Role <> RegionRole.ReceiptSnapshot
                        && region.Role <> RegionRole.Details)

                { receipt with
                    Screen = Screen.withRegions regions receipt.Screen
                }

           ViewText.renderDocument details rendering document)

    let receiptLines (rendering: RenderingContext) alreadyRecorded receipt =
        receiptLinesWithDetails false rendering alreadyRecorded receipt

    let private reviewLines details (rendering: RenderingContext) (review: HumanReview) =
        let present = TextDescriptorValue.render rendering
        let mutable group = None

        let changes =
            review.Presentation.Changes
            |> List.collect (fun change ->
                if change.Prominence = Prominence.Detail && not details then
                    []
                else
                    let heading =
                        if group = change.GroupId then
                            []
                        else
                            group <- change.GroupId
                            group |> Option.map (ReplyTextFormat.label rendering) |> Option.toList

                    let outcome =
                        match change.Mode with
                        | ReviewValueMode.Before -> present change.Before
                        | ReviewValueMode.After -> present change.After
                        | ReviewValueMode.Comparison ->
                            present change.Before + " → " + present change.After

                    heading @ [ ReplyTextFormat.line rendering change.LabelId outcome ])

        let screen roles =
            review.Document.Screen.Regions
            |> List.filter (fun region -> Set.contains region.Role roles)
            |> Screen.create

        let subject =
            screen (Set.ofList [ RegionRole.Identity; RegionRole.Notice; RegionRole.Facts ])

        let rest = screen (Set.singleton RegionRole.Details)

        let confirmation =
            match review.Document.Subject with
            | DocumentSubject.Review(target, _, _) ->
                match ConfirmationTarget.exactText target with
                | Some exact ->
                    let shown =
                        match target with
                        | ConfirmationTarget.Principal _ -> exact
                        | _ -> present (PresentedValue.Identifier exact)

                    MessageCatalogs.render
                        rendering.Language
                        "label.review.exactInstruction"
                        (Map.ofList [ "target", shown ])
                | None -> ReplyTextFormat.label rendering "label.review.acknowledgement"
            | _ -> invalidOp "A review requires a confirmation."

        let omitted =
            review.Presentation.NotEntered
            |> List.map (ReplyTextFormat.label rendering)
            |> function
                | [] -> []
                | fields ->
                    [
                        ReplyTextFormat.line
                            rendering
                            "label.notRecorded"
                            (ReplyTextFormat.list rendering fields)
                    ]

        ViewText.renderSelected details rendering subject
        @ changes
        @ omitted
        @ [ confirmation ]
        @ ViewText.renderDocument details rendering { review.Document with Screen = rest }
        @ (match review.Document.Basis with
           | ObservationBasis.Snapshot basis -> [ TextObservation.line rendering basis ]
           | ObservationBasis.Unavailable -> [])

    let previewLinesWithDetails
        details
        (rendering: RenderingContext)
        request
        (reply: RepresentationReply<HumanOperationReply<HumanPreviewResult>, PreviewReply>)
        =
        match reply with
        | RepresentationReply.Human value ->
            match value.Outcome with
            | HumanPreviewResult.Reviewed review when
                reviewComplete rendering.Language review
                && (request
                    |> Option.bind (Frames.value Api.operationPreview)
                    |> Option.forall (fun submission ->
                        HumanReview.matchesSubmission submission review))
                ->
                reviewLines details rendering review
            | HumanPreviewResult.Reviewed _ ->
                [ ReplyTextFormat.label rendering "notice.unknownDiagnostic" ]
            | HumanPreviewResult.AlreadyAccepted receipt ->
                receiptLinesWithDetails details rendering true receipt
            | HumanPreviewResult.Rejected rejection ->
                HumanText.rejection details rendering rejection
            | HumanPreviewResult.Failed fault -> HumanText.fault rendering fault
        | RepresentationReply.Data _ -> invalidOp "Human text requires a HUMAN response."

    let previewLines (rendering: RenderingContext) request reply =
        previewLinesWithDetails false rendering request reply

    let executeLinesForWithDetails
        details
        rendering
        _request
        (reply: RepresentationReply<HumanOperationReply<HumanExecuteResult>, ExecuteReply>)
        =
        match reply with
        | RepresentationReply.Human value ->
            match value.Outcome with
            | HumanExecuteResult.Accepted receipt ->
                receiptLinesWithDetails details rendering false receipt
            | HumanExecuteResult.AlreadyAccepted receipt ->
                receiptLinesWithDetails details rendering true receipt
            | HumanExecuteResult.Rejected rejection ->
                HumanText.rejection details rendering rejection
            | HumanExecuteResult.Failed fault -> HumanText.fault rendering fault
            | HumanExecuteResult.ReceiptUnavailable ->
                [
                    ReplyTextFormat.label rendering "notice.receiptUnavailable"
                    ReplyTextFormat.label rendering "field.operationId.label"
                    + " "
                    + value.OperationId.ToString("D")
                ]
            | HumanExecuteResult.OutcomeUnknown ->
                [
                    ReplyTextFormat.label rendering (CliMessages.key CliMessage.UncertainDelivery)
                ]
            | HumanExecuteResult.CommittedUnanchored ->
                [
                    ReplyTextFormat.label rendering "notice.committedUnanchored"
                    ReplyTextFormat.label rendering "field.operationId.label"
                    + " "
                    + value.OperationId.ToString("D")
                ]
        | RepresentationReply.Data _ -> invalidOp "Human text requires a HUMAN response."

    let executeLinesFor (rendering: RenderingContext) request reply =
        executeLinesForWithDetails false rendering request reply

    let executeLines (rendering: RenderingContext) reply = executeLinesFor rendering None reply

    let getLinesWithDetails
        details
        rendering
        (reply:
            RepresentationReply<
                HumanOperationReply<HumanLookupResult>,
                OperationReply<OperationLookupResult>
             >)
        =
        match reply with
        | RepresentationReply.Human value ->
            match value.Outcome with
            | HumanLookupResult.Accepted(receipt, _) ->
                receiptLinesWithDetails details rendering false receipt
            | HumanLookupResult.NotAccepted document
            | HumanLookupResult.Pending(_, document) ->
                ViewText.renderDocument details rendering document
            | HumanLookupResult.Rejected rejection ->
                HumanText.rejection details rendering rejection
            | HumanLookupResult.Failed fault -> HumanText.fault rendering fault
        | RepresentationReply.Data _ -> invalidOp "Human text requires a HUMAN response."

    let getLines (rendering: RenderingContext) reply =
        getLinesWithDetails false rendering reply
