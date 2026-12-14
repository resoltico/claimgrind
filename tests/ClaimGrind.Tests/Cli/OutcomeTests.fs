module ClaimGrind.Tests.Cli.OutcomeTests

open ClaimGrind.CommandLine

open System
open System.Text
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

[<Tests>]
let tests =
    testList
        "shared public outcomes"
        [
            testCase "common outcomes retain exit and repair semantics" (fun () ->
                for outcome, number, action in
                    [
                        Outcome.Succeeded(), 0, RecommendedAction.NoneRequired
                        Outcome.Rejected Refusal.InvalidCursor, 2, RecommendedAction.ReadCurrent
                        Outcome.Failed CoreFault.StoreUnavailable, 3, RecommendedAction.RetrySafe
                    ] do
                    Expect.equal
                        (OutcomePresentation.classify outcome
                         |> ClaimGrind.Cli.ReplyExitCode.ofKind
                         |> ExitCode.value)
                        number
                        "Public exit commitment"

                    Expect.equal
                        (OutcomePresentation.recommendedAction outcome)
                        action
                        "Repair action follows the same common outcome")
            testCase
                "unknown execute delivery retains its separate wire tag and exit four"
                (fun () ->
                    let operationId = Guid.Parse "10000000-0000-7000-8000-000000000001"

                    let value =
                        {
                            ExecuteReply.OperationId = operationId
                            Outcome = ExecuteResult.OutcomeUnknown
                        }

                    let encoded = Codec.encode ReplyCodecs.execute value |> Encoding.UTF8.GetString

                    Expect.equal
                        encoded
                        """{"operationId":"10000000-0000-7000-8000-000000000001","outcome":{"kind":"OUTCOME_UNKNOWN","data":null}}"""
                        "Unknown delivery is never encoded as a known failure"

                    Expect.equal
                        (OutcomePresentation.classifyExecute value.Outcome
                         |> ClaimGrind.Cli.ReplyExitCode.ofKind
                         |> ExitCode.value)
                        4
                        "Unknown delivery keeps its recovery exit"

                    Expect.equal
                        ((OutcomePresentation.classifyExecute (
                            ExecuteResult.Failed CoreFault.StoreUnavailable
                         ))
                         |> ClaimGrind.Cli.ReplyExitCode.ofKind
                         |> ExitCode.value)
                        3
                        "A known failure has a different exit")
        ]
