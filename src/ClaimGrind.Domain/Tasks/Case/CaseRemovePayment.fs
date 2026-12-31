module internal ClaimGrind.Domain.Tasks.Case.RemovePayment

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    { family
          "case.removePayment"
          ActSubject.Case
          false
          ActFamily.Business
          Consequence.Routine
          [ Capability.RecordPayment ]
          [ operation; caseTarget; required (target InputTarget.PaymentId) |> bound ] with
        ActivitySubject = ActivitySubjectKind.Payment
        Selection =
            Some
                {
                    PromptId = "task.case.removePayment.selectionPrompt"
                    From = "case.payments"
                }
    }

let private capability = List.exactlyOne declaration.Capabilities

type private Command = { PaymentId: OperationId }
let check (_: InputMap) = []

let private gate =
    CaseRules.gate false CaseRequirement.WithPayment (fun state ->
        state.Case.Value.Content
        |> Option.exists (fun content -> content.Finance.PaymentCount > 0L))
    |> CaseRules.writable

let availability environment state binding =
    FamilyRules.availability declaration environment state binding capability gate

let decide context environment (state: DecisionFacts option) binding (_: InputMap) =
    match state, binding with
    | Some state, Binding.CasePayment(_, id) ->
        let command = { PaymentId = id }

        FamilyRules.admit context environment state binding capability gate
        |> Parsing.reject
        |> Result.bind (fun () -> CaseRules.content state)
        |> Result.bind (fun before ->
            match Map.tryFind command.PaymentId state.Payments with
            | None -> Error(Rejection.Refused(Refusal.Case CaseRefusal.PaymentNotFound))
            | Some part when part.Value.Removed ->
                Error(Rejection.Refused(Refusal.Case CaseRefusal.PaymentNotFound))
            | Some part ->
                match part.Value.Entry with
                | None -> Error(Rejection.InvalidState RecordViolation.InvalidPaymentState)
                | Some entry ->
                    if Revision.value part.Revision = Revision.Maximum then
                        Error(Rejection.InvalidState RecordViolation.InvalidRevisionSequence)
                    else
                        FinancialPosition.remove entry before.Finance
                        |> Result.mapError (fun _ ->
                            Rejection.InvalidState RecordViolation.InvalidPaymentState)
                        |> Result.map (fun finance ->
                            [
                                FamilyRules.change
                                    context
                                    state.Id
                                    (OperationId.value id)
                                    (Revision.successor part.Revision)
                                    (PartValue.Payment { Removed = true; Entry = Some entry })
                                CaseRules.change
                                    context
                                    state
                                    { state.Case.Value with
                                        Content = Some { before with Finance = finance }
                                    }
                            ]))
        |> Result.map (TaskContext.changes context)
    | _ -> Error(Rejection.Refused FamilyRules.unavailable)

let decisionFactsAvailable (state: DecisionFacts option) (_: Binding) =
    state
    |> Option.forall (fun state ->
        state.Case.Value.Content.IsSome
        && (state.Payments
            |> Map.forall (fun _ part -> part.Value.Removed || part.Value.Entry.IsSome)))

let decideRetained context environment (state: DecisionFacts option) binding (_: InputMap) =
    match state, binding with
    | Some state, Binding.CasePayment(_, id) ->
        FamilyRules.admit
            context
            environment
            state
            binding
            capability
            (CaseRules.writable (FamilyRules.active false))
        |> Parsing.reject
        |> Result.bind (fun () ->
            match Map.tryFind id state.Payments with
            | Some payment when
                not payment.Value.Removed && Revision.value payment.Revision < Revision.Maximum
                ->
                Ok
                    [
                        FamilyRules.change
                            context
                            state.Id
                            (OperationId.value id)
                            (Revision.successor payment.Revision)
                            (PartValue.Payment { Removed = true; Entry = None })
                        CaseRules.change context state { state.Case.Value with Content = None }
                    ]
            | _ -> Error(Rejection.Refused FamilyRules.unavailable))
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
            DecisionFactsAvailable = decisionFactsAvailable
            Describe = PartDescriptions.family
        }
