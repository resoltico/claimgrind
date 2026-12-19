namespace ClaimGrind.Application.Reads

open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Tasks

module internal CaseLinkReads =
    let private related (tx: ReadTx) principal id =
        task {
            let! access = AccessReads.accessCases tx (principal, [ id ])

            if Access.can principal access Capability.ReadCase (Scope.Case id) then
                let! stored = FamilyReads.findCase tx id

                return
                    stored
                    |> Option.filter (fun row -> row.Snapshot.State <> CaseState.Erased)
                    |> Option.map (fun row ->
                        {
                            RelatedCaseTarget.CaseId = id
                            Reference = row.Snapshot.Reference
                            Lifecycle = CaseState.lifecycle row.Snapshot.State
                            Status = row.Index.Status
                        })
            else
                return None
        }

    let read (services: ServiceContext) (tx: ReadTx) (view: CaseReadFacts) (record: StoredCase) =
        task {
            let principal = services.Principal
            let target = CaseSelector.Id record.CaseId
            let! visibilityActor = AccessReads.installation tx principal

            match Access.visibility principal visibilityActor, view.Actor.Actor with
            | Some visibility, Some actor ->
                let! incoming, count =
                    CaseLinkStorage.incoming tx principal visibility actor.ActorId record.CaseId

                let! family =
                    CaseFamilyAcquisition.familyForDecision
                        tx
                        record.CaseId
                        (Binding.LinkNew target)
                        None

                let facts = family |> Option.map _.Facts
                let mutable links = []

                for id, row in
                    facts
                    |> Option.map (fun facts -> facts.Links |> Map.toList)
                    |> Option.defaultValue []
                    |> List.sortBy (fun (_, row) -> row.Stamp.Position) do
                    match row.Value.Content with
                    | None -> ()
                    | Some content ->
                        let! item = related tx principal content.Target

                        links <- (id, item, content.Note) :: links

                let environment =
                    {
                        FamilyEnvironment.Requester = view.Actor
                        RequesterPrincipal = principal
                        Maintenance = view.Maintenance.Active
                        AssigneeEligible = fun _ -> false
                        ReferenceOwner = fun _ -> None
                        RelatedCase = fun _ -> None
                    }

                let available id binding =
                    match Registry.find id with
                    | Some(Task.Family task) ->
                        (task.Availability environment facts binding).Blocked.IsNone
                    | _ -> invalidOp "A related case operation requires a family task."

                let links =
                    links
                    |> List.rev
                    |> List.map (fun (id, peer, note) ->
                        id,
                        peer,
                        note,
                        available ClientCompositions.linkRemoval (Binding.Link(target, id)))

                return
                    {
                        RelatedCaseLinks.Outgoing =
                            links
                            |> List.choose (fun (id, peer, note, canRemove) ->
                                peer
                                |> Option.map (fun peer ->
                                    {
                                        Id = id
                                        Case = peer
                                        Note = note
                                        CanRemove = canRemove
                                    }))
                        Detach =
                            links
                            |> List.choose (function
                                | id, None, _, true -> Some id
                                | _ -> None)
                        Incoming = incoming
                        IncomingCount = count
                        CanAdd = available ClientCompositions.linkEntry (Binding.LinkNew target)
                    }
            | _ -> return RelatedCaseLinks.empty
        }
