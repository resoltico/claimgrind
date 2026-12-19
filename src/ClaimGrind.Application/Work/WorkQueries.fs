namespace ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open System
open System.Security.Cryptography
open System.Text
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

/// Current read access and date basis are acquired with every page; continuations grant no access.
module internal WorkQueries =
    let private scope parts =
        String.concat "\u001f" parts
        |> Encoding.UTF8.GetBytes
        |> SHA256.HashData
        |> Convert.ToHexStringLower

    let private selection
        (services: ServiceContext)
        (tx: ReadTx)
        (installation: InstallationAccessView)
        =
        let actor = installation.View

        QueryResults.currentActor services.Principal actor
        |> Result.bind (fun _ ->
            match Access.visibility services.Principal installation, actor.Actor with
            | Some visibility, Some requester ->
                Ok
                    {
                        CaseSelection.DateBasis = ServiceContext.basis services tx.ObservedAt
                        Visibility = visibility
                        ActorId = requester.ActorId
                        ReadRoles = Access.readRoles services.Principal
                        ForbiddenRoles = Access.invalidRoles services.Principal
                        Filter = CaseListFilter.empty
                    }
            | _ -> Error(QueryResults.unauthorizedFor actor Capability.ReadCase))

    let reminder (services: ServiceContext) (request: ReminderGetRequest) token =
        task {
            match
                CaseRecords.validateSelector request.Target, ReminderId.create request.ReminderId
            with
            | Error refusal, _ -> return! RequestRefusals.protectedRead services token refusal
            | _, None ->
                return!
                    RequestRefusals.protectedRead
                        services
                        token
                        (Refusal.invalidInput (InputTarget.ReminderId, Violation.ReminderIdRequired))
            | Ok(), Some id ->
                let! result =
                    DisclosureReads.read
                        services
                        DisclosureKind.ReminderRead
                        (fun _ -> None)
                        ({
                            Work =
                                fun tx ->
                                    task {
                                        let! view = CaseReadContext.load services tx request.Target

                                        match view.Case with
                                        | Some parent when
                                            Access.can
                                                services.Principal
                                                view.Actor
                                                Capability.ReadCase
                                                (Scope.Case parent.CaseId)
                                            ->
                                            let! value = ReminderReads.findReminder tx id

                                            match value with
                                            | Some value when value.ReminderId <> id ->
                                                return Outcome.Failed CoreFault.StoreIntegrityError
                                            | Some value when
                                                value.CaseId = parent.CaseId
                                                && value.Snapshot.IsSome
                                                && CaseState.lifecycle parent.Snapshot.State
                                                   <> Lifecycle.Erased
                                                ->
                                                let! authors =
                                                    PeopleReads.actorRefs tx [ value.RecordedBy ]

                                                match Map.tryFind value.RecordedBy authors with
                                                | None ->
                                                    return
                                                        Outcome.Failed CoreFault.StoreIntegrityError
                                                | Some author ->
                                                    let reminder = value.Snapshot.Value

                                                    let lifecycle =
                                                        CaseState.lifecycle parent.Snapshot.State

                                                    let status =
                                                        CaseState.fields parent.Snapshot.State
                                                        |> Option.map _.Status

                                                    let basis =
                                                        ServiceContext.basis services tx.ObservedAt

                                                    let active =
                                                        CaseState.isActionable lifecycle status

                                                    let! work = CaseWorkReads.view tx basis parent

                                                    let! currentFamilies =
                                                        CaseWorkReads.families
                                                            tx
                                                            [ parent.CaseId, Reminder.id reminder ]

                                                    return
                                                        match work with
                                                        | Error fault -> Outcome.Failed fault
                                                        | Ok(work, _) ->
                                                            Outcome.Succeeded
                                                                {
                                                                    ReminderRead.Basis = basis
                                                                    Item =
                                                                        {
                                                                            Reminder = reminder
                                                                            Reference =
                                                                                parent.Snapshot
                                                                                    .Reference
                                                                            Claimants =
                                                                                Map.tryFind
                                                                                    parent.CaseId
                                                                                    currentFamilies
                                                                                |> Option.map (
                                                                                    DecisionFacts
                                                                                        .currentParties
                                                                                    >> PartyContent
                                                                                        .names
                                                                                        PartyRole
                                                                                            .Claimant
                                                                                )
                                                                                |> Option
                                                                                    .defaultValue
                                                                                    []
                                                                            Responsible =
                                                                                work.Responsible
                                                                            RecordedAt =
                                                                                value.RecordedAt
                                                                            RecordedBy = author
                                                                            Offers =
                                                                                CaseWorkReads
                                                                                    .reminderActs
                                                                                    services
                                                                                        .Principal
                                                                                    view.Actor
                                                                                    view.Maintenance
                                                                                        .Active
                                                                                    (Map.tryFind
                                                                                        parent
                                                                                            .CaseId
                                                                                        currentFamilies)
                                                                                    reminder
                                                                            Active = active
                                                                            Timing =
                                                                                ReminderDue.at
                                                                                    basis
                                                                                        .BusinessDate
                                                                                    active
                                                                                    reminder
                                                                        }
                                                                }
                                            | _ -> return QueryResults.unavailable
                                        | _ -> return QueryResults.unavailableFor view.Actor
                                    }
                            Requester = services.RequesterResolved
                            CancellationToken = token
                        })

                return result
        }

    let admitReminderSelection (request: ReminderListRequest) =
        let text =
            match request.Text with
            | None -> Ok None
            | Some raw ->
                CaseSearchText.parse raw
                |> Result.map Some
                |> Result.mapError (fun issue -> Refusal.invalidInput (InputTarget.Text, issue))

        let selector =
            request.Target
            |> Option.map CaseRecords.validateSelector
            |> Option.defaultValue (Ok())

        Admission.map2 (fun () text -> text) selector text

    let selectReminders
        (services: ServiceContext)
        (tx: ReadTx)
        (request: ReminderListRequest)
        text
        : System.Threading.Tasks.Task<Result<WorkStorage.PageQuery, Refusal>> =
        task {
            let! actor = AccessReads.installation tx services.Principal

            let! parent =
                match request.Target with
                | Some target -> CaseReadContext.find tx target
                | None -> System.Threading.Tasks.Task.FromResult None

            let! targetActor =
                match parent with
                | Some parent -> AccessReads.accessCases tx (services.Principal, [ parent.CaseId ])
                | None -> System.Threading.Tasks.Task.FromResult actor.View

            let targetAllowed =
                match request.Target, parent with
                | None, _ -> true
                | Some _, Some parent ->
                    Access.can
                        services.Principal
                        targetActor
                        Capability.ReadCase
                        (Scope.Case parent.CaseId)
                | _ -> false

            return
                selection services tx actor
                |> Result.bind (fun selection ->
                    if not targetAllowed then
                        Error(Refusal.Access AccessRefusal.ResourceUnavailable)
                    else
                        let effective =
                            ReminderSelection.resolve
                                (request.View.IsSome || request.DeadlineOutcome.IsSome)
                                request.State
                                request.IncludeInactive

                        let query: WorkStorage.PageQuery =
                            {
                                Selection =
                                    { selection with
                                        Filter =
                                            { selection.Filter with
                                                Assignment = request.Assignment
                                            }
                                    }
                                TargetCaseId = parent |> Option.map _.CaseId
                                State = ReminderStateSelection.state effective.State
                                Kind = request.Kind |> Option.bind ReminderKindSelection.kind
                                DeadlineOutcome = request.DeadlineOutcome
                                View = request.View
                                Due = request.Due
                                Text = text
                                IncludeInactive = effective.IncludeInactive
                                After = None
                                Limit = request.Limit
                            }

                        Ok query)
        }

    let reminderViewCounts tx (request: ReminderListRequest) (query: WorkStorage.PageQuery) =
        // Each compared tab supplies a view, so omitted filters use the standard-view defaults.
        let effective = ReminderSelection.resolve true request.State request.IncludeInactive

        WorkReads.reminderViewCounts
            tx
            { query with
                State = ReminderStateSelection.state effective.State
                IncludeInactive = effective.IncludeInactive
            }

    let private remindersWith
        finalize
        reject
        (services: ServiceContext)
        (request: ReminderListRequest)
        token
        =
        task {
            if not (QueryResults.validLimit request.Limit) then
                return! reject services token QueryResults.invalidLimitRefusal
            else
                match admitReminderSelection request with
                | Error refusal -> return! reject services token refusal
                | Ok text ->
                    let! result =
                        DisclosureReads.pageReadWith
                            finalize
                            services
                            DisclosureKind.ReminderList
                            (fun _ -> None)
                            (fun (page: ReminderPage) ->
                                DisclosureReads.cases (_.Reminder >> Reminder.caseId) page.Items)
                            ({
                                Work =
                                    fun tx ->
                                        task {
                                            match! selectReminders services tx request text with
                                            | Error refusal -> return Outcome.Rejected refusal
                                            | Ok query ->
                                                let selection = query.Selection

                                                let binding =
                                                    scope
                                                        [
                                                            ActorId.format selection.ActorId
                                                            string selection.Visibility
                                                            string selection.ReadRoles
                                                            string selection.ForbiddenRoles
                                                            query.TargetCaseId
                                                            |> Option.map CaseId.format
                                                            |> Option.defaultValue ""
                                                            query.State
                                                            |> Option.map ReminderState.token
                                                            |> Option.defaultValue ""
                                                            query.Kind
                                                            |> Option.map ReminderKind.token
                                                            |> Option.defaultValue ""
                                                            request.View
                                                            |> Option.map ReminderView.token
                                                            |> Option.defaultValue ""
                                                            request.DeadlineOutcome
                                                            |> Option.map DeadlineOutcome.token
                                                            |> Option.defaultValue ""
                                                            request.Due
                                                            |> Option.map ReminderDue.token
                                                            |> Option.defaultValue ""
                                                            request.Assignment
                                                            |> Option.map CaseAssignment.token
                                                            |> Option.defaultValue ""
                                                            text
                                                            |> Option.map CaseSearchText.value
                                                            |> Option.defaultValue ""
                                                            string query.IncludeInactive
                                                        ]

                                                let paged =
                                                    let pinned =
                                                        request.ConsistentSnapshot = Some true

                                                    ScopedTraversal.pageByGeneration
                                                        pinned
                                                        None
                                                        tx
                                                        (if pinned then
                                                             "reminder-snapshot"
                                                         else
                                                             "reminder-traversal")
                                                        selection.ActorId
                                                        selection.DateBasis.BusinessDate
                                                        (Cursors.decodeReminders
                                                            services.InstallationId
                                                            binding)
                                                        (fun (position: ReminderPosition) ->
                                                            Cursors.encodeReminders
                                                                services.InstallationId
                                                                binding
                                                                position.Due
                                                                position.ReminderId)
                                                        (fun () ->
                                                            WorkStorage.witness
                                                                tx.Connection
                                                                query
                                                                token)
                                                        (fun after ->
                                                            let after =
                                                                after
                                                                |> Option.map (fun (due, id) ->
                                                                    {
                                                                        ReminderPosition.Due = due
                                                                        ReminderId = id
                                                                    })

                                                            ReminderReads.reminderPage
                                                                tx
                                                                { query with After = after })
                                                        _.Next
                                                        request.AfterCursor

                                                match! paged with
                                                | Error refusal -> return Outcome.Rejected refusal
                                                | Ok(page, next) ->
                                                    let! maintenance =
                                                        RegisterReads.maintenance tx ()

                                                    let! currentFamilies =
                                                        CaseWorkReads.families
                                                            tx
                                                            (page.Items
                                                             |> List.map (fun row ->
                                                                 row.Stored.CaseId,
                                                                 row.Stored.ReminderId))

                                                    let! pageActor =
                                                        AccessReads.accessCases
                                                            tx
                                                            (services.Principal,
                                                             page.Items
                                                             |> List.map _.Stored.CaseId
                                                             |> List.distinct)

                                                    let! authors =
                                                        PeopleReads.actorRefs
                                                            tx
                                                            (page.Items
                                                             |> List.map _.Stored.RecordedBy
                                                             |> List.distinct)

                                                    let! accounts =
                                                        WorkReads.assignedAccounts
                                                            tx
                                                            (page.Items
                                                             |> List.choose (fun row ->
                                                                 row.Responsible
                                                                 |> Option.map (fun actor ->
                                                                     row.Stored.CaseId, actor))
                                                             |> List.distinct)

                                                    let items =
                                                        page.Items
                                                        |> List.map (fun row ->
                                                            match
                                                                row.Stored.Snapshot,
                                                                Map.tryFind
                                                                    row.Stored.RecordedBy
                                                                    authors
                                                            with
                                                            | None, _
                                                            | _, None ->
                                                                Error CoreFault.StoreIntegrityError
                                                            | Some _, Some _ when
                                                                row.Responsible
                                                                |> Option.exists (fun actor ->
                                                                    not (
                                                                        Map.containsKey
                                                                            (row.Stored.CaseId,
                                                                             actor)
                                                                            accounts
                                                                    ))
                                                                ->
                                                                Error CoreFault.StoreIntegrityError
                                                            | Some reminder, Some author ->
                                                                let active =
                                                                    CaseState.isActionable
                                                                        row.Lifecycle
                                                                        row.Status

                                                                Ok
                                                                    {
                                                                        ReminderReadModel.Reminder =
                                                                            reminder
                                                                        Reference = row.Reference
                                                                        Claimants =
                                                                            Map.tryFind
                                                                                row.Stored.CaseId
                                                                                currentFamilies
                                                                            |> Option.map (
                                                                                DecisionFacts
                                                                                    .currentParties
                                                                                >> PartyContent
                                                                                    .names
                                                                                    PartyRole
                                                                                        .Claimant
                                                                            )
                                                                            |> Option.defaultValue
                                                                                []
                                                                        Responsible =
                                                                            row.Responsible
                                                                            |> Option.bind
                                                                                (fun actor ->
                                                                                    Map.tryFind
                                                                                        (row
                                                                                            .Stored
                                                                                            .CaseId,
                                                                                         actor)
                                                                                        accounts)
                                                                        RecordedAt =
                                                                            row.Stored.RecordedAt
                                                                        RecordedBy = author
                                                                        Offers =
                                                                            CaseWorkReads
                                                                                .reminderActs
                                                                                services.Principal
                                                                                pageActor
                                                                                maintenance.Active
                                                                                (Map.tryFind
                                                                                    row.Stored
                                                                                        .CaseId
                                                                                    currentFamilies)
                                                                                reminder
                                                                        Active = active
                                                                        Timing =
                                                                            ReminderDue.at
                                                                                selection.DateBasis
                                                                                    .BusinessDate
                                                                                active
                                                                                reminder
                                                                    })
                                                        |> QueryResults.collect

                                                    let! counts =
                                                        if tx.ExportSnapshot then
                                                            System.Threading.Tasks.Task.FromResult
                                                                []
                                                        else
                                                            reminderViewCounts tx request query

                                                    return
                                                        items
                                                        |> Result.map (fun items ->
                                                            {
                                                                ReminderPage.Basis =
                                                                    selection.DateBasis
                                                                Items = items
                                                                ViewCounts = counts
                                                                NextCursor = next
                                                            })
                                                        |> Result.map Outcome.Succeeded
                                                        |> Result.defaultWith Outcome.Failed
                                        }
                                Requester = services.RequesterResolved
                                CancellationToken = token
                            })

                    return result
        }

    let reminders services request token =
        remindersWith DisclosureReads.complete RequestRefusals.protectedRead services request token

    let remindersForExport services request token =
        remindersWith
            DisclosureReads.completePreparation
            RequestRefusals.read
            services
            request
            token
