module ClaimGrind.Tests.Tasks.CaseWithdrawDecisionTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Tests.TaskBuilders

module Withdraw = ClaimGrind.Domain.Tasks.Case.WithdrawDecision

[<Tests>]
let tests =
    testList
        "task case.withdrawDecision"
        [
            testCase
                "withdrawal preserves registration and clears only an unpaid decision"
                (fun () ->
                    let state = decided ()

                    let after =
                        Withdraw.decide
                            (context 3)
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            (caseBinding state)
                            InputMap.empty
                        |> accepted
                        |> apply state

                    let content = after.Case.Value.Content |> Option.get
                    Expect.isNone content.Finance.Decision "Undecided again"

                    Expect.equal
                        content.Registration
                        (state.Case.Value.Content |> Option.get).Registration
                        "Registration is unchanged"

                    Expect.equal content.Finance.PaymentCount 0L "No payments fabricated")
            testCase "missing decisions refuse withdrawal" (fun () ->
                let state = family ()

                Withdraw.decide
                    (context 4)
                    environment
                    (Some(DecisionFacts.fromReplay state))
                    (caseBinding state)
                    InputMap.empty
                |> expectRefusal (
                    Refusal.Case(CaseRefusal.NotOffered CaseRequirement.WithDecision)
                ))
        ]
