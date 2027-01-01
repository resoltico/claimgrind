module internal ClaimGrind.Domain.Tasks.Case.ReviseDecision

open ClaimGrind.Domain
open ClaimGrind.Domain.ResultFlow
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    family
        "case.reviseDecision"
        ActSubject.Case
        false
        ActFamily.Business
        Consequence.Routine
        [ Capability.Decide ]
        (operation
         :: caseTarget
         :: revision
         :: group TaskInputMode.Update RecordGroup.Decision)
    |> withActivitySubject ActivitySubjectKind.Decision

let private capability = List.exactlyOne declaration.Capabilities

let private parse = CaseParsing.decisionUpdate

let check inputs =
    Parsing.check (CaseParsing.values >> parse CaseAdmission.offline) inputs

let private gate =
    CaseRules.gate true CaseRequirement.WithDecision (fun state ->
        state.Case.Value.Content
        |> Option.exists (fun content -> content.Finance.Decision.IsSome))

let availability environment state binding =
    let offered =
        CaseRules.availability declaration environment state binding capability gate

    let seeds =
        state
        |> Option.bind (fun state -> state.Case.Value.Content)
        |> Option.bind (fun content -> content.Finance.Decision)
        |> Option.map (Decision.values >> CaseRules.seeds)
        |> Option.defaultValue Map.empty

    { offered with Seeds = seeds }

let decide (context: TaskContext) environment (state: DecisionFacts option) binding inputs =
    let fields = CaseParsing.values inputs

    match state, binding, context.Decision.BusinessDate with
    | Some state, Binding.Case _, Some _ ->
        let before = state.Case.Value.Content
        let update = parse (CaseAdmission.fieldAdmission context.Decision before) fields

        result {
            do!
                CaseRules.admitInputs update context environment state binding capability
                |> Parsing.reject

            let! update = update |> Parsing.reject

            let! content = CaseRules.acceptedContent gate state

            let decision = DecisionUpdate.apply update content.Finance.Decision.Value
            let finance = FinancialPosition.withDecision (Some decision) content.Finance

            return
                [
                    CaseRules.change
                        context
                        state
                        { state.Case.Value with
                            Content = Some { content with Finance = finance }
                        }
                ]
        }
        |> Result.map (TaskContext.changes context)
    | _, _, None -> Error(Rejection.InvalidState RecordViolation.InvalidSubjectState)
    | _ -> Error(Rejection.Refused FamilyRules.unavailable)

let decideRetained context environment state binding (_: InputMap) =
    CaseRules.retained context environment state binding capability (FamilyRules.active true) id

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
            DecisionFactsAvailable = CaseRules.contentAvailable
            Describe = PartDescriptions.family
        }
