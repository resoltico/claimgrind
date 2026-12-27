namespace ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts

module internal ReviewDocumentParts =
    let describe operationId principal inputs (review: OperationReview) =
        let described = ReviewScreen.operationReview inputs review

        let identityEntries =
            [
                ScreenEntries.value
                    "task"
                    "label.action"
                    Prominence.Primary
                    (PresentedValue.Message("task." + TaskId.token review.Task + ".label"))
                match principal, review.Target with
                | Some principal, _ ->
                    let kind, _, _ = PrincipalKey.parts principal

                    ScreenEntries.value
                        "principalKind"
                        "field.principal.kind.label"
                        Prominence.Primary
                        (ScreenEntries.code PrincipalKind.vocabulary kind)

                    yield! ScreenEntries.principalIdentity principal
                | None, ReviewTarget.Case(_, reference) ->
                    ScreenEntries.value
                        "reference"
                        "field.caseReference.label"
                        Prominence.Primary
                        (PresentedValue.Reference reference)
                | None, ReviewTarget.Opening ->
                    ScreenEntries.value
                        "reference"
                        "field.caseReference.label"
                        Prominence.Primary
                        (PresentedValue.Message "label.caseReferencePending")
                | None, ReviewTarget.Person actor ->
                    ScreenEntries.value
                        "target"
                        "label.targetAccount"
                        Prominence.Primary
                        (ScreenEntries.optional PresentedValue.Actor actor)
                match review.Binding with
                | Binding.Reminder(_, reminder, _) ->
                    let selected =
                        review.Changes
                        |> List.tryPick (fun part ->
                            match part.Description with
                            | PartDescription.Reminder description when
                                part.PartId = ReminderId.value reminder
                                ->
                                description.Plans.Before
                            | _ -> None)

                    match selected with
                    | Some plan ->
                        ScreenEntries.value
                            "reminderAction"
                            "field.reminderAction.label"
                            Prominence.Primary
                            (PresentedValue.Text(ReminderAction.format plan.Action))

                        ScreenEntries.value
                            "reminderDueDate"
                            "field.reminderDueDate.label"
                            Prominence.Secondary
                            (PresentedValue.Date plan.Due)
                    | None -> ()
                | _ -> ()


            ]

        let identity =
            [ ScreenEntries.entryRegion RegionRole.Identity None identityEntries ]

        let reviewed target revision =
            let input = TaskInputId.Target target

            ScreenEntries.value
                (TaskInputId.key input)
                (TaskInputPresentation.messageKey input "label")
                Prominence.Detail
                (PresentedValue.Identifier(Revision.format revision))

        let reviewedVersion =
            match review.Binding with
            | Binding.Case(_, revision) -> [ reviewed InputTarget.ExpectedRevision revision ]
            | Binding.CaseErase(_, revision, _) ->
                [ reviewed InputTarget.ExpectedRevision revision ]
            | Binding.Work(_, revision) -> [ reviewed InputTarget.ExpectedWorkRevision revision ]
            | Binding.Reminder(_, _, revision) ->
                [ reviewed InputTarget.ExpectedReminderRevision revision ]
            | Binding.Party(_, _, revision) ->
                [ reviewed InputTarget.ExpectedPartyRevision revision ]
            | Binding.People(_, revision) -> [ reviewed InputTarget.ExpectedRevision revision ]
            | Binding.CaseNew _
            | Binding.PaymentNew _
            | Binding.CasePayment _
            | Binding.PeopleNew _
            | Binding.ReminderNew _
            | Binding.PartyNew _
            | Binding.AttachmentNew _
            | Binding.Attachment _
            | Binding.NoteNew _
            | Binding.LinkNew _
            | Binding.Link _
            | Binding.Note _ -> []

        let operationIdentity =
            operationId
            |> Option.map (fun (operationId: System.Guid) ->
                ScreenEntries.value
                    "operationId"
                    "field.operationId.label"
                    Prominence.Detail
                    (PresentedValue.Identifier(operationId.ToString("D"))))
            |> Option.toList

        let partIdentities =
            review.Changes
            |> List.choose (fun part ->
                match part.Description with
                | PartDescription.Payment _ -> None
                | _ ->
                    Some(
                        ScreenEntries.partIdentity
                            (PartDescription.kind part.Description)
                            part.PartId
                    ))

        let childIdentity =
            ReviewIdentity.child review.Binding
            |> Option.map (fun (key, label, id) ->
                ScreenEntries.value
                    key
                    label
                    Prominence.Detail
                    (PresentedValue.Identifier(id.ToString("D"))))
            |> Option.toList

        let details = operationIdentity @ childIdentity @ partIdentities @ reviewedVersion

        let notices =
            [
                match review.Target with
                | ReviewTarget.Opening -> ()
                | _ ->
                    {
                        MessageId = PresentationKeys.consequence review.Task
                        Arguments = Map.empty
                        Reason = None
                        Tone =
                            if TaskConsequences.ofTask review.Task = Consequence.Routine then
                                NoticeTone.Info
                            else
                                NoticeTone.Warning
                    }
                if review.RequiresApproval then
                    {
                        MessageId = "notice.approvalNeeded"
                        Arguments = Map.empty
                        Reason = None
                        Tone = NoticeTone.Info
                    }
                for fact in review.ReviewFacts do
                    match fact with
                    | ReviewFact.PaymentsNeedReview ->
                        {
                            MessageId = "attention.PAYMENTS_NEED_REVIEW.label"
                            Arguments = Map.empty
                            Reason = None
                            Tone = NoticeTone.Warning
                        }
                    | ReviewFact.ReceivedBeforeIncident ->
                        {
                            MessageId = "notice.receivedBeforeIncident"
                            Arguments = Map.empty
                            Reason = None
                            Tone = NoticeTone.Warning
                        }
                match review.PaymentCurrencyMismatch with
                | Some currency ->
                    {
                        MessageId = "notice.paymentCurrencyMismatch"
                        Arguments =
                            Map.ofList
                                [
                                    "entry",
                                    PresentedValue.Identifier(
                                        Currency.format currency.EntryCurrency
                                    )
                                    "decision",
                                    PresentedValue.Identifier(
                                        Currency.format currency.DecisionCurrency
                                    )
                                ]
                        Reason = None
                        Tone = NoticeTone.Warning
                    }
                | None -> ()
                match review.AttachmentNameChange with
                | Some name ->
                    {
                        MessageId = "notice.attachmentStoredName"
                        Arguments =
                            Map.ofList
                                [
                                    "stored",
                                    PresentedValue.Narrative(AttachmentName.value name.Stored)
                                    "supplied", PresentedValue.Narrative name.Supplied
                                ]
                        Reason = None
                        Tone = NoticeTone.Info
                    }
                | None -> ()
                if review.ChangesOwnSignInIdentity then
                    {
                        MessageId = "notice.changesOwnSignInIdentity"
                        Reason = None
                        Arguments = Map.empty
                        Tone = NoticeTone.Warning
                    }
            ]

        let screen =
            Screen.create (
                identity
                @ (if notices.IsEmpty then
                       []
                   else
                       [
                           ScreenEntries.region
                               RegionRole.Notice
                               None
                               (RegionContent.Notice notices)
                       ])
                @ (if details.IsEmpty then
                       []
                   else
                       [
                           ScreenEntries.entryRegion
                               RegionRole.Details
                               (Some "label.technicalDetails")
                               details
                       ])
            )

        let declaration = TaskDeclarations.describe (TaskId.token review.Task)
        let paired = FieldPresentation.declarations |> List.choose _.Pairs |> Set.ofList

        let entered input =
            match Map.tryFind input inputs with
            | None
            | Some InputValue.Null -> false
            | Some _ -> true

        let notEntered =
            if not declaration.Creates then
                []
            else
                let fields =
                    declaration.Inputs
                    |> List.filter (fun input ->
                        input.Mode = TaskInputMode.Optional
                        && input.Source = InputSource.Authored
                        && not (entered input.Input)
                        && (match input.Input with
                            | TaskInputId.Target(InputTarget.Field field) ->
                                not (Set.contains field paired)
                                && (field <> BusinessField.CaseReference || review.Opening.IsNone)
                            | _ -> true))
                    |> List.map (fun input -> TaskInputPresentation.messageKey input.Input "label")

                let partiesAbsent =
                    declaration.Collections
                    |> List.exists (fun collection ->
                        collection.Collection = TaskCollectionId.Parties)
                    && (review.Changes
                        |> List.exists (fun part ->
                            PartDescription.kind part.Description = PartKind.Party)
                        |> not)

                fields
                @ (if partiesAbsent then
                       [ CollectionPresentation.labelId TaskCollectionId.Parties ]
                   else
                       [])

        screen,
        { described with
            NotEntered = notEntered
        }
