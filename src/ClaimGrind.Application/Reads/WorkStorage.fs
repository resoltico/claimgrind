namespace ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open System
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

/// All current work disclosure uses bounded pages and fixed-count page-oriented queries.
module internal WorkStorage =
    type PageQuery =
        {
            Selection: CaseSelection
            TargetCaseId: CaseId option
            State: ReminderState option
            Kind: ReminderKind option
            DeadlineOutcome: DeadlineOutcome option
            View: ReminderView option
            Due: ReminderDue option
            Text: CaseSearchText option
            IncludeInactive: bool
            After: ReminderPosition option
            Limit: int
        }

    let private parsed =
        function
        | Ok value -> value
        | Error _ -> raise (RecordCorruptException "Invalid work projection bytes.")

    let private caseId name row =
        DatabaseSession.namedValue<Guid> name row
        |> DatabaseSession.admitted CaseId.create

    let private revision name row =
        DatabaseSession.namedValue<int64> name row
        |> DatabaseSession.admitted Revision.create

    let private actor name row =
        DatabaseSession.namedValue<Guid> name row
        |> DatabaseSession.admitted ActorId.create

    let private actorOption name row =
        DatabaseSession.namedOptional<Guid> name row
        |> Option.map (DatabaseSession.admitted ActorId.create)

    let workColumns =
        "case_id,revision,snapshot,responsible_actor,handling_summary,search_text,"
        + DatabaseSession.instantExpression "changed_at"
        + " AS changed_at,recorded_by,"
        + DatabaseSession.instantExpression "summary_changed_at"
        + " AS summary_changed_at,summary_recorded_by"

    let reminderColumns =
        "r.reminder_id,r.case_id,r.revision,r.snapshot,r.state,r.action,"
        + DatabaseSession.dateExpression "r.due"
        + " AS due,r.kind,"
        + DatabaseSession.dateExpression "r.done_on"
        + " AS done_on,r.search_text,"
        + DatabaseSession.instantExpression "r.changed_at"
        + " AS changed_at,r.recorded_by"

    let private readWork name row : StoredWork =
        let id = caseId (name "case_id") row
        let revision = revision (name "revision") row
        let bytes = DatabaseSession.namedOptional<byte array> (name "snapshot") row
        let value = bytes |> Option.map (WorkRecord.decodeSnapshot >> parsed)
        let responsible = actorOption (name "responsible_actor") row
        let summary = DatabaseSession.namedOptional<string> (name "handling_summary") row
        let search = DatabaseSession.namedOptional<string> (name "search_text") row

        let expectedResponsible, expectedSummary, expectedSearch =
            CaseWorkSnapshot.columns value

        if bytes <> (value |> Option.map WorkRecord.encodeSnapshot) then
            raise (RecordCorruptException "Work snapshot is not canonical.")

        if
            value
            |> Option.exists (fun value -> value.CaseId <> id || value.Revision <> revision)
        then
            raise (RecordCorruptException "Work identity disagrees.")

        if
            responsible <> expectedResponsible
            || summary <> (expectedSummary |> Option.map HandlingSummary.format)
            || search <> expectedSearch
        then
            raise (RecordCorruptException "Work columns disagree with snapshot.")

        let summaryAt =
            DatabaseSession.namedOptional<string> (name "summary_changed_at") row

        let summaryBy = actorOption (name "summary_recorded_by") row

        if summary.IsSome <> summaryAt.IsSome || summaryAt.IsSome <> summaryBy.IsSome then
            raise (RecordCorruptException "Summary attribution disagrees with its current content.")

        {
            CaseId = id
            Revision = revision
            Snapshot = value
            SnapshotBytes = defaultArg bytes Array.empty
            ChangedAt =
                DatabaseSession.namedOptional<string> (name "changed_at") row
                |> Option.map (fun _ ->
                    DatabaseSession.namedRecordedInstant (name "changed_at") row)
            RecordedBy = actorOption (name "recorded_by") row
            SummaryChangedAt =
                DatabaseSession.namedOptional<string> (name "summary_changed_at") row
                |> Option.map (fun _ ->
                    DatabaseSession.namedRecordedInstant (name "summary_changed_at") row)
            SummaryRecordedBy = actorOption (name "summary_recorded_by") row
        }

    let private readReminder name row : StoredReminder =
        let id =
            DatabaseSession.namedValue<Guid> (name "reminder_id") row
            |> DatabaseSession.admitted ReminderId.create

        let parent = caseId (name "case_id") row
        let revision = revision (name "revision") row
        let bytes = DatabaseSession.namedOptional<byte array> (name "snapshot") row
        let value = bytes |> Option.map (ReminderRecord.decodeSnapshot >> parsed)
        let state = DatabaseSession.namedOptional<string> (name "state") row
        let action = DatabaseSession.namedOptional<string> (name "action") row

        let due =
            DatabaseSession.namedOptionalCalendarDate (name "due") row
            |> Option.map CalendarDate.ofDate

        let kind = DatabaseSession.namedOptional<string> (name "kind") row

        let doneOn =
            DatabaseSession.namedOptionalCalendarDate (name "done_on") row
            |> Option.map CalendarDate.ofDate

        let search = DatabaseSession.namedOptional<string> (name "search_text") row

        let (expectedStatus,
             expectedAction,
             expectedDue,
             expectedKind,
             expectedDoneOn,
             expectedSearch) =
            Reminder.columns value

        if bytes <> (value |> Option.map ReminderRecord.encodeSnapshot) then
            raise (RecordCorruptException "Reminder snapshot is not canonical.")

        if
            value
            |> Option.exists (fun value ->
                Reminder.id value <> id
                || Reminder.caseId value <> parent
                || Reminder.revision value <> revision)
        then
            raise (RecordCorruptException "Reminder identity disagrees.")

        if
            state <> (expectedStatus |> Option.map ReminderState.token)
            || action <> (expectedAction |> Option.map ReminderAction.format)
            || due <> expectedDue
            || kind <> (expectedKind |> Option.map ReminderKind.token)
            || doneOn <> expectedDoneOn
            || search <> expectedSearch
        then
            raise (RecordCorruptException "Reminder columns disagree with snapshot.")

        {
            ReminderId = id
            CaseId = parent
            Revision = revision
            Snapshot = value
            SnapshotBytes = defaultArg bytes Array.empty
            RecordedAt = DatabaseSession.namedRecordedInstant (name "changed_at") row
            RecordedBy = actor (name "recorded_by") row
        }

    let workRow row = readWork id row

    let reminderRow row = readReminder id row

    let findWork connection id token =
        task {
            let! rows =
                DatabaseSession.namedRows
                    connection
                    ($"SELECT {workColumns} FROM claimgrind.case_work WHERE case_id=$1")
                    [| box (CaseId.value id) |]
                    token

            match rows with
            | [] -> return None
            | [ row ] -> return Some(workRow row)
            | _ -> return raise (RecordCorruptException "Duplicate work identity.")
        }

    let findReminder connection id token =
        task {
            let! rows =
                DatabaseSession.namedRows
                    connection
                    ($"SELECT {reminderColumns} FROM claimgrind.reminders r WHERE r.reminder_id=$1")
                    [| box (ReminderId.value id) |]
                    token

            match rows with
            | [] -> return None
            | [ row ] -> return Some(reminderRow row)
            | _ -> return raise (RecordCorruptException "Duplicate reminder identity.")
        }

    let private workName name = "work_record_" + name
    let private nextName name = "next_" + name

    let summaryColumns =
        "w.case_id AS work_record_case_id,w.revision AS work_record_revision,w.snapshot AS work_record_snapshot,w.responsible_actor AS work_record_responsible_actor,w.handling_summary AS work_record_handling_summary,w.search_text AS work_record_search_text,"
        + DatabaseSession.instantExpression "w.changed_at"
        + " AS work_record_changed_at,w.recorded_by AS work_record_recorded_by,"
        + DatabaseSession.instantExpression "w.summary_changed_at"
        + " AS work_record_summary_changed_at,w.summary_recorded_by AS work_record_summary_recorded_by,n.pending AS work_record_pending,n.overdue AS work_record_overdue,t.today AS work_record_today,"
        + "r.reminder_id AS next_reminder_id,r.case_id AS next_case_id,r.revision AS next_revision,r.snapshot AS next_snapshot,r.state AS next_state,r.action AS next_action,"
        + DatabaseSession.dateExpression "r.due"
        + " AS next_due,r.kind AS next_kind,"
        + DatabaseSession.dateExpression "r.done_on"
        + " AS next_done_on,r.search_text AS next_search_text,"
        + DatabaseSession.instantExpression "r.changed_at"
        + " AS next_changed_at,r.recorded_by AS next_recorded_by"

    /// Callers select the bounded parent set before joining current reminder aggregates.
    let private summaryJoins dateParameter stateParameter =
        let overdue =
            CaseSelectionSql.datePredicateAt "due" dateParameter ReminderDue.Overdue

        let today =
            CaseSelectionSql.pendingDueToday "w.case_id" dateParameter stateParameter

        $"CROSS JOIN LATERAL(SELECT {today} AS today) t CROSS JOIN LATERAL(SELECT count(*) AS pending,count(*) FILTER(WHERE {overdue}) AS overdue FROM claimgrind.reminders WHERE case_id=w.case_id AND state={stateParameter}) n LEFT JOIN LATERAL(SELECT * FROM claimgrind.reminders WHERE case_id=w.case_id AND state={stateParameter} ORDER BY due,reminder_id LIMIT 1) r ON true"

    let summaryRow row =
        match DatabaseSession.namedOptional<Guid> (workName "case_id") row with
        | None -> None
        | Some _ ->
            let work = readWork workName row

            let next =
                match DatabaseSession.namedOptional<Guid> (nextName "reminder_id") row with
                | None -> None
                | Some _ ->
                    match (readReminder nextName row).Snapshot with
                    | Some value -> Some value
                    | None -> raise (RecordCorruptException "Current next reminder has no payload.")

            Some
                {
                    CaseWorkSummary.Work = work
                    Next = next
                    Pending = DatabaseSession.namedValue<int64> (workName "pending") row
                    Overdue = DatabaseSession.namedValue<int64> (workName "overdue") row
                    HasPendingDueToday = DatabaseSession.namedValue<bool> (workName "today") row
                }

    let summaries connection ids today token =
        task {
            if List.isEmpty ids then
                return Map.empty
            else
                let joins = summaryJoins "$2" "$3"

                let sql =
                    $"SELECT {summaryColumns} FROM claimgrind.case_work w {joins} WHERE w.case_id=ANY($1::uuid[])"

                let! rows =
                    DatabaseSession.preparedNamedRows
                        connection
                        sql
                        [|
                            box (ids |> List.map CaseId.value |> List.toArray)
                            box today
                            box (ReminderState.token ReminderState.Pending)
                        |]
                        token

                return
                    rows
                    |> List.map (fun row ->
                        let summary =
                            summaryRow row
                            |> Option.defaultWith (fun () ->
                                raise (RecordCorruptException "Work summary identity is absent."))

                        summary.Work.CaseId, summary)
                    |> Map.ofList
        }

    let accounts connection pairs token =
        task {
            if List.isEmpty pairs then
                return Map.empty
            else
                let eligibility =
                    AssigneeSelectionSql.predicate
                        Access.assigneeSelection
                        "$3"
                        AssigneeSelectionSql.Source.AssignedPair

                let! rows =
                    DatabaseSession.namedRows
                        connection
                        $"SELECT p.case_id,a.actor_id,a.principal_kind,a.enabled,a.display_name,a.contact,({eligibility}) AS available FROM unnest($1::uuid[],$2::uuid[]) AS p(case_id,actor_id) JOIN claimgrind.actors a USING(actor_id)"
                        [|
                            box (pairs |> List.map (fst >> CaseId.value) |> List.toArray)
                            box (pairs |> List.map (snd >> ActorId.value) |> List.toArray)
                            AssigneeSelectionSql.parameters Access.assigneeSelection
                        |]
                        token

                return
                    rows
                    |> List.map (fun row ->
                        let identity = actor "actor_id" row

                        (caseId "case_id" row, identity),
                        ActorRef.create
                            identity
                            ((Vocabulary.tryParse PrincipalKind.vocabulary) (
                                DatabaseSession.namedValue<string> "principal_kind" row
                             )
                             |> Option.defaultWith (fun () ->
                                 raise (RecordCorruptException "Invalid assigned principal kind.")))
                            (if not (DatabaseSession.namedValue<bool> "enabled" row) then
                                 ActorAvailability.Disabled
                             elif DatabaseSession.namedValue<bool> "available" row then
                                 ActorAvailability.Available
                             else
                                 ActorAvailability.NotEligible)
                            (Projections.profile
                                (DatabaseSession.namedOptional<string> "display_name" row)
                                (DatabaseSession.namedOptional<string> "contact" row)))
                    |> Map.ofList
        }

    let private selection (query: PageQuery) =
        let due =
            query.Due
            |> Option.map (CaseSelectionSql.datePredicate "r.due")
            |> Option.defaultValue "TRUE"

        let view =
            query.View
            |> Option.map ViewCountStorage.reminderPredicate
            |> Option.defaultValue "TRUE"

        let active = CaseSelectionSql.selectionPredicate WorkSelection.activeOpen

        let outcome, outcomeParameters =
            match query.DeadlineOutcome with
            | None -> "TRUE", [||]
            | Some outcome ->
                let state, timing = DeadlineOutcome.plan outcome

                let date =
                    match timing with
                    | DeadlineTiming.PendingPastDue ->
                        active
                        + " AND "
                        + CaseSelectionSql.datePredicate "r.due" ReminderDue.Overdue
                    | DeadlineTiming.FinishedByDue -> "r.done_on <= r.due"
                    | DeadlineTiming.FinishedAfterDue -> "r.done_on > r.due"
                    | DeadlineTiming.Unrestricted -> "TRUE"

                let condition =
                    $"r.kind={CaseSelectionSql.suffix 6} AND r.state={CaseSelectionSql.suffix 7} AND ({date})"

                condition,
                [|
                    box (ReminderKind.token ReminderKind.Deadline)
                    box (ReminderState.token state)
                |]

        let predicate =
            $"FROM claimgrind.reminders r JOIN claimgrind.cases c ON c.case_id=r.case_id LEFT JOIN claimgrind.case_work w ON w.case_id=c.case_id WHERE {CaseSelectionSql.predicate query.Selection} AND r.snapshot IS NOT NULL AND ({CaseSelectionSql.suffix 1}::uuid IS NULL OR r.case_id={CaseSelectionSql.suffix 1}) AND ({CaseSelectionSql.suffix 2}::text IS NULL OR r.state={CaseSelectionSql.suffix 2}) AND ({CaseSelectionSql.suffix 5}::text IS NULL OR r.kind={CaseSelectionSql.suffix 5}) AND ({view}) AND ({outcome}) AND ({CaseSelectionSql.suffix 3} OR ({active})) AND ({due}) AND ({CaseSelectionSql.suffix 4}::text IS NULL OR r.search_text LIKE '%%'||{CaseSelectionSql.suffix 4}||'%%' ESCAPE chr(92))"

        let parameters =
            Array.append
                (CaseSelectionSql.parameters query.Selection)
                [|
                    DatabaseSession.parameter (query.TargetCaseId |> Option.map CaseId.value)
                    DatabaseSession.parameter (query.State |> Option.map ReminderState.token)
                    box query.IncludeInactive
                    DatabaseSession.parameter (
                        query.Text |> Option.map (CaseSearchText.value >> LikePattern.escapeLiteral)
                    )
                    DatabaseSession.parameter (query.Kind |> Option.map ReminderKind.token)
                |]

        predicate, Array.append parameters outcomeParameters, 5 + outcomeParameters.Length

    let viewCounts connection query token =
        task {
            let columns =
                ViewCountStorage.countColumns ReminderView.all ViewCountStorage.reminderPredicate

            // As for cases, a count belongs to its view and never applies the search text.
            let predicate, parameters, _ =
                selection
                    { query with
                        View = None
                        Text = None
                        Selection =
                            { query.Selection with
                                Filter =
                                    { query.Selection.Filter with
                                        Text = None
                                    }
                            }
                    }

            let! rows =
                DatabaseSession.namedRows
                    connection
                    ($"SELECT {columns} {predicate}")
                    parameters
                    token

            let row = List.exactlyOne rows

            return
                ReminderView.all
                |> List.mapi (fun index view ->
                    {
                        ReminderViewCount.View = view
                        Count = DatabaseSession.namedValue<int64> ($"view{index}") row
                    })
        }

    let witness connection query token =
        let predicate, parameters, _ = selection query
        let date = DatabaseSession.dateExpression "r.due"

        let sql =
            $"SELECT jsonb_build_array(r.case_id,r.reminder_id,{date})::text {predicate} ORDER BY r.reminder_id"

        DatabaseSession.witness connection sql parameters token

    let page connection (query: PageQuery) token =
        task {
            let predicate, selectionParameters, bound = selection query
            let due = CaseSelectionSql.suffix (bound + 1)
            let id = CaseSelectionSql.suffix (bound + 2)
            let limit = CaseSelectionSql.suffix (bound + 3)

            let parameters =
                Array.append
                    selectionParameters
                    [|
                        DatabaseSession.parameter (
                            query.After |> Option.map (fun p -> CalendarDate.format p.Due)
                        )
                        DatabaseSession.parameter (
                            query.After |> Option.map (fun p -> ReminderId.value p.ReminderId)
                        )
                        box (query.Limit + 1)
                    |]

            let openingReference = CaseIdentityReads.openingReference "c.case_id"

            let sql =
                $"SELECT {reminderColumns},c.case_reference,{openingReference} AS reserved_reference,c.state AS parent_lifecycle,c.status AS parent_status,c.snapshot AS parent_snapshot,c.revision AS parent_revision,c.responsible_actor AS parent_responsible,w.snapshot AS parent_work_snapshot {predicate} AND ({due}::date IS NULL OR (r.due,r.reminder_id)>({due}::date,{id}::uuid)) ORDER BY r.due,r.reminder_id LIMIT {limit}"

            let! rows = DatabaseSession.namedRows connection sql parameters token

            let rows =
                rows
                |> List.map (fun row ->
                    let stored = reminderRow row

                    let reference =
                        DatabaseSession.namedValue<string> "case_reference" row
                        |> CaseReference.parse
                        |> parsed

                    let lifecycle =
                        DatabaseSession.namedValue<string> "parent_lifecycle" row
                        |> Vocabulary.tryParse Lifecycle.vocabulary
                        |> Option.defaultWith (fun () ->
                            raise (RecordCorruptException "Invalid parent lifecycle."))

                    let status =
                        DatabaseSession.namedOptional<string> "parent_status" row
                        |> Option.map (fun value ->
                            Vocabulary.tryParse CaseStatus.vocabulary value
                            |> Option.defaultWith (fun () ->
                                raise (RecordCorruptException "Invalid parent status.")))

                    let parent =
                        DatabaseSession.namedValue<byte array> "parent_snapshot" row
                        |> CaseRecord.decodeSnapshot reference
                        |> parsed

                    let work =
                        DatabaseSession.namedValue<byte array> "parent_work_snapshot" row
                        |> WorkRecord.decodeSnapshot
                        |> parsed

                    let responsible = actorOption "parent_responsible" row

                    let fields =
                        CaseState.fields parent.State
                        |> Option.defaultWith (fun () ->
                            raise (
                                RecordCorruptException
                                    "A visible reminder requires live parent fields."
                            ))

                    if
                        parent.CaseId <> stored.CaseId
                        || DatabaseSession.namedOptional<string> "reserved_reference" row
                           <> Some(CaseReference.format reference)
                        || Revision.value parent.Revision
                           <> DatabaseSession.namedValue<int64> "parent_revision" row
                        || CaseState.lifecycle parent.State <> lifecycle
                        || Some fields.Status <> status
                        || work.CaseId <> stored.CaseId
                        || work.Work.Responsible <> responsible
                    then
                        raise (
                            RecordCorruptException
                                "Reminder context disagrees with its parent projections."
                        )

                    {
                        ReminderRow.Stored = stored
                        Reference = reference
                        Lifecycle = lifecycle
                        Status = status
                        Responsible = responsible
                    })

            let visible = List.truncate query.Limit rows

            return
                {
                    Items = visible
                    Next =
                        if rows.Length > query.Limit then
                            visible
                            |> List.tryLast
                            |> Option.map (fun row ->
                                {
                                    ReminderPosition.Due =
                                        row.Stored.Snapshot.Value |> Reminder.due
                                    ReminderId = row.Stored.ReminderId
                                })
                        else
                            None
                }
        }
