module internal ClaimGrind.Domain.Tasks.Reminder.Create

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    family
        "reminder.create"
        ActSubject.Reminder
        true
        ActFamily.Business
        Consequence.Routine
        [ Capability.ManageCaseWork ]
        (operation :: caseTarget :: ReminderRules.planInputs)

let private capability = List.exactlyOne declaration.Capabilities

type private Command = { Plan: ReminderPlan }

let private parse admit inputs =
    ReminderRules.plan admit ReminderKind.defaultValue inputs
    |> Result.map (fun plan -> { Plan = plan })

let check inputs =
    Parsing.check (parse ReminderAction.admit) inputs

let availability environment state binding =
    FamilyRules.availability
        declaration
        environment
        state
        binding
        capability
        (FamilyRules.active true)

let decide context environment (state: DecisionFacts option) binding inputs =
    match state, binding with
    | Some state, Binding.ReminderNew _ ->
        FamilyRules.admit context environment state binding capability (FamilyRules.active true)
        |> Result.bind (fun () ->
            parse (DecisionContext.admitNewValue context.Decision ReminderAction.admit) inputs)
        |> Result.bind (fun command ->
            let id = ReminderId.ofOperationId context.Stamp.OperationId

            if Map.containsKey id state.Reminders then
                Error Refusal.IdempotencyConflict
            else
                Ok
                    [
                        ReminderRules.change
                            context
                            state
                            id
                            Revision.first
                            (ReminderValue.Available(command.Plan, ReminderHandling.Pending))
                    ])
        |> Parsing.reject
        |> Result.map (TaskContext.changes context)
    | _ -> Error(Rejection.Refused FamilyRules.unavailable)

let decideRetained context environment (state: DecisionFacts option) binding (_: InputMap) =
    match state, binding with
    | Some state, Binding.ReminderNew _ ->
        FamilyRules.admit context environment state binding capability (FamilyRules.active true)
        |> Result.bind (fun () ->
            let id = ReminderId.ofOperationId context.Stamp.OperationId

            if Map.containsKey id state.Reminders then
                Error Refusal.IdempotencyConflict
            else
                Ok
                    [
                        ReminderRules.change
                            context
                            state
                            id
                            Revision.first
                            (ReminderValue.Unavailable ReminderState.Pending)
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
            DecideRetained = decideRetained
            DecisionFactsAvailable = fun _ _ -> true
            Describe = PartDescriptions.family
        }
