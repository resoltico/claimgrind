namespace ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

/// Every continuation rechecks current access and current actor names inside its read snapshot.
module internal TimelineQueries =
    open TimelineHistory

    let private activityParts =
        ClaimGrind.Domain.Tasks.Registry.declarations
        |> List.choose (fun task ->
            let token = TaskId.token task.Id

            if task.ActivitySubject = ActivitySubjectKind.Payment then
                Some(token, PartKind.token PartKind.Payment)
            elif isCaseOpening task then
                Some(token, PartKind.token PartKind.Case)
            else
                None)
        |> List.unzip
        |> fun (tasks, parts) -> List.toArray tasks, List.toArray parts

    let private readInSnapshot
        activity
        (services: ServiceContext)
        (request: CaseTimelineRequest)
        pageLimit
        (tx: ReadTx)
        (view: CaseReadFacts)
        =
        task {
            match view.Case with
            | Some parent when
                Access.can
                    services.Principal
                    view.Actor
                    Capability.ReadHistory
                    (Scope.Case parent.CaseId)
                ->
                let requester = view.Actor.Actor.Value.ActorId
                let effects = binding parent.CaseId requester request.Filter
                let activityScope = effects + ".activity"

                let openPage cursor =
                    if activity then
                        match openCursor tx requester activityScope cursor with
                        | Ok position -> Ok position
                        | Error refusal ->
                            match openCursor tx requester effects cursor with
                            | Ok position when position.Range.IsSome -> Ok position
                            | _ -> Error refusal
                    else
                        openCursor tx requester effects cursor

                match QueryResults.cursor openPage request.AfterCursor with
                | Error refusal -> return Outcome.Rejected refusal
                | Ok position ->
                    let before = position |> Option.map _.BeforePosition

                    let range = position |> Option.bind _.Range
                    let ordinaryActivity = activity && range.IsNone

                    // Opening has one case effect. A payment correction records the replacement last.
                    // Select the representative before paging so companions cannot spill onto other pages.
                    let! page =
                        LedgerReads.timelinePageUsing
                            tx
                            (if ordinaryActivity then Some activityParts else None)
                            {
                                CaseId = parent.CaseId
                                Filter = request.Filter
                                Range = range
                                BeforePosition = before
                                Limit = pageLimit
                            }

                    if not (validPage parent.CaseId request.Filter range before pageLimit page) then
                        return Outcome.Failed CoreFault.StoreIntegrityError
                    else
                        let erased = CaseState.lifecycle parent.Snapshot.State = Lifecycle.Erased

                        let full =
                            Access.can
                                services.Principal
                                view.Actor
                                Capability.ReadHistoryFull
                                (Scope.Case parent.CaseId)

                        let! attachmentDisclosure = AttachmentReads.disclosure tx parent.CaseId

                        let! items =
                            entries
                                services
                                tx
                                parent.Snapshot.Reference
                                erased
                                full
                                ordinaryActivity
                                page

                        return
                            items
                            |> Result.map (fun items ->
                                {
                                    CaseTimelinePage.Disclosure =
                                        HistoryDisclosure.ofAccess erased full
                                    AttachmentDisclosure = attachmentDisclosure
                                    Basis = ServiceContext.basis services tx.ObservedAt
                                    CaseId = parent.CaseId
                                    Reference = parent.Snapshot.Reference
                                    Items = items
                                    NextCursor =
                                        page.Next
                                        |> Option.map (
                                            sealCursor
                                                tx
                                                requester
                                                (if ordinaryActivity then
                                                     activityScope
                                                 else
                                                     effects)
                                                range
                                        )
                                })
                            |> Result.map Outcome.Succeeded
                            |> Result.defaultWith Outcome.Failed
            | _ -> return QueryResults.unavailableFor view.Actor
        }

    let private readWith
        activity
        audit
        finalize
        reject
        (services: ServiceContext)
        (request: CaseTimelineRequest)
        token
        =
        let pageLimit = min request.Limit Paging.MaximumTimelinePageSize

        task {
            if not (QueryResults.validLimit request.Limit) then
                return! reject services token QueryResults.invalidLimitRefusal
            else
                match CaseRecords.validateSelector request.Target with
                | Error refusal -> return! reject services token refusal
                | Ok() ->
                    let! result =
                        services.Store.Read
                            {
                                Requester = services.RequesterResolved
                                CancellationToken = token
                                Work =
                                    fun tx ->
                                        task {
                                            let! view =
                                                CaseReadContext.load services tx request.Target

                                            let! outcome =
                                                readInSnapshot
                                                    activity
                                                    services
                                                    request
                                                    pageLimit
                                                    tx
                                                    view

                                            if not audit then
                                                return outcome, None
                                            else
                                                let caseId =
                                                    DisclosureReads.target
                                                        request.Target
                                                        (view.Case |> Option.map _.CaseId)

                                                return
                                                    DisclosureReads.observe
                                                        services.Principal
                                                        view.Actor
                                                        DisclosureKind.CaseTimeline
                                                        caseId
                                                        None
                                                        outcome
                                                    |> DisclosureReads.withPage (fun page ->
                                                        DisclosureReads.rows page.Items)
                                        }
                            }

                    return! finalize services token result
        }

    let read services request token =
        readWith
            false
            true
            DisclosureReads.complete
            RequestRefusals.protectedRead
            services
            request
            token

    let activity services request token =
        readWith
            true
            true
            DisclosureReads.complete
            RequestRefusals.protectedRead
            services
            request
            token

    let forExport services request token =
        readWith
            false
            false
            DisclosureReads.completePreparation
            RequestRefusals.read
            services
            request
            token
