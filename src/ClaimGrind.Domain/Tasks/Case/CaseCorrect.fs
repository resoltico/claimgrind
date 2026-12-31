module internal ClaimGrind.Domain.Tasks.Case.Correct

open ClaimGrind.Domain
open ClaimGrind.Domain.ResultFlow
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    family
        "case.correct"
        ActSubject.Case
        false
        ActFamily.Business
        Consequence.Routine
        [
            Access.correctionCapability RecordGroup.Registration
            Access.correctionCapability RecordGroup.Decision
        ]
        (operation
         :: caseTarget
         :: revision
         :: optional (target (InputTarget.Group RecordGroup.Decision))
         :: []
         @ group TaskInputMode.Update RecordGroup.Registration
         @ group TaskInputMode.Update RecordGroup.Decision)

[<RequireQualifiedAccess>]
type private DecisionChoice =
    | Keep
    | Update of ValidDecisionUpdate
    | Clear

type private Command =
    {
        Registration: ValidRegistrationUpdate
        Decision: DecisionChoice
    }

let private decisionInput = target (InputTarget.Group RecordGroup.Decision)

let private hasFields group (inputs: InputMap) =
    BusinessField.ofGroup group
    |> List.exists (fun field -> Map.containsKey (Parsing.field field) inputs.Values)

let private parse admit (inputs: InputMap) fields =
    let registration = CaseParsing.registrationUpdate admit fields

    let decision =
        match Map.tryFind decisionInput inputs.Values with
        | None when hasFields RecordGroup.Decision inputs ->
            CaseParsing.decisionUpdate admit fields |> Result.map DecisionChoice.Update
        | None -> Ok DecisionChoice.Keep
        | Some(InputValue.Text "CLEAR") when not (hasFields RecordGroup.Decision inputs) ->
            Ok DecisionChoice.Clear
        | Some _ ->
            Error(
                Refusal.invalidInput (
                    InputTarget.Group RecordGroup.Decision,
                    Violation.UpdateRequired
                )
            )

    Admission.map2
        (fun registration decision ->
            {
                Registration = registration
                Decision = decision
            })
        registration
        decision

let check inputs =
    Parsing.check
        (fun inputs -> parse CaseAdmission.offline inputs (CaseParsing.values inputs))
        inputs

let private gate =
    CaseRules.gate false CaseRequirement.ClosedOrDecided (fun state ->
        state.Case.Value.Status = CaseStatus.Closed
        || (state.Case.Value.Content
            |> Option.exists (fun content -> content.Finance.Decision.IsSome)))

let private canFor principal access id capability =
    FamilyRules.permissionFor principal access (Scope.Case id) capability
    |> Result.isOk

let private anyPermissionFor principal access id =
    if
        canFor principal access id Capability.Register
        || canFor principal access id Capability.Decide
    then
        Ok()
    else
        FamilyRules.permissionFor principal access (Scope.Case id) Capability.Register

let private permissionsFor principal access id (inputs: InputMap) =
    anyPermissionFor principal access id
    |> Result.bind (fun () ->
        [
            if hasFields RecordGroup.Registration inputs then
                yield
                    FamilyRules.permissionFor principal access (Scope.Case id) Capability.Register
            if
                hasFields RecordGroup.Decision inputs
                || Map.containsKey decisionInput inputs.Values
            then
                yield FamilyRules.permissionFor principal access (Scope.Case id) Capability.Decide
        ]
        |> Admission.collect)

let private can (environment: FamilyEnvironment) (state: DecisionFacts) capability =
    canFor environment.RequesterPrincipal environment.Requester state.Id capability

let private anyPermission (environment: FamilyEnvironment) (state: DecisionFacts) =
    anyPermissionFor environment.RequesterPrincipal environment.Requester state.Id

let private permissions (environment: FamilyEnvironment) (state: DecisionFacts) inputs =
    permissionsFor environment.RequesterPrincipal environment.Requester state.Id inputs

