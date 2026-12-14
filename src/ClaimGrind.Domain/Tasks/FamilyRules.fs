namespace ClaimGrind.Domain.Tasks

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes

/// Shared family admission concerns have no task identity or per-task dispatch.
module internal FamilyRules =
    let unavailable = Refusal.Access AccessRefusal.ResourceUnavailable

    let permissionFor principal access scope capability =
        match scope with
        | Scope.Case caseId -> Access.requireCaseCapability principal access caseId capability
        | Scope.Installation when Access.can principal access capability scope -> Ok()
        | Scope.Installation -> Error unavailable

    let permission (environment: FamilyEnvironment) scope capability =
        permissionFor environment.RequesterPrincipal environment.Requester scope capability

    let notOffered (state: DecisionFacts) =
        match state.Case.Value.Lifecycle with
        | Lifecycle.Erased -> Refusal.Case(CaseRefusal.NotOffered CaseHeadline.Erased)
        | Lifecycle.Voided -> Refusal.Case(CaseRefusal.NotOffered CaseHeadline.Voided)
        | Lifecycle.Active when state.Case.Value.Status = CaseStatus.Closed ->
            Refusal.Case(CaseRefusal.NotOffered CaseHeadline.Closed)
        | Lifecycle.Active ->
            match state.Case.Value.Content with
            | None -> unavailable
            | Some content ->
                CaseHeadline.ofState (CaseState.Active(state.Case.Value.Status, content.Finance))
                |> CaseRefusal.NotOffered
                |> Refusal.Case

    let active requireOpen (state: DecisionFacts) =
        if
            state.Case.Value.Lifecycle <> Lifecycle.Active
            || (requireOpen && state.Case.Value.Status <> CaseStatus.Opened)
        then
            Some(notOffered state)
        else
            None

    let target (state: DecisionFacts) binding =
        let selected =
            match Binding.caseTarget binding with
            | Some(CaseSelector.Id id) when id = state.Id -> Ok()
            | Some(CaseSelector.Reference reference) ->
                match CaseReference.parse reference with
                | Ok reference when
                    CaseReference.identity reference = CaseReference.identity state.Reference
                    ->
                    Ok()
                | _ -> Error unavailable
            | _ -> Error unavailable

        selected |> Result.map (fun () -> DecisionFacts.requireSelection binding state)

    let availability
        declaration
        (environment: FamilyEnvironment)
        (state: DecisionFacts option)
        binding
        capability
        gate
        =
        // Resolve the selected state once. Read affordances need its applicability even
        // when the execution-precedence reason is a permission refusal.
        let stateCheck =
            lazy
                (match state with
                 | None -> Error unavailable
                 | Some state ->
                     target state binding
                     |> Result.bind (fun () ->
                         gate state |> Option.map Error |> Option.defaultValue (Ok())))

        let result =
            match state with
            | None -> Error unavailable
            | Some state ->
                permission environment (Scope.Case state.Id) capability
                |> Result.bind (fun () -> stateCheck.Value)
                |> Result.bind (fun () ->
                    if environment.Maintenance then
                        Error Refusal.RegisterMaintenance
                    else
                        Ok())

        let blocked =
            match result with
            | Ok() -> None
            | Error refusal -> Some refusal

        let availability = Declarations.availability declaration blocked

        { availability with
            Applicable =
                match stateCheck.Value with
                | Ok() -> availability.Applicable
                | Error refusal -> not (Refusal.inapplicableForOffer refusal)
        }

    let admitPermission
        (context: TaskContext)
        (environment: FamilyEnvironment)
        (state: DecisionFacts)
        binding
        permitted
        gate
        =
        let contextDecision =
            { context.Decision with
                Access = environment.Requester
                Maintenance = environment.Maintenance
            }

        DecisionContext.admit
            contextDecision
            context.Stamp.OperationId
            (if contextDecision.Principal <> environment.RequesterPrincipal then
                 Error unavailable
             else
                 permitted)
            (fun () ->
                target state binding
                |> Result.bind (fun () ->
                    DecisionFacts.requireOperation context.Stamp.OperationId state
                    gate state |> Option.map Error |> Option.defaultValue (Ok())))

    let admit context environment state binding capability gate =
        admitPermission
            context
            environment
            state
            binding
            (permission environment (Scope.Case state.Id) capability)
            gate

    let revision expected actual =
        if expected <> actual || Revision.value actual = Revision.Maximum then
            Error(Refusal.revisionConflict actual)
        else
            Ok()

    let change (context: TaskContext) state partId revision value =
        {
            Aggregate = AggregateReference.Family state
            PartId = partId
            Revision = revision
            NaturalKey = None
            Value = value
            Erases = None
            Stamp = context.Stamp
        }
