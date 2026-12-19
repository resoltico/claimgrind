namespace ClaimGrind.Application.Reads

open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain

/// View counts acquire current access and the date basis inside the same read snapshot.
module internal ViewQueries =
    let work (services: ServiceContext) (request: WorkViewsRequest) token =
        let overview = request = WorkViewsRequest.overview

        let cases =
            if overview then
                Some CaseListFilter.empty
            else
                request.Cases

        let reminders =
            let selection =
                if overview then
                    Some ReminderListRequest.empty
                else
                    request.Reminders

            selection
            |> Option.map (fun selection ->
                WorkQueries.admitReminderSelection selection
                |> Result.map (fun text -> selection, text))

        DisclosureReads.pageRead
            services
            DisclosureKind.WorkViews
            (fun _ -> None)
            (fun (views: WorkViews) ->
                DisclosurePageEvidence.create
                    (List.length views.CaseViews + List.length views.ReminderViews)
                    []
                    [])
            {
                Work =
                    fun tx ->
                        task {
                            let basis = ServiceContext.basis services tx.ObservedAt

                            let! cases =
                                task {
                                    match cases with
                                    | None -> return Ok []
                                    | Some filter ->
                                        let! actor = AccessReads.installation tx services.Principal

                                        let query =
                                            {
                                                ConsistentSnapshot = None
                                                CaseListRequest.Filter = filter
                                                Page =
                                                    {
                                                        Limit = Paging.DefaultPageSize
                                                        AfterCursor = None
                                                    }
                                            }

                                        match
                                            CaseSetQueries.selectCases
                                                services.Principal
                                                basis
                                                query
                                                actor
                                        with
                                        | Error refusal -> return Error refusal
                                        | Ok selected ->
                                            let! counts =
                                                WorkReads.caseViewCounts tx selected.Selection

                                            return Ok counts
                                }

                            match cases with
                            | Error refusal -> return Outcome.Rejected refusal
                            | Ok cases ->
                                let! reminders =
                                    task {
                                        match reminders with
                                        | None -> return Ok []
                                        | Some(Error refusal) -> return Error refusal
                                        | Some(Ok(selection, text)) ->
                                            match!
                                                WorkQueries.selectReminders
                                                    services
                                                    tx
                                                    selection
                                                    text
                                            with
                                            | Error refusal -> return Error refusal
                                            | Ok selected ->
                                                let! counts =
                                                    WorkQueries.reminderViewCounts
                                                        tx
                                                        selection
                                                        selected

                                                return Ok counts
                                    }

                                return
                                    match reminders with
                                    | Error refusal -> Outcome.Rejected refusal
                                    | Ok reminders ->
                                        Outcome.Succeeded
                                            {
                                                Basis = basis
                                                CaseViews = cases
                                                ReminderViews = reminders
                                            }
                        }
                Requester = services.RequesterResolved
                CancellationToken = token
            }
