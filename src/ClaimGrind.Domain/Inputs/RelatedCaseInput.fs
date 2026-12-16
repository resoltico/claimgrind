namespace ClaimGrind.Domain.Inputs

open ClaimGrind.Domain

module GrantScopeInput =
    let parse values =
        match Map.tryFind TaskInputId.Scope values with
        | Some(InputValue.GrantScope scope) -> Ok scope
        | _ -> Error(Parsing.issue InputTarget.Scope Violation.ChoiceRequired)

module RelatedCaseInput =
    let selector (inputs: InputMap) =
        match Map.tryFind (TaskInputId.Target InputTarget.LinkTarget) inputs.Values with
        | Some(InputValue.RelatedCase selector) -> Ok selector
        | _ -> Error(Parsing.issue InputTarget.LinkTarget Violation.RelatedCaseRequired)
