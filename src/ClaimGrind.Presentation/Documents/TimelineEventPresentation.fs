namespace ClaimGrind.Presentation

open ClaimGrind.Domain

/// Recorded-event wording and argument meaning belong to the Core; interfaces only format typed values.
module TimelineEventPresentation =
    let private description key arguments : PresentedMessage =
        {
            MessageId = "timeline.event." + key
            Arguments = Map.ofList arguments
        }

    let private withArguments =
        function
        | TimelineEvent.ResponsibilityAssigned person ->
            description "responsibilityAssigned" [ "person", PresentedValue.Actor person ]
        | TimelineEvent.ResponsibilityCleared person ->
            description "responsibilityCleared" [ "person", PresentedValue.Actor person ]
        | TimelineEvent.ReminderPlanned(action, due) ->
            description
                "reminderPlanned"
                [
                    "action", PresentedValue.Text(ReminderAction.format action)
                    "due", PresentedValue.Date due
                ]
        | TimelineEvent.ReminderChanged action ->
            description
                "reminderChanged"
                [ "action", PresentedValue.Text(ReminderAction.format action) ]
        | TimelineEvent.ReminderCompleted action ->
            description
                "reminderCompleted"
                [ "action", PresentedValue.Text(ReminderAction.format action) ]
        | TimelineEvent.ReminderCancelled action ->
            description
                "reminderCancelled"
                [ "action", PresentedValue.Text(ReminderAction.format action) ]
        | TimelineEvent.ReminderReopened(action, due) ->
            description
                "reminderReopened"
                [
                    "action", PresentedValue.Text(ReminderAction.format action)
                    "due", PresentedValue.Date due
                ]
        | TimelineEvent.ReminderCompletedAndPlanned(completed, next, due) ->
            description
                "reminderCompletedAndPlanned"
                [
                    "completedAction", PresentedValue.Text(ReminderAction.format completed)
                    "nextReminder", PresentedValue.Text(ReminderAction.format next)
                    "nextDue", PresentedValue.Date due
                ]
        | _ -> invalidArg "event" "Use an event with typed arguments."

    let activityHeadline task =
        ClaimGrind.Domain.Tasks.Registry.findDeclaration task
        |> Option.map _.ActivityHeadline
        |> Option.defaultValue "label.recordedChange"

    let private activityFor token =
        {
            MessageId = activityHeadline (TaskId.ofLiteral token)
            Arguments = Map.empty
        }

    let private withoutArguments =
        function
        | TimelineEvent.PartChanged _ ->
            Some
                {
                    MessageId = "label.recordedChange"
                    Arguments = Map.empty
                }
        | TimelineEvent.NoteRecorded true -> Some(description "noteRemoved" [])
        | TimelineEvent.NoteRecorded false -> Some(activityFor "note.add")
        | TimelineEvent.WorkRecorded -> Some(activityFor "work.update")
        | TimelineEvent.HandlingSummaryAdded -> Some(description "handlingSummaryAdded" [])
        | TimelineEvent.HandlingSummaryChanged -> Some(description "handlingSummaryChanged" [])
        | TimelineEvent.HandlingSummaryCleared -> Some(description "handlingSummaryCleared" [])
        | _ -> None

    let describe event =
        withoutArguments event |> Option.defaultWith (fun () -> withArguments event)

    let activity headline subject : PresentedMessage =
        let code vocabulary value =
            PresentedValue.Code(Vocabulary.name vocabulary, Vocabulary.token vocabulary value)

        let withSubject key values =
            {
                MessageId = "timeline.activity." + key
                Arguments = Map.ofList (("act", PresentedValue.Message headline) :: values)
            }

        match subject with
        | Some(ActivitySubject.Attachment name) ->
            withSubject "attachment" [ "name", PresentedValue.Text(AttachmentName.value name) ]
        | Some(ActivitySubject.Payment(money, direction)) ->
            withSubject
                "payment"
                [
                    "amount", PresentedValue.money money
                    "direction", code PaymentDirection.vocabulary direction
                ]
        | Some(ActivitySubject.Decision payable) ->
            withSubject "decision" [ "payable", PresentedValue.money payable ]
        | Some(ActivitySubject.Reminder(action, due)) ->
            withSubject
                "reminder"
                [
                    "action", PresentedValue.Text(ReminderAction.format action)
                    "due", PresentedValue.Date due
                ]
        | Some(ActivitySubject.Party(role, name)) ->
            let role = code PartyRole.vocabulary role

            match name with
            | Some name -> withSubject "party" [ "role", role; "name", PresentedValue.Party name ]
            | None -> withSubject "unnamedParty" [ "role", role ]
        | Some(ActivitySubject.NoteExcerpt excerpt) ->
            withSubject "note" [ "excerpt", PresentedValue.Text excerpt ]
        | None ->
            {
                MessageId = headline
                Arguments = Map.empty
            }

    /// Message argument contracts are checked before generated catalogs reach either renderer.
    let contracts =
        [
            yield "label.recordedChange", Set.empty
            for declaration in
                ClaimGrind.Domain.Tasks.Registry.all
                |> List.map ClaimGrind.Domain.Tasks.Task.declaration do
                yield declaration.ActivityHeadline, Set.empty
            for key, arguments in
                [
                    "attachment", [ "name" ]
                    "payment", [ "amount"; "direction" ]
                    "decision", [ "payable" ]
                    "reminder", [ "action"; "due" ]
                    "party", [ "role"; "name" ]
                    "unnamedParty", [ "role" ]
                    "note", [ "excerpt" ]
                ] do
                yield "timeline.activity." + key, Set.ofList ("act" :: arguments)
            yield "timeline.event.noteRemoved", Set.empty
            for key, arguments in
                [
                    "responsibilityAssigned", [ "person" ]
                    "responsibilityCleared", [ "person" ]
                    "handlingSummaryAdded", []
                    "handlingSummaryChanged", []
                    "handlingSummaryCleared", []
                    "reminderPlanned", [ "action"; "due" ]
                    "reminderChanged", [ "action" ]
                    "reminderCompleted", [ "action" ]
                    "reminderCancelled", [ "action" ]
                    "reminderReopened", [ "action"; "due" ]
                    "reminderCompletedAndPlanned", [ "completedAction"; "nextReminder"; "nextDue" ]
                ] do
                yield "timeline.event." + key, Set.ofList arguments
        ]
        |> Map.ofList
