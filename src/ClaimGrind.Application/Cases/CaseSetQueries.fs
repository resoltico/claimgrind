namespace ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open System
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

/// Authorizes the read and resolves its result within one store snapshot.
module internal CaseSetQueries =
    open QueryResults

    let selectCases
        principal
        basis
        (request: CaseListRequest)
        (installation: InstallationAccessView)
        : Result<TransactionPages.CaseQuery, Refusal> =
        currentActor principal installation.View
        |> Result.bind (fun actor ->
            match Access.visibility principal installation with
            | None -> Error(unauthorizedFor actor Capability.ReadCase)
            | Some visibility ->
                CaseListFilter.admit request.Filter
                |> Result.mapError (function
                    | CaseSelectionIssue.Text violation ->
                        Refusal.invalidInput (InputTarget.Text, violation)
                    | CaseSelectionIssue.ReversedRange upper -> Refusal.CaseDateRange upper)
                |> Result.map (fun filter ->
                    {
                        TransactionPages.CaseQuery.Selection =
                            {
                                DateBasis = basis
                                Visibility = visibility
                                ActorId = actor.Actor |> Option.map _.ActorId |> Option.get
                                ReadRoles = Access.readRoles principal
                                ForbiddenRoles = Access.invalidRoles principal
                                Filter = filter
                            }
                        Limit = request.Page.Limit
                        AfterPosition = None
                    }))

    let private scopedCasePage traversal (tx: ReadTx) (query: TransactionPages.CaseQuery) after =
        let selected = query.Selection

        ScopedTraversal.pageByGeneration
            traversal
            (Some selected)
            tx
            "case-traversal"
            selected.ActorId
            selected.DateBasis.BusinessDate
            (Cursors.decodeCases tx.InstallationId selected.Filter)
            (Cursors.encodeCases tx.InstallationId selected.Filter)
            (fun () ->
                TransactionPages.caseTraversalWitness tx.Connection selected tx.CancellationToken)
            (fun position -> FamilyReads.casePage tx { query with AfterPosition = position })
            _.Next
            after

    let private summary
        installation
        principal
        actor
        paused
        ((work: CaseWorkView), hasPendingDueToday)
        next
        latestTransfer
        contributions
        parties
        record
        =
        CaseRecords.current installation parties record
        |> Result.map (fun _ ->
            {
                CaseSummary.CaseId = record.Snapshot.CaseId
                Reference = record.Snapshot.Reference
                Revision = record.Snapshot.Revision
                WorkRevision = work.Revision
                CanAssign = CaseWorkReads.canAssign principal actor paused record.Snapshot
                ChangedAt = record.Index.ChangedAt
                Headline = CaseHeadline.ofCase record.Snapshot.State
                Stages = CaseStages.outline record.Snapshot.State
                Attention =
                    CaseAttention.at
                        work.Basis.BusinessDate
                        (CaseWorkReads.facts hasPendingDueToday record work)
                NextReminder =
                    next
                    |> Option.map (fun reminder ->
                        {
                            CaseNextReminder.ReminderId = Reminder.id reminder
                            Action = Reminder.action reminder
                            Due = Reminder.due reminder
                            Timing = work.NextReminderTiming
                        })
                Responsible = work.Responsible
                PendingReminders = work.PendingReminders
                Contributions = contributions
                Grouping =
                    {
                        RegisteredOn = record.ReportDates.Registered
                        ReceivedOn = record.Index.ReceivedOn
                        ClosedOn = record.ReportDates.Closed
                        DaysOpen =
                            DaysOpenBand.daysOpen
                                (CalendarDate.ofDate work.Basis.BusinessDate)
                                record.ReportDates
                        Outcome = record.Index.Outcome
                    }
                PaymentCount =
                    CaseState.fields record.Snapshot.State
                    |> Option.map (fun fields -> fields.Finance.PaymentCount)
                    |> Option.defaultValue 0L
                LatestTransferDate = latestTransfer
                State =
                    CaseState.map
                        (fun fields ->
                            {
                                CaseSummaryFacts.Parties =
                                    Vocabulary.all PartyRole.vocabulary
                                    |> List.map (fun role ->
                                        role, PartyContent.names role parties)
                                    |> Map.ofList
                                PolicyNumber = Registration.policyNumber fields.Registration
                                InsurerClaimReference =
                                    Registration.insurerClaimReference fields.Registration
                                IncidentDate = Registration.incidentDate fields.Registration
                                IncidentCountry = Registration.country fields.Registration
                            })
                        record.Snapshot.State
            })

    let private summaries
        (services: ServiceContext)
        (tx: ReadTx)
        basis
        paused
        (items: CasePageItem list)
        =
        task {
            let records = items |> List.map _.Case

            let supplied =
                items
                |> List.choose (fun item ->
                    item.WorkSummary |> Option.map (fun work -> item.Case.CaseId, work))
                |> Map.ofList

            let! work = CaseWorkReads.viewsFromSummaries tx basis records supplied

            let! parties =
                PartyStorage.current
                    tx.Connection
                    (records |> List.map _.CaseId)
                    tx.CancellationToken

            let! actor =
                AccessReads.accessCases tx (services.Principal, records |> List.map _.CaseId)

            let! transferDates =
                PaymentStorage.latestTransferDates
                    tx.Connection
                    (records |> List.map _.CaseId)
                    tx.CancellationToken

            let! contributions =
                CaseSummaryQuery.listContributions
                    tx.Connection
                    (records |> List.map _.CaseId)
                    tx.CancellationToken

            return
                work
                |> Result.bind (fun work ->
                    records
                    |> List.fold
                        (fun accumulated record ->
                            accumulated
                            |> Result.bind (fun values ->
                                summary
                                    services.InstallationId
                                    services.Principal
                                    actor
                                    paused
                                    (Map.find record.CaseId work)
                                    (supplied |> Map.tryFind record.CaseId |> Option.bind _.Next)
                                    (Map.tryFind record.CaseId transferDates)
                                    (Map.tryFind record.CaseId contributions
                                     |> Option.defaultValue [])
                                    (Map.tryFind record.CaseId parties |> Option.defaultValue [])
                                    record
                                |> Result.map (fun value -> value :: values)))
                        (Ok [])
                    |> Result.map List.rev)
        }

    let private exactReference (services: ServiceContext) (tx: ReadTx) text =
        task {
            match text |> Option.bind (CaseReference.parse >> Result.toOption) with
            | None -> return None
            | Some reference ->
                let text = CaseReference.format reference
                let! record = FamilyReads.findCaseByReference tx text

                match record with
                | None -> return None
                | Some record ->
                    let! actor = AccessReads.accessCases tx (services.Principal, [ record.CaseId ])

                    if
                        CaseRecords.authorize
                            services.Principal
                            actor
                            Capability.ReadCase
                            (Some record)
                    then
                        return
                            Some
                                {
                                    ExactCaseReference.CaseId = record.CaseId
                                    CaseReference = record.Snapshot.Reference
                                }
                    else
                        return None
        }

    let private authorizedScopeEmpty (tx: ReadTx) (selection: CaseSelection) empty =
        task {
            if tx.ExportSnapshot || not empty then
                return false
            else
                let! exists =
                    FamilyReads.caseExists
                        tx
                        { selection with
                            Filter = CaseListFilter.empty
                        }

                return not exists
        }

    let private listWith
        finalize
        reject
        (services: ServiceContext)
        (request: CaseListRequest)
        token
        =
        let principal = services.Principal

        task {
            if not (validLimit request.Page.Limit) then
                return! reject services token QueryResults.invalidLimitRefusal
            else
                let! result =
                    DisclosureReads.pageReadWith
                        finalize
                        services
                        DisclosureKind.CaseList
                        (fun _ -> None)
                        (fun (page: CaseSummaryPage) ->
                            let cases = page.Items |> List.map _.CaseId
                            let extra = page.ExactReference |> Option.map _.CaseId |> Option.toList
                            DisclosurePageEvidence.create page.Items.Length (cases @ extra) [])
                        ({
                            ReadOperation.Work =
                                (fun tx ->
                                    task {
                                        let! facts = AccessReads.globalReadFacts tx principal
                                        let actor = facts.People

                                        match
                                            selectCases
                                                principal
                                                (ServiceContext.basis services tx.ObservedAt)
                                                request
                                                actor
                                        with
                                        | Error refusal -> return Outcome.Rejected refusal
                                        | Ok selection ->
                                            match!
                                                scopedCasePage
                                                    (ListTraversal.effective request.Traversal)
                                                    tx
                                                    selection
                                                    request.Page.AfterCursor
                                            with
                                            | Error refusal -> return Outcome.Rejected refusal
                                            | Ok continued ->
                                                let page = continued.Page
                                                let maintenance = facts.Maintenance

                                                if page.Items.Length > Paging.MaximumPageSize then
                                                    return
                                                        Outcome.Failed
                                                            CoreFault.StoreIntegrityError
                                                else
                                                    let! items =
                                                        summaries
                                                            services
                                                            tx
                                                            selection.Selection.DateBasis
                                                            facts.Maintenance.Active
                                                            page.Items

                                                    match items with
                                                    | Error fault -> return Outcome.Failed fault
                                                    | Ok items ->
                                                        let! exact =
                                                            if tx.ExportSnapshot then
                                                                System.Threading.Tasks
                                                                    .Task.FromResult
                                                                    None
                                                            else
                                                                exactReference
                                                                    services
                                                                    tx
                                                                    request.Filter.Text

                                                        let! scopeEmpty =
                                                            authorizedScopeEmpty
                                                                tx
                                                                selection.Selection
                                                                (List.isEmpty items
                                                                 && request.Page.AfterCursor.IsNone)

                                                        let! counts =
                                                            if tx.ExportSnapshot then
                                                                System.Threading.Tasks
                                                                    .Task.FromResult
                                                                    []
                                                            else
                                                                WorkReads.caseViewCounts
                                                                    tx
                                                                    selection.Selection

                                                        return
                                                            Outcome.Succeeded
                                                                {
                                                                    CaseSummaryPage.Order =
                                                                        CaseListFilter
                                                                            .effectiveOrder
                                                                            selection.Selection
                                                                                .Filter
                                                                    Basis =
                                                                        selection.Selection
                                                                            .DateBasis
                                                                    Items = items
                                                                    ViewCounts = counts
                                                                    ExactReference = exact
                                                                    WrongReferenceCheckDigits =
                                                                        request.Filter.Text
                                                                        |> Option.exists
                                                                            CaseReference
                                                                                .hasWrongCheckDigits
                                                                    AuthorizedScopeEmpty =
                                                                        scopeEmpty
                                                                    Offers =
                                                                        if maintenance.Active then
                                                                            []
                                                                        else
                                                                            Advice
                                                                                .installationOffers
                                                                                principal
                                                                                actor.View
                                                                    NextCursor = continued.Next
                                                                    ListChanged =
                                                                        continued.ListChanged
                                                                }

                                    })
                            Requester = services.RequesterResolved
                            CancellationToken = token
                        })

                return result
        }

    let list services request token =
        listWith DisclosureReads.complete RequestRefusals.protectedRead services request token

    let listForExport services request token =
        listWith DisclosureReads.completePreparation RequestRefusals.read services request token

    let private caseSummaryWith
        finalize
        reject
        (services: ServiceContext)
        (summary: CaseSummaryRequest)
        token
        =
        task {
            if not (validLimit summary.Page.Limit) then
                return! reject services token QueryResults.invalidLimitRefusal
            else
                let! result =
                    DisclosureReads.pageReadWith
                        finalize
                        services
                        DisclosureKind.CaseSummary
                        (fun _ -> None)
                        (CaseWorklistSummary.rows >> DisclosureReads.rows)
                        {
                            Work =
                                fun tx ->
                                    task {
                                        let! actor = AccessReads.installation tx services.Principal
                                        let basis = ServiceContext.basis services tx.ObservedAt

                                        let request =
                                            {
                                                Traversal = None
                                                CaseListRequest.Page =
                                                    {
                                                        Limit = summary.Page.Limit
                                                        AfterCursor = None
                                                    }
                                                Filter = summary.Selection.Filter
                                            }

                                        match
                                            selectCases services.Principal basis request actor
                                        with
                                        | Error refusal -> return Outcome.Rejected refusal
                                        | Ok selected ->
                                            let selection = selected.Selection
                                            let grouping = summary.Selection.GroupBy
                                            let date = CalendarDate.ofDate basis.BusinessDate

                                            let encode =
                                                Cursors.encodeCaseReport
                                                    services.InstallationId
                                                    selection.ActorId
                                                    date
                                                    selection.Filter
                                                    grouping

                                            let cacheScope =
                                                Cursors.caseReportScope
                                                    services.InstallationId
                                                    selection.ActorId
                                                    date
                                                    selection.Filter
                                                    grouping

                                            let scope =
                                                ScopedTraversal.report
                                                    tx
                                                    "case-report-traversal"
                                                    selection.ActorId
                                                    basis.BusinessDate
                                                    (Cursors.decodeCaseReport
                                                        services.InstallationId
                                                        selection.ActorId
                                                        date
                                                        selection.Filter
                                                        grouping)
                                                    encode
                                                    (fun () ->
                                                        CaseSummaryQuery.witness
                                                            tx.Connection
                                                            selection
                                                            grouping
                                                            token)
                                                    (fun witness position ->
                                                        FamilyReads.caseSummary
                                                            tx
                                                            selection
                                                            grouping
                                                            position
                                                            summary.Page.Limit
                                                            (witness
                                                             |> Option.map (fun digest ->
                                                                 cacheScope, digest)))
                                                    (fun (_, _, next) -> next)
                                                    summary.Page.AfterCursor

                                            match! scope with
                                            | Error refusal -> return Outcome.Rejected refusal
                                            | Ok continued ->
                                                let counts, groups, _ = continued.Page

                                                let! scopeEmpty =
                                                    authorizedScopeEmpty
                                                        tx
                                                        selection
                                                        (counts.Total = 0L)

                                                return
                                                    Outcome.Succeeded
                                                        {
                                                            Basis = basis
                                                            Counts = counts
                                                            AuthorizedScopeEmpty = scopeEmpty
                                                            GroupBy = grouping
                                                            Groups = groups
                                                            NextCursor = continued.Next
                                                        }
                                    }
                            Requester = services.RequesterResolved
                            CancellationToken = token
                        }

                return result
        }

    let caseSummary services request token =
        caseSummaryWith
            DisclosureReads.complete
            RequestRefusals.protectedRead
            services
            request
            token

    let caseSummaryForExport services request token =
        caseSummaryWith
            DisclosureReads.completePreparation
            RequestRefusals.read
            services
            request
            token
