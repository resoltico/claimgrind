module internal ClaimGrind.Domain.Tasks.Link.Add

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    family
        "link.add"
        ActSubject.Link
        true
        ActFamily.Business
        Consequence.Routine
        [ Capability.ManageCaseWork ]
        [
            operation
            caseTarget
            required (target InputTarget.LinkTarget)
            optional (target InputTarget.LinkNote)
        ]

let private capability = List.exactlyOne declaration.Capabilities

let private note admit inputs =
    Parsing.optionalText InputTarget.LinkNote inputs
    |> Result.bind (function
        | None -> Ok None
        | Some text ->
            NoteText.parse text
            |> Result.bind admit
            |> Parsing.at InputTarget.LinkNote
            |> Result.map Some)

let private parse admit inputs =
    Admission.map2
        (fun target note -> target, note)
        (RelatedCaseInput.selector inputs)
        (note admit inputs)

let check inputs =
    Parsing.check (parse NoteText.admit) inputs

let private current (state: DecisionFacts) =
    state.Links
    |> Map.values
    |> Seq.filter (fun link -> not link.Value.Removed && link.Value.Content.IsSome)
    |> Seq.toList

let private gate state =
    FamilyRules.active false state
    |> Option.orElseWith (fun () ->
        if (current state).Length >= RelatedCase.MaximumCurrent then
            Some(Refusal.Case CaseRefusal.LinkLimitReached)
        else
            None)

let availability environment state binding =
    FamilyRules.availability declaration environment state binding capability gate

let private effect (context: TaskContext) (state: DecisionFacts) content =
    let id = LinkId.ofOperationId context.Stamp.OperationId

    [
        FamilyRules.change
            context
            state.Id
            (LinkId.value id)
            Revision.first
            (PartValue.Link { Removed = false; Content = content })
    ]

let decide context (environment: FamilyEnvironment) (state: DecisionFacts option) binding inputs =
    match state, binding with
    | Some state, Binding.LinkNew _ ->
        FamilyRules.admit context environment state binding capability gate
        |> Result.bind (fun () ->
            parse (DecisionContext.admitNewValue context.Decision NoteText.admit) inputs)
        |> Result.bind (fun (target, note) ->
            match environment.RelatedCase target |> RelatedCase.availableTarget with
            | Some id ->
                if id = state.Id then
                    Error(Refusal.Case CaseRefusal.SelfLink)
                elif
                    current state
                    |> List.exists (fun link ->
                        link.Value.Content |> Option.exists (fun content -> content.Target = id))
                then
                    Error(Refusal.Case CaseRefusal.DuplicateLink)
                else
                    Ok(effect context state (Some { Target = id; Note = note }))
            | None -> Error FamilyRules.unavailable)
        |> Parsing.reject
        |> Result.map (TaskContext.changes context)
    | _ -> Error(Rejection.Refused FamilyRules.unavailable)

let decideRetained context environment (state: DecisionFacts option) binding (_: InputMap) =
    match state, binding with
    | Some state, Binding.LinkNew _ ->
        FamilyRules.admit context environment state binding capability gate
        |> Result.map (fun () -> effect context state None)
        |> Parsing.reject
        |> Result.map (TaskContext.changes context)
    | _ -> Error(Rejection.Refused FamilyRules.unavailable)

let task =
    Task.Family
        {
            Declaration = declaration
            Authorize =
                fun principal access caseId _ ->
                    match caseId with
                    | Some id ->
                        FamilyRules.permissionFor principal access (Scope.Case id) capability
                    | None -> Error FamilyRules.unavailable
            Check = check
            Availability = availability
            Plan = decide
            DecideRetained = decideRetained
            DecisionFactsAvailable = fun _ _ -> true
            Describe = PartDescriptions.family
        }
