namespace ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

module HumanReviewDocument =
    let private describe
        task
        operationId
        principal
        identity
        binding
        seeds
        (review: OperationReview)
        =
        let consequence = TaskConsequences.ofTask task

        let confirmation =
            match principal, review.Target with
            | Some principal, _ ->
                (PrincipalKey.toInput principal).Subject |> ConfirmationTarget.principal
            | None, _ when consequence <> Consequence.Irreversible ->
                ConfirmationTarget.Acknowledgement
            | None, ReviewTarget.Case(_, reference) -> ConfirmationTarget.CaseReference reference
            | None, (ReviewTarget.Opening | ReviewTarget.Person _) ->
                ConfirmationTarget.Operation operationId

        let screen, presentation =
            ReviewDocumentParts.describe (Some operationId) identity seeds review

        let reviewedCase: CaseRef option =
            match review.Target with
            | ReviewTarget.Case(id, reference) ->
                Some
                    {
                        CaseId = id
                        CaseReference = reference
                    }
            | _ -> None

        let links =
            reviewedCase
            |> Option.map (_.CaseReference >> ReviewIdentity.caseLink)
            |> Option.toList

        let action = TaskAffordances.offered task (Some binding) seeds [] Map.empty

        {
            HumanReview.Document =
                HumanDocument.create
                    (DocumentSubject.Review(confirmation, consequence, reviewedCase))
                    screen
                    [ action ]
                    links
                    None
                    (ObservationBasis.Snapshot review.Context.Basis)
                    HumanDisclosure.Current
                    None
            Presentation = presentation
        }

    let private offeredSeeds (inputs: InputMap) =
        inputs.Values
        |> Map.toList
        |> List.collect (fun (input, value) ->
            match value with
            | InputValue.RelatedCase _ -> [] // Review shows the authorized peer in its change description.
            | InputValue.GrantScope GrantTarget.Installation ->
                [ input, InputValue.Text "INSTALLATION" ]
            | InputValue.GrantScope(GrantTarget.Case selected) ->
                [
                    input, InputValue.Text "CASE"
                    match selected with
                    | ValidatedCaseSelector.Id id ->
                        TaskInputId.CaseId, InputValue.Text(CaseId.format id)
                    | ValidatedCaseSelector.Reference reference ->
                        SubmissionDeclarations.caseReferenceInput,
                        InputValue.Text(CaseReference.format reference)
                ]
            | _ -> [ input, value ])
        |> Map.ofList

    let ofSubmission (submission: OperationSubmission) review =
        let principal = OperationSubmission.principalConfirmation submission

        if
            principal.IsNone
            && OperationSubmission.requiresPrincipalConfirmation submission.Task
        then
            invalidArg (nameof submission) "A reviewed admission must have an admitted principal."

        let identity =
            match review.Binding with
            | Binding.PeopleNew _ -> OperationSubmission.principalIdentity submission
            | _ -> principal

        describe
            submission.Task
            submission.OperationId
            principal
            identity
            review.Binding
            (submission.Operation
             |> Result.map (fun operation -> offeredSeeds operation.Inputs)
             |> Result.defaultWith (fun _ ->
                 invalidArg (nameof submission) "A reviewed submission has admitted inputs."))
            review

