module internal ClaimGrind.Domain.Tasks.Case.AmendRegistration

open ClaimGrind.Domain
open ClaimGrind.Domain.ResultFlow
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    family
        "case.amendRegistration"
        ActSubject.Case
        false
        ActFamily.Business
        Consequence.Routine
        [ Capability.Register ]
        (operation
         :: caseTarget
         :: revision
         :: group TaskInputMode.Update RecordGroup.Registration)

let private capability = List.exactlyOne declaration.Capabilities

type private Command = { Update: ValidRegistrationUpdate }

let private parse admit fields =
    CaseParsing.registrationUpdate admit fields
    |> Result.map (fun update -> { Update = update })

let check inputs =
    Parsing.check (CaseParsing.values >> parse CaseAdmission.offline) inputs

let private gate =
    CaseRules.gate true CaseRequirement.WithoutDecision (fun state ->
        state.Case.Value.Content
        |> Option.exists (fun content -> content.Finance.Decision.IsNone))

let availability environment state binding =
    let offered =
        CaseRules.availability declaration environment state binding capability gate

    let seeds =
        state
        |> Option.bind (fun state -> state.Case.Value.Content)
        |> Option.map (fun content -> CaseRules.seeds (Registration.values content.Registration))
        |> Option.defaultValue Map.empty

    { offered with
        Seeds = seeds
        Recommendation = Some 1
    }

let decide (context: TaskContext) environment (state: DecisionFacts option) binding inputs =
    let fields = CaseParsing.values inputs

    match state, binding, context.Decision.BusinessDate with
    | Some state, Binding.Case _, Some _ ->
        let before = state.Case.Value.Content
        let command = parse (CaseAdmission.fieldAdmission context.Decision before) fields

        result {
            do!
                CaseRules.admitInputs command context environment state binding capability
                |> Parsing.reject

            let! command = command |> Parsing.reject

            let! content = CaseRules.acceptedContent gate state

            let registration = RegistrationUpdate.apply command.Update content.Registration

            return
                [
                    CaseRules.change
                        context
                        state
                        { state.Case.Value with
                            Content =
                                Some
                                    { content with
                                        Registration = registration
                                    }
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