let availability environment state binding =
    let offered =
        CaseRules.availability
            declaration
            environment
            state
            binding
            Capability.ReadCase
            (fun state ->
                match anyPermission environment state with
                | Error refusal -> Some refusal
                | Ok() -> gate state)

    match state with
    | None -> offered
    | Some state ->
        let canRegistration = can environment state Capability.Register
        let content = state.Case.Value.Content

        let canDecision =
            can environment state Capability.Decide
            && (content |> Option.exists (fun facts -> facts.Finance.Decision.IsSome))

        let editable =
            offered.Editable
            |> List.filter (function
                | TaskInputId.Target(InputTarget.Group RecordGroup.Decision) -> canDecision
                | TaskInputId.Target(InputTarget.Field field) ->
                    match (BusinessField.describe field).Group with
                    | Some RecordGroup.Registration -> canRegistration
                    | Some RecordGroup.Decision -> canDecision
                    | _ -> true
                | _ -> true)

        let seeds =
            content
            |> Option.map (fun content ->
                CaseRules.seeds (
                    CaseFields.groupValues content.Registration content.Finance.Decision
                ))
            |> Option.defaultValue Map.empty

        { offered with
            Recommendation =
                if state.Case.Value.Status = CaseStatus.Opened then
                    Some 2
                else
                    None
            Editable = editable
            Seeds = seeds
            Choices =
                if canDecision then
                    Map.ofList
                        [
                            decisionInput,
                            [ CorrectionGroupAction.token CorrectionGroupAction.Clear ]
                        ]
                else
                    Map.empty
        }

let private apply (before: CaseContent) command =
    let registration = RegistrationUpdate.apply command.Registration before.Registration

    let decision =
        match command.Decision, before.Finance.Decision with
        | DecisionChoice.Keep, current -> Ok current
        | _, None -> Error(Refusal.Case CaseRefusal.CorrectionRequiresExistingValue)
        | DecisionChoice.Clear, Some _ -> Ok None
        | DecisionChoice.Update update, Some current ->
            Ok(Some(DecisionUpdate.apply update current))

    decision
    |> Parsing.reject
    |> Result.bind (fun decision ->
        let after =
            {
                Registration = registration
                Finance = FinancialPosition.withDecision decision before.Finance
            }

        TaskChanges.requireEffect (after <> before)
        |> Result.map (fun () -> after)
        |> Result.mapError Rejection.ofRefusal)

let decide (context: TaskContext) environment (state: DecisionFacts option) binding inputs =
    let fields = CaseParsing.values inputs

    match state, binding, context.Decision.BusinessDate with
    | Some state, Binding.Case _, Some _ ->
        let before = state.Case.Value.Content

        let command =
            parse (CaseAdmission.fieldAdmission context.Decision before) inputs fields

        result {
            do!
                CaseRules.admitInputsWithPermission
                    command
                    context
                    environment
                    state
                    binding
                    (permissions environment state inputs)
                |> Parsing.reject

            let! command = command |> Parsing.reject

            let! content = CaseRules.acceptedContent gate state
            let! after = apply content command

            return
                [
                    CaseRules.change
                        context
                        state
                        { state.Case.Value with
                            Content = Some after
                        }
                ]
        }
        |> Result.map (TaskContext.changes context)
    | _, _, None -> Error(Rejection.InvalidState RecordViolation.InvalidSubjectState)
    | _ -> Error(Rejection.Refused FamilyRules.unavailable)

let decideRetained context environment (state: DecisionFacts option) binding (_: InputMap) =
    match state, binding with
    | Some state, Binding.Case _ ->
        FamilyRules.admitPermission
            context
            environment
            state
            binding
            (anyPermission environment state)
            (fun state -> CaseRules.reviewed binding state (FamilyRules.active false))
        |> Parsing.reject
        |> Result.map (fun () ->
            [ CaseRules.change context state { state.Case.Value with Content = None } ])
        |> Result.map (TaskContext.changes context)
    | _ -> Error(Rejection.Refused FamilyRules.unavailable)

let task =
    Task.Family
        {
            Declaration = declaration
            Authorize =
                fun principal access caseId inputs ->
                    match caseId with
                    | Some id -> permissionsFor principal access id inputs
                    | None -> Error FamilyRules.unavailable
            Check = check
            Availability = availability
            Plan = decide
            DecideRetained = decideRetained
            DecisionFactsAvailable = CaseRules.contentAvailable
            Describe = PartDescriptions.family
        }
