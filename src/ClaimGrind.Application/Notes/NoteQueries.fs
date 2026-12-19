namespace ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

module internal NoteQueries =
    let current
        (services: ServiceContext)
        (tx: ReadTx)
        (view: CaseReadFacts)
        (parent: StoredCase)
        before
        limit
        =
        task {
            let! rows =
                NoteReads.notePage
                    tx
                    {
                        CaseId = parent.CaseId
                        Before = before
                        Limit = limit
                    }

            let! authors =
                PeopleReads.actorRefs tx (rows.Items |> List.map _.RecordedBy |> List.distinct)

            let writable =
                CaseWorkPolicy.canEdit
                    services.Principal
                    view.Actor
                    view.Maintenance.Active
                    parent.Snapshot

            let items =
                rows.Items
                |> List.map (fun stored ->
                    match Note.text stored.Note, Map.tryFind stored.RecordedBy authors with
                    | Some text, Some author when
                        Note.caseId stored.Note = parent.CaseId
                        && author.ActorId = stored.RecordedBy
                        ->
                        Ok
                            {
                                NoteReadModel.NoteId = Note.id stored.Note
                                Text = text
                                RecordedAt = stored.RecordedAt
                                RecordedBy = author
                                CanRemove = writable
                            }
                    | _ -> Error CoreFault.StoreIntegrityError)
                |> QueryResults.collect

            return
                items
                |> Result.map (fun items ->
                    {
                        CaseNotesPage.Basis = ServiceContext.basis services tx.ObservedAt
                        CaseId = parent.CaseId
                        Reference = parent.Snapshot.Reference
                        Notes =
                            {
                                Items = items
                                Count = rows.Count
                                CanAdd = writable
                            }
                        NextCursor =
                            rows.Next
                            |> Option.map (
                                Cursors.encodeNotes services.InstallationId parent.CaseId
                            )
                    })
        }

    let page (services: ServiceContext) (request: CaseNotesRequest) token =
        task {
            if request.Limit < 1 || request.Limit > NotePaging.MaximumLimit then
                return!
                    RequestRefusals.protectedRead
                        services
                        token
                        (Refusal.invalidInput (
                            InputTarget.Limit,
                            Violation.PageLimitRange NotePaging.MaximumLimit
                        ))
            else
                match CaseRecords.validateSelector request.Target with
                | Error refusal -> return! RequestRefusals.protectedRead services token refusal
                | Ok() ->
                    let! result =
                        DisclosureReads.pageRead
                            services
                            DisclosureKind.CaseNotes
                            (fun (page: CaseNotesPage) -> Some page.CaseId)
                            (fun page -> DisclosureReads.rows page.Notes.Items)
                            {
                                Requester = services.RequesterResolved
                                CancellationToken = token
                                Work =
                                    fun tx ->
                                        task {
                                            let! view =
                                                CaseReadContext.load services tx request.Target

                                            match view.Case with
                                            | Some parent when
                                                Access.can
                                                    services.Principal
                                                    view.Actor
                                                    Capability.ReadCase
                                                    (Scope.Case parent.CaseId)
                                                ->
                                                match
                                                    QueryResults.cursor
                                                        (Cursors.decodeNotes
                                                            services.InstallationId
                                                            parent.CaseId)
                                                        request.AfterCursor
                                                with
                                                | Error refusal -> return Outcome.Rejected refusal
                                                | Ok before ->
                                                    let! page =
                                                        current
                                                            services
                                                            tx
                                                            view
                                                            parent
                                                            before
                                                            request.Limit

                                                    return Outcome.ofResult page
                                            | _ -> return QueryResults.unavailable
                                        }
                            }

                    return result
        }
