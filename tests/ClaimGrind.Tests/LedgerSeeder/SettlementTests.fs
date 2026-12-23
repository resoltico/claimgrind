module ClaimGrind.Tests.SeederSettlementTests

open System
open Expecto
open ClaimGrind.Application.Contracts
open ClaimGrind.LedgerSeeder
open ClaimGrind.TestSupport

let private receipt = ResponseExamples.receipt

[<Tests>]
let tests =
    testList
        "ledger seeder settlement"
        [
            test "an accepted operation is recorded" {
                Expect.equal
                    (Settlement.next false (ExecuteResult.Accepted receipt))
                    Settlement.Next.Recorded
                    "First send"
            }

            test "an unanchored change is sent once more after the stated delay" {
                Expect.equal
                    (Settlement.next false ExecuteResult.CommittedUnanchored)
                    (Settlement.Next.ResendAfter(TimeSpan.FromSeconds 1.))
                    "First send"

                Expect.equal
                    (Settlement.next true (ExecuteResult.AlreadyAccepted receipt))
                    Settlement.Next.Recorded
                    "The resend confirms the recorded change"
            }

            test "a change still unconfirmed after its resend, or any other reply, is unsettled" {
                for resent, outcome in
                    [
                        true, ExecuteResult.CommittedUnanchored
                        false, ExecuteResult.AlreadyAccepted receipt
                        false, ExecuteResult.OutcomeUnknown
                        true, ExecuteResult.ReceiptUnavailable
                    ] do
                    Expect.equal
                        (Settlement.next resent outcome)
                        Settlement.Next.Unsettled
                        (sprintf "%A" outcome)
            }
        ]
