namespace ClaimGrind.Domain.Tasks

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes

module internal CaseRules =
    let contentAvailable (state: DecisionFacts option) (_: Binding) =
        state |> Option.forall (fun state -> state.Case.Value.Content.IsSome)

    let content (state: DecisionFacts) =
        match state.Case.Value.Content with
        | Some content -> Ok content
        | None -> Error(Rejection.InvalidState RecordViolation.InvalidFinancialPosition)

    let expected =
        function
        | Binding.Case(_, revision)

        | Binding.CaseErase(_, revision, _) -> Some revision
        | _ -> None

    let revision binding (state: DecisionFacts) =
        match expected binding with
        | Some expected -> FamilyRules.revision expected state.Case.Revision
        | None -> Error FamilyRules.unavailable

    let gate requireOpen requirement predicate state =
        FamilyRules.active requireOpen state
        |> Option.orElseWith (fun () ->
            if predicate state then
                None
            else
                Some(FamilyRules.notOffered requirement))

    let reviewed binding (state: DecisionFacts) gate =
        if state.Case.Value.Lifecycle = Lifecycle.Erased then
            Some(FamilyRules.notOffered CaseRequirement.NotErased)
        else
            match revision binding state with
            | Error refusal -> Some refusal
            | Ok() -> gate state

    let availability declaration environment state binding capability gate =
        FamilyRules.availability declaration environment state binding capability (fun state ->
            reviewed binding state gate)

    let writable gate (state: DecisionFacts) =
        if Revision.value state.Case.Revision = Revision.Maximum then
            Some(Refusal.revisionConflict state.Case.Revision)
        else
            gate state

    let admitInputsWithPermission syntax context environment state binding permitted =
        let validForRevision =
            match syntax with
            | Ok _ -> true
            | Error(Refusal.InvalidInput issues) ->
                InputIssues.toList issues
                |> List.forall (fun issue ->
                    match issue.Violation with
                    | Violation.FutureDate
                    | Violation.ReceivedDateFuture -> true
                    | _ -> false)
            | Error _ -> false

        FamilyRules.admitPermission context environment state binding permitted (fun state ->
            if not validForRevision || state.Case.Value.Lifecycle = Lifecycle.Erased then
                None
            else
                revision binding state
                |> function
                    | Ok() -> None
                    | Error refusal -> Some refusal)

    let admitInputs syntax context environment state binding capability =
        admitInputsWithPermission
            syntax
            context
            environment
            state
            binding
            (FamilyRules.permission environment (Scope.Case state.Id) capability)

    let admit context environment state binding capability gate =
        FamilyRules.admit context environment state binding capability (fun state ->
            reviewed binding state gate)

    let checkState gate state =
        gate state
        |> Option.map (Rejection.Refused >> Error)
        |> Option.defaultValue (Ok())

    let acceptedContent gate state =
        checkState gate state |> Result.bind (fun () -> content state)

    let private changeWithPrivate
        context
        (state: DecisionFacts)
        (value: CasePartState)
        disposition
        reopenReason
        =
        let accepted =
            {
                CaseValue.Reference = None
                Lifecycle = value.Lifecycle
                Handling = value.Handling
                Content = value.Content
                Disposition = disposition
                ReopenReason = reopenReason
            }

        FamilyRules.change
            context
            state.Id
            (CaseId.value state.Id)
            (Revision.successor state.Case.Revision)
            (PartValue.Case accepted)

    let changeWithDisposition context state value disposition =
        changeWithPrivate context state value disposition None

    let change context state value =
        changeWithPrivate context state value None None

    let reopen context state value reason =
        changeWithPrivate context state value None reason

    let seeds fields =
        fields
        |> List.map (fun (field, value) ->
            TaskInputId.Target(InputTarget.Field field), InputValue.Text(FieldValue.format value))
        |> Map.ofList

    /// A retained decision reproduces public structure without manufacturing erased case content.
    let retained context environment state binding capability gate transform =
        match state, binding with
        | Some state, Binding.Case _ ->
            admit context environment state binding capability gate
            |> Result.mapError Rejection.ofRefusal
            |> Result.map (fun () ->
                [ change context state (transform { state.Case.Value with Content = None }) ])
            |> Result.map (TaskContext.changes context)
        | _ -> Error(Rejection.Refused FamilyRules.unavailable)
