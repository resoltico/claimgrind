module internal ClaimGrind.Domain.Tasks.Case.CorrectPayment

open ClaimGrind.Domain
open ClaimGrind.Domain.ResultFlow
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    { family
          "case.correctPayment"
          ActSubject.Case
          false
          ActFamily.Business
          Consequence.Routine
          [ Capability.RecordPayment ]
          (operation
           :: caseTarget
           :: (required (target InputTarget.PaymentId) |> bound)
           :: (independentGroup TaskInputMode.Update RecordGroup.Payment
               @ [
                   TaskInputDeclaration.create
                       TaskInputMode.Update
                       (target InputTarget.PaymentDirection)
                   { TaskInputDeclaration.create
                         TaskInputMode.Update
                         (target InputTarget.PaymentReference) with
                       Clearable = true
                   }
                   { TaskInputDeclaration.create
                         TaskInputMode.Update
                         (target InputTarget.PaymentPayee) with
                       Clearable = true
                       RetainedChoiceLabel = Some "label.keepCurrentSelection"
                   }
               ])) with
        ActivitySubject = ActivitySubjectKind.Payment
        Selection =
            Some
                {
                    PromptId = "task.case.correctPayment.selectionPrompt"
                    From = "case.payments"
                }
    }

let private capability = Capability.RecordPayment

let private requiredUpdate input parse inputs =
    Parsing.workValue input parse inputs
    |> Result.bind (function
        | WorkValue.Clear ->
            Error(
                Parsing.issue
                    input
                    (if input = InputTarget.PaymentDirection then
                         Violation.ChoiceRequired
                     else
                         Violation.TextRequired)
            )
        | WorkValue.Keep -> Ok None
        | WorkValue.Set value -> Ok(Some value))

let private parse admitDate admitReference previousMoney inputs =
    let date =
        requiredUpdate
            (InputTarget.Field BusinessField.PaymentDate)
            (CalendarDate.parse >> Result.bind admitDate)
            inputs

    let amount =
        requiredUpdate
            (InputTarget.Field BusinessField.PaidAmount)
            (Amount.parse >> Result.bind PaymentAmount.validate)
            inputs

    let currency =
        requiredUpdate (InputTarget.Field BusinessField.PaidCurrency) Currency.parse inputs

    let money =
        Admission.map2 (fun amount currency -> amount, currency) amount currency
        |> Result.bind (fun (amount, currency) ->
            let amount =
                Option.orElseWith (fun () -> Option.map Money.amount previousMoney) amount

            let currency =
                Option.orElseWith (fun () -> Option.map Money.currencyValue previousMoney) currency

            match amount, currency with
            | Some amount, Some currency ->
                Money.create amount currency
                |> Parsing.at (InputTarget.Field BusinessField.PaidAmount)
                |> Result.map Some
            | _ -> Ok None)

    let direction =
        requiredUpdate InputTarget.PaymentDirection RecordPayment.parseDirection inputs

    let reference =
        Parsing.workValue
            InputTarget.PaymentReference
            (Identifier.parse >> Result.bind admitReference)
            inputs

    let payee =
        Parsing.workValue InputTarget.PaymentPayee RecordPayment.parsePayee inputs

    Admission.map2
        (fun money details -> money, details)
        (Admission.map2 (fun date money -> date, money) date money)
        (Admission.map2
            (fun direction (reference, payee) -> direction, reference, payee)
            direction
            (Admission.map2 (fun reference payee -> reference, payee) reference payee))

let check = Parsing.check (parse Ok Identifier.admit None)

let private apply update original =
    match update with
    | WorkValue.Keep -> original
    | WorkValue.Clear -> None
    | WorkValue.Set value -> Some value

let private replace entry ((date, money), (direction, reference, payee)) =
    PaymentEntry.create
        (PaymentEntry.id entry)
        (defaultArg direction (PaymentEntry.direction entry))
        (defaultArg money (PaymentEntry.money entry))
        (defaultArg date (PaymentEntry.date entry))
        (apply reference (PaymentEntry.reference entry))
        (apply payee (PaymentEntry.payee entry))
    |> Result.defaultWith invalidOp

let private gate =
    CaseRules.gate false CaseRequirement.WithPayment (fun state ->
        state.Case.Value.Content
        |> Option.exists (fun content -> content.Finance.PaymentCount > 0L))
    |> CaseRules.writable

