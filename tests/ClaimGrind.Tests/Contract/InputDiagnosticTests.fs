module ClaimGrind.Tests.InputDiagnosticTests

open ClaimGrind.Cli

open System
open System.Text
open System.Text.Json.Nodes
open Expecto
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification

let private principal () =
    for kind in [ PrincipalKind.Human; PrincipalKind.Service ] do
        Expect.isOk
            (PrincipalKey.ofKind kind "https://issuer.example/" "synthetic")
            "Valid authored principal"

        for issuer, subject, target, issue in
            [
                "", "", InputTarget.PrincipalIssuer, Violation.TextRequired
                "https://issuer.example/", "", InputTarget.PrincipalSubject, Violation.TextRequired
                "secret-canary", "synthetic", InputTarget.PrincipalIssuer, Violation.PrincipalFormat
            ] do
            let expected =
                if issuer = "" && subject = "" then
                    [
                        {
                            Target = InputTarget.PrincipalIssuer
                            Row = None
                            Violation = Violation.TextRequired
                        }
                        {
                            Target = InputTarget.PrincipalSubject
                            Row = None
                            Violation = Violation.TextRequired
                        }
                    ]
                else
                    [
                        {
                            Target = target
                            Violation = issue
                            Row = None
                        }
                    ]
                |> InputIssues.ofList
                |> Option.get
                |> Refusal.InvalidInput
                |> Error

            Expect.equal
                (PrincipalKey.ofKind kind issuer subject)
                expected
                "Pure admission preserves cause without input"

let private localDiagnostics () =
    for setting, name in InputDiagnostics.configurationSettings do
        for issue, token in ConfigurationIssue.all do
            let frame: ClaimGrind.Cli.FrameReply =
                {
                    Endpoint = None
                    OperationId = None
                    Delivery = DeliveryState.NotSent
                    Result = FrameResult.LocalFailure(CliFailure.ConfigurationIssue(setting, issue))
                }

            let bytes = ClaimGrind.Cli.Frames.encode frame

            Expect.equal
                (ClaimGrind.Cli.Frames.decode bytes |> Result.map CliReplies.frameFacts)
                (Ok(CliReplies.frameFacts frame))
                "Closed configuration facts survive framing"

            let text = System.Text.Encoding.UTF8.GetString bytes
            Expect.stringContains text ("\"issue\":\"" + token + "\"") "Declared issue token"
            let lines = ReplyText.configurationLines "en" false setting issue
            Expect.stringContains lines.Head name "The sentence identifies the setting"
            Expect.isFalse (lines.Head.Contains token) "The sentence uses human wording"
            Expect.stringContains lines[1] "claimgrind " "Repair command"
            Expect.equal (ClaimGrind.Cli.Frames.exitCode frame) 78 "Definite configuration failure"

[<Tests>]
let tests =
    testList
        "repairable input diagnostics"
        [
            testCase "principal admission retains deterministic closed issues" principal
            testCase "configuration diagnostics retain machine delivery semantics" localDiagnostics
        ]