module HumanReceiptDocument =
    let ofCore (receipt: OperationReceipt) =
        let parent, disclosure, follow =
            match receipt.Subject with
            | ReceiptSubject.Case value ->
                let disclosure =
                    match value.Snapshot with
                    | SnapshotDisclosure.Disclosed _ -> HumanDisclosure.Current
                    | SnapshotDisclosure.Withheld -> HumanDisclosure.Withheld
                    | SnapshotDisclosure.Erased -> HumanDisclosure.Erased

                Some value.CaseId,
                disclosure,
                (match value.Snapshot with
                 | SnapshotDisclosure.Disclosed { State = LiveCase.Active fields } ->
                     fields.Status = CaseStatus.Opened
                 | _ -> false)
            | ReceiptSubject.Work value ->
                let disclosure =
                    match value.Snapshot with
                    | WorkDisclosure.Disclosed _ -> HumanDisclosure.Current
                    | WorkDisclosure.Withheld -> HumanDisclosure.Withheld
                    | WorkDisclosure.Erased -> HumanDisclosure.Erased

                Some value.CaseId, disclosure, true
            | ReceiptSubject.Party value ->
                let disclosure =
                    match value.Snapshot with
                    | PartyDisclosure.Disclosed _ -> HumanDisclosure.Current
                    | PartyDisclosure.Withheld -> HumanDisclosure.Withheld
                    | PartyDisclosure.Erased -> HumanDisclosure.Erased

                Some value.CaseId, disclosure, false
            | ReceiptSubject.Link value -> Some value.CaseId, HumanDisclosure.Current, false
            | ReceiptSubject.RecordedCase value ->
                Some value.CaseId, HumanDisclosure.Withheld, false
            | ReceiptSubject.Attachment value ->
                let disclosure =
                    match value.Snapshot with
                    | AttachmentDisclosure.Disclosed _ -> HumanDisclosure.Current
                    | AttachmentDisclosure.Withheld -> HumanDisclosure.Withheld
                    | AttachmentDisclosure.Erased -> HumanDisclosure.Erased

                Some value.CaseId, disclosure, false
            | ReceiptSubject.Note value ->
                let disclosure =
                    match value.Snapshot with
                    | NoteDisclosure.Disclosed _ -> HumanDisclosure.Current
                    | NoteDisclosure.Withheld -> HumanDisclosure.Withheld
                    | NoteDisclosure.Erased -> HumanDisclosure.Erased

                Some value.CaseId, disclosure, false
            | ReceiptSubject.Reminder value ->
                let versions =
                    match value.Effects with
                    | ReminderReceiptEffects.Single value -> [ value ]
                    | ReminderReceiptEffects.CompletedAndPlanned(a, b) -> [ a; b ]

                let disclosures =
                    versions
                    |> List.map (fun value ->
                        match value.Snapshot with
                        | ReminderDisclosure.Disclosed _ -> HumanDisclosure.Current
                        | ReminderDisclosure.Withheld -> HumanDisclosure.Withheld
                        | ReminderDisclosure.Erased -> HumanDisclosure.Erased)
                    |> List.distinct

                Some value.CaseId,
                (match disclosures with
                 | [ value ] -> value
                 | _ -> HumanDisclosure.Partial),
                true
            | ReceiptSubject.People value ->
                None,
                (match value.TargetActor with
                 | PeopleTargetDisclosure.Disclosed _ -> HumanDisclosure.Current
                 | PeopleTargetDisclosure.Withheld _ -> HumanDisclosure.Withheld),
                false

        let links =
            parent
            |> Option.map (fun id ->
                [
                    {
                        NamedLink.Relation = LinkRelation.OpenCase
                        LabelId = "field.caseReference.label"
                        Link = Link.caseById id
                    }
                    if follow then
                        {
                            NamedLink.Relation = LinkRelation.FollowUp
                            LabelId = "field.caseReference.label"
                            Link = Link.caseById id
                        }
                ])
            |> Option.defaultValue []

        HumanDocument.create
            (DocumentSubject.Receipt receipt.OperationId)
            (ReceiptScreen.view receipt)
            []
            links
            None
            (ObservationBasis.Snapshot receipt.Basis)
            disclosure
            None
        |> fun document ->
            match receipt.Subject with
            | ReceiptSubject.Attachment attachment ->
                HumanDocument.observeAttachments
                    attachment.CaseId
                    receipt.Position.Sequence
                    document
            | _ -> document

module HumanOperationReply =
    let classifyPreview (reply: HumanOperationReply<HumanPreviewResult>) =
        match reply.Outcome with
        | HumanPreviewResult.Reviewed _ -> ReplyKind.Reviewed
        | HumanPreviewResult.AlreadyAccepted _ -> ReplyKind.AlreadyAccepted
        | HumanPreviewResult.Rejected _ -> ReplyKind.Rejected
        | HumanPreviewResult.Failed _ -> ReplyKind.Failed

    let classifyExecute (reply: HumanOperationReply<HumanExecuteResult>) =
        match reply.Outcome with
        | HumanExecuteResult.Accepted _ -> ReplyKind.Accepted
        | HumanExecuteResult.AlreadyAccepted _ -> ReplyKind.AlreadyAccepted
        | HumanExecuteResult.Rejected _ -> ReplyKind.Rejected
        | HumanExecuteResult.Failed _ -> ReplyKind.Failed
        | HumanExecuteResult.ReceiptUnavailable -> ReplyKind.ReceiptUnavailable
        | HumanExecuteResult.OutcomeUnknown -> ReplyKind.OutcomeUnknown
        | HumanExecuteResult.CommittedUnanchored -> ReplyKind.CommittedUnanchored

    let classifyLookup (reply: HumanOperationReply<HumanLookupResult>) =
        match reply.Outcome with
        | HumanLookupResult.Accepted _ -> ReplyKind.Accepted
        | HumanLookupResult.Pending _ -> ReplyKind.Pending
        | HumanLookupResult.NotAccepted _ -> ReplyKind.NotAccepted
        | HumanLookupResult.Rejected _ -> ReplyKind.Rejected
        | HumanLookupResult.Failed _ -> ReplyKind.Failed

    let faultPreview (reply: HumanOperationReply<HumanPreviewResult>) =
        match reply.Outcome with
        | HumanPreviewResult.Failed value -> Some value
        | HumanPreviewResult.Reviewed _
        | HumanPreviewResult.AlreadyAccepted _
        | HumanPreviewResult.Rejected _ -> None

    let faultExecute (reply: HumanOperationReply<HumanExecuteResult>) =
        match reply.Outcome with
        | HumanExecuteResult.Failed value -> Some value
        | HumanExecuteResult.Accepted _
        | HumanExecuteResult.AlreadyAccepted _
        | HumanExecuteResult.Rejected _
        | HumanExecuteResult.ReceiptUnavailable
        | HumanExecuteResult.OutcomeUnknown
        | HumanExecuteResult.CommittedUnanchored -> None

    let faultLookup (reply: HumanOperationReply<HumanLookupResult>) =
        match reply.Outcome with
        | HumanLookupResult.Failed value -> Some value
        | HumanLookupResult.Accepted _
        | HumanLookupResult.Pending _
        | HumanLookupResult.NotAccepted _
        | HumanLookupResult.Rejected _ -> None
