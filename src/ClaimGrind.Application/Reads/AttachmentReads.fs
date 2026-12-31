namespace ClaimGrind.Application.Reads

open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Storage
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open System.Threading.Tasks

module internal AttachmentReads =
    let disclosure (tx: ReadTx) caseId =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    "SELECT coalesce(max(operation_sequence),0)::bigint FROM claimgrind.ledger_effects WHERE aggregate_kind=$1 AND aggregate_id=$2 AND (part_kind=$3 OR erases_kind=$1)"
                    [|
                        box "FAMILY"
                        box (CaseId.value caseId)
                        box (PartKind.token PartKind.Attachment)
                    |]
                    tx.CancellationToken

            return
                DatabaseSession.value<int64> 0 rows.Head
                |> DatabaseSession.admitted Sequence.create
        }

    /// Every refusal after the request itself was valid has one of these reasons. Only the person's own
    /// status and a file without a preview are told apart.
    let private refused actor barrier =
        match barrier with
        | AttachmentBarrier.NoPreview -> Outcome.Rejected Refusal.AttachmentPreviewUnavailable
        | AttachmentBarrier.CaseUnreadable
        | AttachmentBarrier.CaseErased
        | AttachmentBarrier.NotHeld -> QueryResults.unavailableFor actor

    let private withReadable (services: ServiceContext) finalize reject target token capture read =
        task {
            match CaseRecords.validateSelector target with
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
                                        let! view = CaseReadContext.load services tx target

                                        let! outcome =
                                            match view.Case with
                                            | None ->
                                                Task.FromResult(
                                                    Error AttachmentBarrier.CaseUnreadable
                                                )
                                            | Some parent ->
                                                match
                                                    AttachmentAccess.read
                                                        services.Principal
                                                        view.Actor
                                                        parent.Snapshot
                                                with
                                                | Error barrier -> Task.FromResult(Error barrier)
                                                | Ok() -> read tx view parent

                                        return
                                            outcome
                                            |> function
                                                | Error barrier -> refused view.Actor barrier
                                                | Ok(Ok value) -> Outcome.Succeeded value
                                                | Ok(Error fault) -> Outcome.Failed fault
                                            |> capture view
                                    }
                        }

                return! finalize services token result
        }

    let private observe (services: ServiceContext) kind attachment (view: CaseReadFacts) outcome =
        DisclosureReads.observe
            services.Principal
            view.Actor
            kind
            (view.Case |> Option.map _.CaseId)
            attachment
            outcome

    let page (services: ServiceContext) target token =
        withReadable
            services
            DisclosureReads.complete
            RequestRefusals.protectedRead
            target
            token
            (fun view outcome ->
                observe services DisclosureKind.AttachmentList None view outcome
                |> DisclosureReads.withPage (fun (page: AttachmentPage) ->
                    DisclosureReads.rows page.Items))
            (fun tx view parent ->
                task {
                    let! changes = AttachmentStorage.list tx parent.CaseId
                    let! basis = disclosure tx parent.CaseId

                    let! authors =
                        changes
                        |> List.map (fst >> _.Stamp.Authority >> ProjectionRows.familyActor)
                        |> List.distinct
                        |> PeopleReads.actorRefs tx

                    let canEdit =
                        CaseWorkPolicy.canEdit
                            services.Principal
                            view.Actor
                            view.Maintenance.Active
                            parent.Snapshot

                    let rows =
                        changes
                        |> List.map (fun (change, candidate) ->
                            let author = change.Stamp.Authority |> ProjectionRows.familyActor

                            match
                                change.Value,
                                AttachmentId.create change.PartId,
                                Map.tryFind author authors
                            with
                            | PartValue.Attachment(AttachmentEffect.Added(_, Some descriptor)),
                              Some attachment,
                              Some author ->
                                Ok
                                    {
                                        AttachmentRow.AttachmentId = attachment
                                        Delivery = descriptor.Intent
                                        RecordedAt = change.Stamp.RecordedAt
                                        RecordedBy = author
                                        CanWithdraw = canEdit
                                        CanPreview = candidate
                                    }
                            | _ -> Error CoreFault.StoreIntegrityError)
                        |> QueryResults.collect

                    return
                        rows
                        |> Result.map (fun rows ->
                            {
                                AttachmentPage.Basis = ServiceContext.basis services tx.ObservedAt
                                CaseId = parent.CaseId
                                CaseReference = parent.Snapshot.Reference
                                Disclosure = basis
                                Items = rows
                                CanAdd = canEdit
                            })
                        |> Ok
                })

    let private descriptor
        (services: ServiceContext)
        (tx: ReadTx)
        (view: CaseReadFacts)
        (parent: StoredCase)
        attachmentId
        =
        task {
            let! current = AttachmentStorage.current tx parent.CaseId attachmentId

            return
                AttachmentAccess.current
                    services.Principal
                    view.Actor
                    parent.Snapshot
                    (current
                     |> Option.bind (fun change ->
                         match change.Value with
                         | PartValue.Attachment value -> Some value
                         | _ -> None))
        }

    let content preview (services: ServiceContext) (request: AttachmentReadRequest) token =
        let kind =
            if preview then
                DisclosureKind.AttachmentPreview
            else
                DisclosureKind.AttachmentDownload

        let capture view outcome =
            observe services kind (Some request.AttachmentId) view outcome

        task {
            // Preparing verified bytes does not authorize their release.
            let! prepared =
                withReadable
                    services
                    DisclosureReads.completePreparation
                    RequestRefusals.read
                    request.Target
                    token
                    (fun view outcome ->
                        match outcome with
                        | Outcome.Succeeded _ -> outcome, None
                        | _ -> capture view outcome)
                    (fun tx view parent ->
                        task {
                            match! descriptor services tx view parent request.AttachmentId with
                            | Error barrier -> return Error barrier
                            | Ok descriptor ->
                                let! bytes = AttachmentStorage.read tx parent.CaseId descriptor

                                let medium =
                                    if preview then
                                        AttachmentPreviewProfile.forName
                                            (AttachmentIntent.name descriptor.Intent)
                                            (VerifiedAttachment.bytes bytes)
                                    else
                                        None

                                if preview && medium.IsNone then
                                    return Error AttachmentBarrier.NoPreview
                                else
                                    return
                                        match view.Actor.Actor with
                                        | None -> Ok(Error CoreFault.StoreIntegrityError)
                                        | Some actor ->
                                            (descriptor,
                                             {
                                                 AuthorizedFor = actor.ActorId
                                                 CaseId = parent.CaseId
                                                 AttachmentId = request.AttachmentId
                                                 Bytes = bytes
                                                 Preview = medium
                                             })
                                            |> Ok
                                            |> Ok
                        })

            match prepared with
            | Outcome.Failed fault -> return DisclosureRelease.safeOutcome (Outcome.Failed fault)
            | Outcome.Rejected refusal ->
                return DisclosureRelease.safeOutcome (Outcome.Rejected refusal)
            | Outcome.Succeeded(expected, content) ->
                return!
                    withReadable
                        services
                        DisclosureReads.complete
                        RequestRefusals.protectedRead
                        (CaseSelector.Id content.CaseId)
                        token
                        capture
                        (fun tx view parent ->
                            task {
                                match! descriptor services tx view parent request.AttachmentId with
                                | Ok current when
                                    current = expected
                                    && Some content.AuthorizedFor =
                                        (view.Actor.Actor |> Option.map _.ActorId)
                                    ->
                                    return Ok(Ok content)
                                | Ok _ -> return Error AttachmentBarrier.NotHeld
                                | Error barrier -> return Error barrier
                            })
        }
