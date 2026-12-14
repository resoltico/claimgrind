namespace ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Tasks
open ClaimGrind.Application.Contracts

/// Current account labels/availability are batched for the page under its read snapshot.
module internal CaseWorkReads =
    let facts hasPendingDueToday (record: StoredCase) (work: CaseWorkView) : CaseWorkFacts =
        {
            State =
                record.Snapshot.State
                |> CaseState.map (fun fields ->
                    fields.Status, CaseProgress.ofFinancial fields.Finance)
            Responsible =
                work.Responsible
                |> Option.map (fun assigned ->
                    assigned.ActorId, assigned.Availability = ActorAvailability.Available)
            HasPendingDueToday = hasPendingDueToday
            NextPendingDue = work.NextReminderDate
            PaymentsNeedReview = record.Index.PaymentReview = Some true
            NextDeadlineDue = record.Index.DeadlineDue
            ReportDates = Some(record.ReportDates, record.Index.ReceivedOn)
        }

    let private agrees (record: StoredCase) erased (summary: CaseWorkSummary option) =
        match summary with
        | None ->
            erased
            && record.Index.Responsible.IsNone
            && record.Index.FollowUp.IsNone
            && record.Index.DeadlineDue.IsNone
            && record.Index.WorkSearchText.IsNone
        | Some summary ->
            let payload = summary.Work.Snapshot
            let responsible = payload |> Option.bind _.Work.Responsible
            let followUp = summary.Next |> Option.map Reminder.due

            summary.Work.CaseId = record.CaseId
            && (erased = payload.IsNone)
            && (payload
                |> Option.forall (fun value ->
                    value.CaseId = record.CaseId && value.Revision = summary.Work.Revision))
            && (summary.Next
                |> Option.forall (fun value -> Reminder.caseId value = record.CaseId))
            && (payload |> Option.bind _.Work.Summary |> Option.isSome) =
                summary.Work.SummaryChangedAt.IsSome
            && summary.Work.SummaryChangedAt.IsSome = summary.Work.SummaryRecordedBy.IsSome
            && record.Index.Responsible = responsible
            && record.Index.FollowUp = followUp
            && record.Index.WorkSearchText =
                (payload
                 |> Option.bind _.Work.Summary
                 |> Option.map (HandlingSummary.format >> TextSearch.normalize))

    let viewsFromSummaries
        (tx: ReadTx)
        (basis: WorkDateBasis)
        (records: StoredCase list)
        (summaries: Map<CaseId, CaseWorkSummary>)
        =
        task {
            let assignments =
                summaries
                |> Map.toList
                |> List.choose (fun (id, summary) ->
                    summary.Work.Snapshot
                    |> Option.bind (fun snapshot ->
                        snapshot.Work.Responsible |> Option.map (fun actor -> id, actor)))

            let! accounts = WorkReads.assignedAccounts tx assignments

            let authorIds =
                summaries
                |> Map.values
                |> Seq.collect (fun summary ->
                    [ summary.Work.RecordedBy; summary.Work.SummaryRecordedBy ] |> List.choose id)
                |> Seq.distinct
                |> Seq.toList

            let! authors = PeopleReads.actorRefs tx authorIds
            let mutable result = Ok Map.empty

            for record in records do
                let erased = CaseState.lifecycle record.Snapshot.State = Lifecycle.Erased

                match Map.tryFind record.CaseId summaries with
                | None when not erased -> result <- Error CoreFault.StoreIntegrityError
                | summary ->
                    if not (agrees record erased summary) then
                        result <- Error CoreFault.StoreIntegrityError

                    let work =
                        summary
                        |> Option.bind _.Work.Snapshot
                        |> Option.map _.Work
                        |> Option.defaultValue CaseWork.empty

                    let responsible =
                        work.Responsible
                        |> Option.bind (fun actor -> Map.tryFind (record.CaseId, actor) accounts)

                    if work.Responsible.IsSome && responsible.IsNone then
                        result <- Error CoreFault.StoreIntegrityError

                    let fields = CaseState.fields record.Snapshot.State
                    let next = summary |> Option.bind _.Next
                    let followUp = next |> Option.map Reminder.due

                    let due =
                        NextReminderTiming.at
                            basis.BusinessDate
                            (CaseState.lifecycle record.Snapshot.State)
                            (fields |> Option.map _.Status)
                            followUp

                    let pending = summary |> Option.map _.Pending |> Option.defaultValue 0L
                    let actionable = due <> NextReminderTiming.Inactive

                    let view =
                        {
                            CaseWorkView.Revision =
                                summary
                                |> Option.map _.Work.Revision
                                |> Option.defaultValue Revision.zero
                            ChangedAt =
                                if erased then
                                    None
                                else
                                    summary |> Option.bind _.Work.ChangedAt
                            RecordedBy =
                                if erased then
                                    None
                                else
                                    summary
                                    |> Option.bind (fun value ->
                                        value.Work.RecordedBy
                                        |> Option.bind (fun id ->
                                            match Map.tryFind id authors with
                                            | Some actor -> Some actor
                                            | None ->
                                                result <- Error CoreFault.StoreIntegrityError
                                                None))
                            Summary = if erased then None else work.Summary
                            SummaryChangedAt =
                                if erased then
                                    None
                                else
                                    summary |> Option.bind _.Work.SummaryChangedAt
                            SummaryRecordedBy =
                                if erased then
                                    None
                                else
                                    summary
                                    |> Option.bind (fun value ->
                                        value.Work.SummaryRecordedBy
                                        |> Option.bind (fun id ->
                                            match Map.tryFind id authors with
                                            | Some actor -> Some actor
                                            | None ->
                                                result <- Error CoreFault.StoreIntegrityError
                                                None))
                            NextReminder =
                                if erased then None else next |> Option.map Reminder.action
                            PendingReminders = if erased then 0L else pending
                            OverdueReminders =
                                if actionable then
                                    summary |> Option.map _.Overdue |> Option.defaultValue 0L
                                else
                                    0L
                            NeedsNextReminder = actionable && pending = 0L
                            CanUpdateSummary = false
                            CanAssign = false
                            CanCreateReminder = false
                            Responsible = if erased then None else responsible
                            NextReminderDate = if erased then None else followUp
                            Basis = basis
                            NextReminderTiming = due
                        }

                    result <-
                        result
                        |> Result.map (
                            Map.add
                                record.CaseId
                                (view, summary |> Option.exists _.HasPendingDueToday)
                        )

            return result
        }

    let views (tx: ReadTx) (basis: WorkDateBasis) (records: StoredCase list) =
        task {
            let! summaries =
                WorkReads.workSummaries tx (records |> List.map _.CaseId, basis.BusinessDate)

            return! viewsFromSummaries tx basis records summaries
        }

    let view tx basis record =
        task {
            let! values = views tx basis [ record ]
            return values |> Result.map (Map.find record.CaseId)
        }

    let canAssign principal actor paused (snapshot: CaseSnapshot) =
        CaseWorkPolicy.canAssign principal actor paused snapshot

    let families (tx: ReadTx) selected =
        task {
            let mutable families = Map.empty

            for id, selected in selected |> List.distinct |> List.groupBy fst do
                let! acquired =
                    CaseFamilyAcquisition.familyForReminders tx id (selected |> List.map snd)

                match acquired with
                | Some acquired -> families <- Map.add id acquired.Facts families
                | None -> ()

            return families
        }

    let reminderActs principal actor maintenance (family: DecisionFacts option) value =
        match family with
        | None -> []
        | Some family ->
            let environment =
                {
                    FamilyEnvironment.Requester = actor
                    RequesterPrincipal = principal
                    Maintenance = maintenance
                    RelatedCase = fun _ -> None
                    ReferenceOwner = fun _ -> None
                    AssigneeEligible = fun _ -> false
                }

            let binding =
                Binding.Reminder(
                    CaseSelector.Id family.Id,
                    Reminder.id value,
                    Reminder.revision value
                )

            Registry.all
            |> List.choose (function
                | Task.Family task when
                    task.Declaration.Exposure = TaskExposure.Client
                    && task.Declaration.Target = ActSubject.Reminder
                    && not task.Declaration.Creates
                    ->
                    let availability = task.Availability environment (Some family) binding

                    if availability.Blocked.IsNone then
                        Some(TaskOffer.Available(task.Declaration.Id, binding, availability))
                    else
                        None
                | _ -> None)

    /// A bounded set of current pending rows under the same authorized case-read snapshot.
    let nextReminders
        (services: ServiceContext)
        (tx: ReadTx)
        (work: CaseWorkView)
        (actor: AccessView)
        maintenance
        (record: StoredCase)
        =
        task {
            let basis = work.Basis

            match actor.Actor with
            | Some requester when CaseState.lifecycle record.Snapshot.State <> Lifecycle.Erased ->
                let! page =
                    ReminderReads.reminderPage
                        tx
                        {
                            Selection =
                                {
                                    DateBasis = basis
                                    Visibility =
                                        if
                                            Access.can
                                                services.Principal
                                                actor
                                                Capability.ReadCase
                                                Scope.Installation
                                        then
                                            CaseVisibility.Every
                                        else
                                            CaseVisibility.Scoped
                                    ActorId = requester.ActorId
                                    ReadRoles = Access.readRoles services.Principal
                                    ForbiddenRoles = Access.invalidRoles services.Principal
                                    Filter = CaseListFilter.empty
                                }
                            TargetCaseId = Some record.CaseId
                            State = Some ReminderState.Pending
                            Kind = None
                            DeadlineOutcome = None
                            View = None
                            Due = None
                            Text = None
                            IncludeInactive = true
                            After = None
                            Limit = Paging.MaximumPageSize
                        }

                let! authors =
                    PeopleReads.actorRefs
                        tx
                        (page.Items |> List.map _.Stored.RecordedBy |> List.distinct)

                let! currentFamilies =
                    families
                        tx
                        (page.Items
                         |> List.map (fun row -> row.Stored.CaseId, row.Stored.ReminderId))

                return
                    page.Items
                    |> List.map (fun row ->
                        match row.Stored.Snapshot, Map.tryFind row.Stored.RecordedBy authors with
                        | Some reminder, Some author when
                            row.Stored.CaseId = record.CaseId
                            && row.Reference = record.Snapshot.Reference
                            && Reminder.caseId reminder = record.CaseId
                            && Reminder.id reminder = row.Stored.ReminderId
                            && Reminder.revision reminder = row.Stored.Revision
                            && Reminder.state reminder = ReminderState.Pending
                            && row.Responsible = (work.Responsible |> Option.map _.ActorId)
                            && row.Lifecycle = CaseState.lifecycle record.Snapshot.State
                            && row.Status =
                                (CaseState.fields record.Snapshot.State |> Option.map _.Status)
                            ->
                            let active = CaseState.isActionable row.Lifecycle row.Status

                            Ok
                                {
                                    ReminderReadModel.Reminder = reminder
                                    Reference = row.Reference
                                    Claimants =
                                        Map.tryFind row.Stored.CaseId currentFamilies
                                        |> Option.map (
                                            DecisionFacts.currentParties
                                            >> PartyContent.names PartyRole.Claimant
                                        )
                                        |> Option.defaultValue []
                                    Responsible = work.Responsible
                                    RecordedAt = row.Stored.RecordedAt
                                    RecordedBy = author
                                    Offers =
                                        reminderActs
                                            services.Principal
                                            actor
                                            maintenance
                                            (Map.tryFind row.Stored.CaseId currentFamilies)
                                            reminder
                                    Active = active
                                    Timing = ReminderDue.at basis.BusinessDate active reminder
                                }
                        | _ -> Error CoreFault.StoreIntegrityError)
                    |> QueryResults.collect
            | _ when CaseState.lifecycle record.Snapshot.State = Lifecycle.Erased -> return Ok []
            | _ -> return Error CoreFault.StoreIntegrityError
        }
