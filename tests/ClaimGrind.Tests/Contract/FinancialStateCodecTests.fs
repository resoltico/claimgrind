module ClaimGrind.Tests.FinancialStateCodecTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.TestSupport

[<Tests>]
let progressWire =
    testCase "all four derived payment states use bounded financial wire facts" (fun () ->
        let decision =
            ClaimGrind.TestSupport.CaseFixtures.decision
                ClaimGrind.TestSupport.DomainInputs.decision

        let entry amount =
            CaseFixtures.paymentEntry
                (System.Guid.Parse "10000000-0000-7000-8000-000000000003")
                (DomainInputs.paymentFrom [ BusinessField.PaidAmount, amount ])

        for finance, decided, count in
            [
                FinancialPosition.undecided, false, 0L
                CaseFixtures.finance (Some decision) [], true, 0L
                CaseFixtures.finance (Some decision) [ entry "100" ], true, 1L
                CaseFixtures.finance (Some decision) [ entry "750" ], true, 1L
            ] do
            let fields: CaseFields =
                {
                    Handling = Handling.Open
                    Registration =
                        ClaimGrind.TestSupport.CaseFixtures.registration
                            ClaimGrind.TestSupport.DomainInputs.registration
                    Finance = finance
                }

            let codec = ClaimGrind.Wire.ResponseCodecs.caseFields
            let value = codec.Write fields

            let financial = ClaimGrind.Json.JsonValue.tryMember "finance" value |> Option.get

            Expect.equal
                (ClaimGrind.Json.JsonValue.tryMember "decision" financial
                 <> Some ClaimGrind.Json.JsonValue.Null)
                decided
                "Decision is present exactly in decided/paid states"

            Expect.equal
                (ClaimGrind.Json.JsonValue.tryMember "paymentCount" financial)
                (Some(ClaimGrind.Json.JsonValue.Integer count))
                "The bounded count is retained"

            for retired in [ "payments"; "progress" ] do
                Expect.isNone
                    (ClaimGrind.Json.JsonValue.tryMember retired value)
                    "Full entry arrays and contradictory progress tags are absent"

            Expect.equal
                (codec.Read "$" value)
                (Ok fields)
                "All four states decode without losing their admitted structure")
