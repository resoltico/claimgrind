namespace ClaimGrind.Application.Execution

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Tasks
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads

/// Live facts are acquired inside the snapshot used for the action, independently of prior offers.
module internal ExecutionEnvironment =
    let requester (tx: ReadTx) principal =
        task {
            let! person = PersonAcquisition.principal tx principal
            person |> Option.iter (fun person -> tx.RequesterResolved person.Id)
            let view = person |> Option.map Person.access |> AccessView.ofActor
            return! AccessReads.admitRequester tx principal view
        }

    /// Existing identities require current authority, not fresh decision facts or child projections.
    let authorize resolve principal access selected binding inputs =
        match selected with
        | Task.Family selected ->
            let caseId =
                Binding.caseTarget binding
                |> Option.bind resolve
                |> Option.filter (fun id ->
                    Access.can principal access Capability.ReadCase (Scope.Case id))

            selected.Authorize principal access caseId inputs
        | Task.Opening selected -> selected.Authorize principal access None inputs
        | Task.Person selected -> selected.Authorize principal access inputs

    let opening
        (tx: ReadTx)
        principal
        access
        maintenance
        (selected: OpeningTask)
        binding
        inputs
        operation
        =
        task {
            match selected.Authorize principal access None inputs with
            | Error refusal -> return Error refusal
            | Ok() ->
                let id = CaseId.ofOperationId operation
                let! family = CaseFamilyAcquisition.familyForDecision tx id binding (Some operation)

                let environment =
                    {
                        FamilyEnvironment.Requester = access
                        RequesterPrincipal = principal
                        Maintenance = maintenance
                        ReferenceOwner =
                            fun _ -> invalidOp "Opening admission cannot read reservations."
                        RelatedCase = fun _ -> None
                        AssigneeEligible = fun _ -> false
                    }

                return
                    Ok(
                        environment,
                        Option.map
                            (fun (acquired: CaseFamilyAcquisition.FamilyAcquisition) ->
                                acquired.Facts)
                            family
                    )
        }

    let fromStorage
        (tx: ReadTx)
        resolveSelection
        resolve
        principal
        access
        maintenance
        selected
        binding
        inputs
        operation
        =
        task {
            match selected with
            | Task.Family selected ->
                let target = Binding.caseTarget binding

                let! family =
                    task {
                        match target with
                        | None -> return None
                        | Some target ->
                            match resolve target with
                            | None -> return None
                            | Some id when
                                Access.can principal access Capability.ReadCase (Scope.Case id)
                                ->
                                return!
                                    CaseFamilyAcquisition.familyForDecision tx id binding operation
                            | Some _ -> return None
                    }

                let! responsible =
                    task {
                        match family, InputSelection.responsible inputs with
                        | Some { Facts = family }, Some id when
                            Access.can
                                principal
                                access
                                Capability.ManageCaseWork
                                (Scope.Case family.Id)
                            ->
                            return! PersonAcquisition.person tx id
                        | _ -> return None
                    }

                let relatedSelector = InputSelection.related binding inputs

                let! related =
                    task {
                        match relatedSelector with
                        | None -> return None
                        | Some selector ->
                            match resolveSelection selector with
                            | Some id when
                                Access.can principal access Capability.ReadCase (Scope.Case id)
                                ->
                                let! target = FamilyReads.findCase tx id

                                return
                                    target
                                    |> Option.map (fun record ->
                                        id, CaseState.lifecycle record.Snapshot.State)
                            | _ -> return None
                    }

                let environment =
                    {
                        FamilyEnvironment.Requester = access
                        RequesterPrincipal = principal
                        Maintenance = maintenance
                        ReferenceOwner = fun _ -> None
                        RelatedCase =
                            fun selector ->
                                if relatedSelector = Some selector then related else None
                        AssigneeEligible =
                            fun id ->
                                match family, responsible with
                                | Some { Facts = family }, Some person when person.Id = id ->
                                    let view = Person.access person |> Some |> AccessView.ofActor

                                    Access.eligibleAssignee person.Actor.Principal view family.Id
                                | _ -> false
                    }

                let state, parts, origins =
                    match family with
                    | Some acquired -> Some acquired.Facts, acquired.Parts, acquired.Origins
                    | None -> None, [], Map.empty

                return DecisionSnapshot.family selected environment state parts origins
            | Task.Opening _ -> return invalidOp "Opening uses its own admitted facts."
            | Task.Person selected ->
                let! person =
                    task {
                        match binding with
                        | _ when
                            selected.Declaration.Exposure <> TaskExposure.Operator
                            && not (
                                Access.can principal access Capability.ReadAccess Scope.Installation
                            )
                            ->
                            return None
                        | Binding.People(id, _) -> return! PersonAcquisition.person tx id
                        | _ ->
                            match InputSelection.principal inputs with
                            | None -> return None
                            | Some principal -> return! PersonAcquisition.principal tx principal
                    }

                let cases =
                    InputSelection.grantTargets inputs
                    |> List.choose (fun target ->
                        GrantTarget.selector target
                        |> Option.bind resolveSelection
                        |> Option.map (fun id -> target, id))
                    |> Map.ofList

                let! counts =
                    DatabaseSession.rows
                        tx.Connection
                        "SELECT (SELECT count(*)::integer FROM claimgrind.actors),(SELECT count(*)::integer FROM claimgrind.actors a JOIN claimgrind.grants g USING(actor_id) WHERE a.enabled AND a.principal_kind=$1 AND g.role=$2 AND g.case_id IS NULL)"
                        [|
                            box (Vocabulary.token PrincipalKind.vocabulary PrincipalKind.Human)
                            box (Role.token Role.Owner)
                        |]
                        tx.CancellationToken

                let current = person |> Option.map _.Actor.Principal

                let proposed =
                    InputSelection.personPrincipal selected.Declaration.Exposure current inputs

                let! owner =
                    match proposed with
                    | Some key -> PersonAcquisition.principalOwner tx key
                    | None -> System.Threading.Tasks.Task.FromResult None

                let environment =
                    {
                        PersonEnvironment.Requester = access
                        RequesterPrincipal = principal
                        Maintenance = maintenance
                        TargetCases = cases
                        ActorCount = DatabaseSession.value<int> 0 counts.Head
                        EnabledHumanOwners = DatabaseSession.value<int> 1 counts.Head
                        TargetPrincipal = current |> Option.orElse proposed
                        PrincipalOwner = owner
                    }

                return DecisionSnapshot.person selected environment person
        }