let availability environment state binding =
    FamilyRules.availability declaration environment state binding capability gate

let private selected (state: DecisionFacts) id =
    match Map.tryFind id state.Payments with
    | Some part when not part.Value.Removed && Revision.value part.Revision < Revision.Maximum ->
        Ok part
    | Some part when not part.Value.Removed ->
        Error(Rejection.InvalidState RecordViolation.InvalidRevisionSequence)
    | _ -> Error(Rejection.Refused(Refusal.Case CaseRefusal.PaymentNotFound))

let decide context environment (state: DecisionFacts option) binding inputs =
    match state, binding, context.Decision.BusinessDate with
    | Some state, Binding.CasePayment(_, id), Some today ->
        let part = selected state id
        let prior = part |> Result.toOption |> Option.bind _.Value.Entry

        let admitDate date =
            if prior |> Option.exists (fun entry -> date = PaymentEntry.date entry) then
                Ok date
            else
                DecisionContext.admitNewValue context.Decision (CalendarDate.admit today) date

        let updates =
            parse
                admitDate
                (DecisionContext.admitNewValue context.Decision Identifier.admit)
                (Option.map PaymentEntry.money prior)
                inputs

        result {
            do!
                FamilyRules.admit context environment state binding capability (fun _ -> None)
                |> Parsing.reject

            let! before = CaseRules.acceptedContent gate state

            let! part = part

            let! entry =
                part.Value.Entry
                |> Option.map Ok
                |> Option.defaultValue (
                    Error(Rejection.InvalidState RecordViolation.InvalidPaymentState)
                )

            let! updates = updates |> Parsing.reject
            let replacement = replace entry updates

            // Replacing an identical payment would still remove one part and record a new ID.
            do!
                if replacement = entry then
                    Error(Rejection.Refused(Refusal.NoChanges))
                else
                    Ok()

            do!
                if PaymentEntry.payee replacement = PaymentEntry.payee entry then
                    Ok()
                else
                    RecordPayment.admitPayee state (PaymentEntry.payee replacement)

            do!
                if Map.containsKey context.Stamp.OperationId state.Payments then
                    Error(Rejection.Refused Refusal.IdempotencyConflict)
                else
                    Ok()

            let! removed =
                FinancialPosition.remove entry before.Finance
                |> Result.mapError (fun _ ->
                    Rejection.InvalidState RecordViolation.InvalidPaymentState)

            let recorded = PaymentEntry.withId context.Stamp.OperationId replacement

            let! finance =
                FinancialPosition.add recorded removed |> Result.mapError RecordPayment.failure

            return
                [
                    FamilyRules.change
                        context
                        state.Id
                        (OperationId.value id)
                        (Revision.successor part.Revision)
                        (PartValue.Payment { Removed = true; Entry = Some entry })
                    FamilyRules.change
                        context
                        state.Id
                        (OperationId.value context.Stamp.OperationId)
                        Revision.first
                        (PartValue.Payment
                            {
                                Removed = false
                                Entry = Some recorded
                            })
                    CaseRules.change
                        context
                        state
                        { state.Case.Value with
                            Content = Some { before with Finance = finance }
                        }
                ]
        }
        |> Result.map (TaskContext.changes context)
    | _, _, None -> Error(Rejection.InvalidState RecordViolation.InvalidSubjectState)
    | _ -> Error(Rejection.Refused FamilyRules.unavailable)

let decideRetained context environment (state: DecisionFacts option) binding (_: InputMap) =
    match state, binding with
    | Some state, Binding.CasePayment(_, id) ->
        result {
            do!
                FamilyRules.admit
                    context
                    environment
                    state
                    binding
                    capability
                    (CaseRules.writable (FamilyRules.active false))
                |> Parsing.reject

            let! part = selected state id

            return
                [
                    FamilyRules.change
                        context
                        state.Id
                        (OperationId.value id)
                        (Revision.successor part.Revision)
                        (PartValue.Payment { Removed = true; Entry = None })
                    FamilyRules.change
                        context
                        state.Id
                        (OperationId.value context.Stamp.OperationId)
                        Revision.first
                        (PartValue.Payment { Removed = false; Entry = None })
                    CaseRules.change context state { state.Case.Value with Content = None }
                ]
        }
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
            DecisionFactsAvailable = RemovePayment.decisionFactsAvailable
            Describe = PartDescriptions.family
        }
