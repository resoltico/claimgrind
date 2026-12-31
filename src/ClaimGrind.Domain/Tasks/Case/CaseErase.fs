module internal ClaimGrind.Domain.Tasks.Case.Erase

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    { family
          "case.erase"
          ActSubject.Case
          false
          ActFamily.Stewardship
          Consequence.Irreversible
          [ Capability.Steward ]
          [
              operation
              caseTarget
              revision
              required (target InputTarget.ErasureReviewToken) |> bound
          ] with
        RequiresErasureReview = true
    }

let private capability = List.exactlyOne declaration.Capabilities

let check (_: InputMap) = []

let private gate (state: DecisionFacts) =
    if state.Case.Value.Lifecycle = Lifecycle.Erased then
        Some(FamilyRules.notOffered CaseRequirement.NotErased)
    else
        None

let availability environment state binding =
    CaseRules.availability declaration environment state binding capability gate

let decide context environment (state: DecisionFacts option) binding (_: InputMap) =
    match state, binding with
    | Some state, Binding.CaseErase(_, _, review) ->
        CaseRules.admit context environment state binding capability gate
        |> Result.bind (fun () ->
            if
                not (
                    match review with
                    | ErasureReview.Accepted(sequence, _) -> sequence = state.Sequence
                    | ErasureReview.Token _ -> false
                )
            then
                Error(Refusal.Case CaseRefusal.FamilyChanged)
            else
                let value =
                    { state.Case.Value with
                        Lifecycle = Lifecycle.Erased
                        Content = None
                        Handling = Handling.clearNote state.Case.Value.Handling
                    }

                Ok
                    [
                        { CaseRules.change context state value with
                            Erases = Some(CompartmentOwner.Family state.Id)
                        }
                    ])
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
            DecideRetained = decide
            DecisionFactsAvailable = fun _ _ -> true
            Describe = PartDescriptions.family
        }
