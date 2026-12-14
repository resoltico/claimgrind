module ClaimGrind.Tests.Tasks.CaseDecideTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Tests.TaskBuilders

module Decide = ClaimGrind.Domain.Tasks.Case.Decide
module Revise = ClaimGrind.Domain.Tasks.Case.ReviseDecision

let private revise =
    match Revise.task with
    | ClaimGrind.Domain.Tasks.Task.Family task -> task
    | _ -> failtest "A decision revision must be a case task."

[<Tests>]
let tests =
    testList
        "task case.decide"
        [
            testCase
                "revision can change payable currency and later withdraw without losing entries"
                (fun () ->
                    let state = decided () |> pay 3 "2026-02-02" "25.50"

                    let after =
                        revise.Decide
                            (context 4)
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            (caseBinding state)
                            (decisionInputs "2026-02-01" "1000" "USD")
                        |> accepted
                        |> apply state

                    let finance = after.Case.Value.Content.Value.Finance

                    Expect.equal
                        (ClaimGrind.TestSupport.CaseFixtures.netPaid "EUR" finance)
                        "25.5"
                        "Original currency remains"

                    Expect.equal
                        (CaseProgress.ofFinancial finance)
                        CaseProgress.Decided
                        "USD is unpaid"

                    let withdrawn =
                        ClaimGrind.Domain.Tasks.Case.WithdrawDecision.decide
                            (context 5)
                            environment
                            (Some(DecisionFacts.fromReplay after))
                            (caseBinding after)
                            InputMap.empty
                        |> accepted
                        |> apply after

                    Expect.equal
                        withdrawn.Payments
                        state.Payments
                        "Decision operations preserve every entry"

                    Expect.isNone withdrawn.Case.Value.Content.Value.Finance.Decision "Withdrawn")
            testCase
                "revision keeps an omitted basis, accepts an explicit clear and refuses no changes"
                (fun () ->
                    let opened = family ()
                    let basis = TaskInputId.Target(InputTarget.Field BusinessField.DecisionBasis)
                    let authored = decisionInputs "2026-02-01" "1000" "EUR"

                    let recorded =
                        Decide.decide
                            (context 2)
                            environment
                            (Some(DecisionFacts.fromReplay opened))
                            (caseBinding opened)
                            (inputs (
                                (basis, InputValue.Text "Policy section 4")
                                :: Map.toList authored.Values
                            ))
                        |> accepted
                        |> apply opened

                    let record = DecisionFacts.fromReplay recorded

                    Expect.isSome
                        (Decide.availability environment (Some record) (caseBinding recorded))
                            .Blocked
                        "Recording is offered only for an undecided open case"

                    let offer =
                        revise.Availability environment (Some record) (caseBinding recorded)

                    Expect.isNone offer.Blocked "Revision is offered after recording the decision"

                    Expect.equal
                        (Map.tryFind basis offer.Seeds)
                        (Some(InputValue.Text "Policy section 4"))
                        "Revision seeds the current basis"

                    revise.Decide
                        (context 3)
                        environment
                        (Some record)
                        (caseBinding recorded)
                        InputMap.empty
                    |> expectRefusal Refusal.NoChanges

                    let updated =
                        revise.Decide
                            (context 3)
                            environment
                            (Some record)
                            (caseBinding recorded)
                            (inputs
                                [
                                    text
                                        (InputTarget.Field BusinessField.PaymentDecisionDate)
                                        "2026-02-02"
                                ])
                        |> accepted
                        |> apply recorded

                    let decision (state: CaseFamily) =
                        state.Case.Value.Content.Value.Finance.Decision.Value

                    Expect.equal
                        (Decision.basis (decision updated) |> Option.map NoteText.format)
                        (Some "Policy section 4")
                        "An omitted basis is retained"

                    Expect.equal
                        (Decision.date (decision updated) |> CalendarDate.format)
                        "2026-02-02"
                        "The authored date is recorded"

                    let cleared =
                        revise.Decide
                            (context 4)
                            environment
                            (Some(DecisionFacts.fromReplay updated))
                            (caseBinding updated)
                            (inputs [ basis, InputValue.Null ])
                        |> accepted
                        |> apply updated

                    Expect.isNone
                        (Decision.basis (decision cleared))
                        "Null clears the optional basis"

                    Expect.equal
                        (Decision.payable (decision cleared) |> Money.format)
                        "1000"
                        "The payable amount stays recorded")
            testCase "a decision can predate receipt" (fun () ->
                let state = family ()

                let updated =
                    Decide.decide
                        (context 2)
                        environment
                        (Some(DecisionFacts.fromReplay state))
                        (caseBinding state)
                        (decisionInputs "2026-01-01" "20" "EUR")
                    |> accepted
                    |> apply state

                Expect.equal
                    (updated.Case.Value.Content
                     |> Option.bind (fun content -> content.Finance.Decision)
                     |> Option.map (Decision.date >> CalendarDate.format))
                    (Some "2026-01-01")
                    "The authored decision date survives admission")
            testCase "malformed syntax keeps complete input advice ahead of stale state" (fun () ->
                let state = decided ()

                let issues =
                    Decide.decide
                        (context 3)
                        environment
                        (Some(DecisionFacts.fromReplay state))
                        (Binding.Case(target state, Revision.zero))
                        (decisionInputs "not-a-date" "bad-money" "EUR")
                    |> expectInputs

                Expect.equal
                    (issues |> List.map _.Input)
                    [
                        TaskInputId.Target(InputTarget.Field BusinessField.PaymentDecisionDate)
                        TaskInputId.Target(InputTarget.Field BusinessField.PayableAmount)
                    ]
                    "Both malformed controls survive the stale revision"

                Decide.decide
                    (context 3)
                    environment
                    (Some(DecisionFacts.fromReplay state))
                    (Binding.Case(target state, Revision.zero))
                    (decisionInputs "2026-11-16" "1000" "EUR")
                |> expectRefusal (Refusal.revisionConflict state.Case.Revision))
            testCase
                "claim and payable currencies are independent and zero does not invent a payment"
                (fun () ->
                    let state = family ()

                    let after =
                        Decide.decide
                            (context 2)
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            (caseBinding state)
                            (decisionInputs "2026-02-01" "1500" "USD")
                        |> accepted
                        |> apply state

                    let content = after.Case.Value.Content |> Option.get

                    Expect.equal
                        (Money.currency (Registration.claimed content.Registration |> Option.get))
                        "EUR"
                        "The original claim is unchanged"

                    Expect.equal
                        (content.Finance.Decision
                         |> Option.map (Decision.payable >> Money.currency))
                        (Some "USD")
                        "Decision currency is its own fact"

                    let zero =
                        Decide.decide
                            (context 2)
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            (caseBinding state)
                            (decisionInputs "2026-02-01" "0" "EUR")
                        |> accepted
                        |> apply state

                    let finance = zero.Case.Value.Content |> Option.get |> _.Finance
                    Expect.equal finance.PaymentCount 0L "No fictitious transfer"
                    Expect.isTrue finance.CurrencyTotals.IsEmpty "No invented payment totals"
                    Expect.isEmpty zero.Payments "No payment part is created")
            testCase
                "decision-date reaffirmation survives rollback but a changed or withdrawn date is new"
                (fun () ->
                    let state = decided ()
                    let originalContext = context 3

                    let early =
                        { originalContext with
                            Decision =
                                { originalContext.Decision with
                                    BusinessDate = Some(System.DateOnly(2026, 1, 15))
                                }
                        }

                    let after =
                        revise.Decide
                            early
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            (caseBinding state)
                            (decisionInputs "2026-02-01" "1200" "EUR")
                        |> accepted
                        |> apply state

                    Expect.equal
                        (after.Case.Value.Content
                         |> Option.bind (fun content -> content.Finance.Decision)
                         |> Option.map (Decision.date >> CalendarDate.format))
                        (Some "2026-02-01")
                        "Accepted date retained"

                    let changed =
                        revise.Decide
                            early
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            (caseBinding state)
                            (decisionInputs "2026-02-02" "1200" "EUR")
                        |> expectInputs

                    Expect.isTrue
                        (changed
                         |> List.exists (fun issue -> issue.Violation = Violation.FutureDate))
                        "A different date is a new assertion"

                    let withdrawn =
                        ClaimGrind.Domain.Tasks.Case.WithdrawDecision.decide
                            (context 3)
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            (caseBinding state)
                            InputMap.empty
                        |> accepted
                        |> apply state

                    let issues =
                        Decide.decide
                            early
                            environment
                            (Some(DecisionFacts.fromReplay withdrawn))
                            (caseBinding withdrawn)
                            (decisionInputs "2026-02-01" "1000" "EUR")
                        |> expectInputs

                    Expect.isTrue
                        (issues
                         |> List.exists (fun issue -> issue.Violation = Violation.FutureDate))
                        "Withdrawal does not leave a date reaffirmation exemption")
        ]
