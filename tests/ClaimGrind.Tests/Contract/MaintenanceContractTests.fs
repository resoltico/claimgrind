module ClaimGrind.Tests.MaintenanceContractTests

open System.Text
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Wire
open ClaimGrind.Presentation

[<Tests>]
let tests =
    testCase "maintenance advice distinguishes valid shape from truthful availability" (fun () ->
        let read text =
            Codec.decode
                Limits.MaximumResponseBytes
                ResponseCodecs.caseAdvice
                (Encoding.UTF8.GetBytes(
                    ClaimGrind.Tests.AdviceWireFixtures.completeAdviceWire text
                ))

        let valid =
            read
                """{"acts":[],"history":"FULL","recommended":null,"maintenance":{"generation":1,"pauseId":"10000000-0000-4000-8000-000000000099"}}"""

        match valid with
        | Ok advice ->
            Expect.isEmpty advice.Acts "Paused advice offers no new register writes"

            Expect.equal
                advice.History
                HistoryAccess.Full
                "Maintenance does not invent a history restriction"

            Expect.equal advice.Maintenance.Active true "The observed operational state survives"
        | Error problem -> failtestf "Independent paused advice must decode: %A" problem

        Expect.isError
            (read
                """{"acts":["case.close"],"history":"FULL","recommended":null,"maintenance":{"generation":1,"pauseId":"10000000-0000-4000-8000-000000000099"}}""")
            "A structurally valid write offer contradicts maintenance and is rejected semantically"

        Expect.isError
            (read
                """{"acts":[],"history":"NONE","recommended":null,"maintenance":{"generation":1,"pauseId":"10000000-0000-4000-8000-000000000099","unexpected":0}}""")
            "Undeclared maintenance metadata is not accepted")
