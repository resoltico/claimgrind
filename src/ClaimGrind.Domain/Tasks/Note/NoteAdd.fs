module internal ClaimGrind.Domain.Tasks.Note.Add

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    familyWithReview
        "note.add"
        ActSubject.Note
        true
        ActFamily.Business
        Consequence.Routine
        TaskReview.Implicit
        [ Capability.ManageCaseWork ]
        [ operation; caseTarget; required (target InputTarget.NoteText) ]

let private capability = List.exactlyOne declaration.Capabilities

type private Command = { Text: NoteText }

let private parse admit inputs =
    Parsing.scalar InputTarget.NoteText (NoteText.parse >> Result.bind admit) inputs
    |> Result.map (fun text -> { Text = text })

let check inputs =
    Parsing.check (parse NoteText.admit) inputs

let availability environment state binding =
    FamilyRules.availability
        declaration
        environment
        state
        binding
        capability
        (FamilyRules.active false)

let decide context environment (state: DecisionFacts option) binding inputs =
    match state, binding with
    | Some state, Binding.NoteNew _ ->
        FamilyRules.admit context environment state binding capability (FamilyRules.active false)
        |> Result.bind (fun () ->
            parse (DecisionContext.admitNewValue context.Decision NoteText.admit) inputs)
        |> Result.bind (fun command ->
            let id = NoteId.ofOperationId context.Stamp.OperationId

            if Map.containsKey id state.Notes then
                Error Refusal.IdempotencyConflict
            else
                Ok
                    [
                        FamilyRules.change
                            context
                            state.Id
                            (NoteId.value id)
                            Revision.first
                            (PartValue.Note
                                {
                                    Removed = false
                                    Text = Some command.Text
                                })
                    ])
        |> Parsing.reject
        |> Result.map (TaskContext.changes context)
    | _ -> Error(Rejection.Refused FamilyRules.unavailable)

let decideRetained context environment (state: DecisionFacts option) binding (_: InputMap) =
    match state, binding with
    | Some state, Binding.NoteNew _ ->
        FamilyRules.admit context environment state binding capability (FamilyRules.active false)
        |> Result.bind (fun () ->
            let id = NoteId.ofOperationId context.Stamp.OperationId

            if Map.containsKey id state.Notes then
                Error Refusal.IdempotencyConflict
            else
                Ok
                    [
                        FamilyRules.change
                            context
                            state.Id
                            (NoteId.value id)
                            Revision.first
                            (PartValue.Note { Removed = false; Text = None })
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
