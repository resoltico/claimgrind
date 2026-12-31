module internal ClaimGrind.Domain.Tasks.Case.Reinstate

open ClaimGrind.Domain
open ClaimGrind.Domain.ResultFlow
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    family
        "case.reinstate"
        ActSubject.Case
        false
        ActFamily.Stewardship
        Consequence.Stewardship
        [ Capability.Steward ]
        [ operation; caseTarget; revision; required (target InputTarget.Reason) ]

let private capability = List.exactlyOne declaration.Capabilities

type private Command = { Reason: Reason }

let private parse admit inputs =
    Parsing.scalar InputTarget.Reason (Reason.parse >> Result.bind admit) inputs
    |> Result.map (fun reason -> { Reason = reason })

let check inputs =
    Parsing.check (parse Reason.admit) inputs

let private gate (state: DecisionFacts) =
    if state.Case.Value.Lifecycle = Lifecycle.Voided then
        None
    else
        Some(FamilyRules.notOffered CaseRequirement.Voided)

let availability environment state binding =
    CaseRules.availability declaration environment state binding capability gate

let decide (context: TaskContext) environment (state: DecisionFacts option) binding inputs =
    let parsed =
        parse (DecisionContext.admitNewValue context.Decision Reason.admit) inputs

    match state, binding with
    | Some state, Binding.Case _ ->
        result {
            do!
                CaseRules.admitInputs parsed context environment state binding capability
                |> Parsing.reject

            let! command = parsed |> Parsing.reject

            do! CaseRules.checkState gate state

            return
                [
                    CaseRules.changeWithDisposition
                        context
                        state
                        { state.Case.Value with
                            Lifecycle = Lifecycle.Active
                        }
                        (Some(CaseDisposition.Reinstated command.Reason))
                ]
        }
        |> Result.map (TaskContext.changes context)
    | _ -> Error(Rejection.Refused FamilyRules.unavailable)

let decideRetained context environment state binding (_: InputMap) =
    CaseRules.retained context environment state binding capability gate (fun value ->
        { value with
            Lifecycle = Lifecycle.Active
        })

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
