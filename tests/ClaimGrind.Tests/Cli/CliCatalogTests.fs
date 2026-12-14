module ClaimGrind.Tests.CliCatalogTests

open ClaimGrind.CommandLine

open System
open System.IO
open System.Text
open System.Text.Json.Nodes
open Expecto
open ClaimGrind.Cli
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

let private commandExamples () =
    let path =
        Path.Combine(
            ClaimGrind.TestSupport.RepositoryRoot.find (),
            "tests/fixtures/cli-commands.txt"
        )

    let rows = File.ReadAllLines path

    Expect.isNonEmpty rows "CLI examples are not empty"

    for row in rows do
        let arguments = CliExamples.fromCapture row |> CliExamples.complete

        let actual =
            Grammar.prepare
                (fun () -> "11111111-2222-7333-8444-555555555555")
                (arguments @ [ "--dry-run" ])
            |> CaseBuilders.accepted

        if
            row.StartsWith("people register ", StringComparison.Ordinal)
            && row.Contains("--issuer https://id.example ", StringComparison.Ordinal)
        then
            Expect.isError
                (Frames.admit actual.Bytes)
                "The rejected issuer cannot become an executable frame"
        else
            Expect.isOk
                (Frames.admit actual.Bytes)
                ("Prepared request passes the actual endpoint codec: " + row)


let private byteLimits () =
    let emptyInput =
        """{"operationId":"11111111-2222-7333-8444-555555555555","task":"case.void","binding":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"CC-55KW-SSJ4-8HMS-G1BH-73"},"expectedRevision":1},"inputs":{"input:reason":""}}"""

    let framed reason =
        let input =
            emptyInput.Replace("\"input:reason\":\"\"", "\"input:reason\":\"" + reason + "\"")

        Encoding.UTF8.GetBytes("""{"endpoint":"operation.execute","input":""" + input + "}")

    let remaining = Limits.MaximumRequestBytes - Encoding.UTF8.GetByteCount emptyInput

    Expect.isOk
        (Frames.admit (framed (String('x', remaining))))
        "A wire request at the byte limit admits"

    for reason in [ String('x', remaining + 1); String.replicate 20_000 "😀" ] do
        Expect.isError (Frames.admit (framed reason)) "Oversized frames are refused before delivery"

    for language in LocalizationPolicy.languages do
        let maximum = Limits.MaximumRequestBytes

        let text =
            UsageText.render language [ "case"; "void" ] [ UsageError.RequestTooLarge maximum ]

        Expect.stringContains text (string maximum) "Localized limit guidance"

let private operationId = "10000000-0000-7000-8000-000000000001"

let private registration =
    ClaimGrind.TestSupport.DomainInputs.registrationWith
        [
            BusinessField.PolicyNumber, "Synthetic claimant"
            BusinessField.InsurerClaimReference, "Synthetic insurer"
            BusinessField.ClaimedAmount, "1.000"
        ]
        ClaimGrind.TestSupport.DomainInputs.registration
    |> CliExamples.registrationArguments

let private prepare args =
    Grammar.prepare (fun () -> operationId) args

let private replacement () =
    let prepared =
        prepare (
            [
                "case"
                "correct"
                "CC-DZXV-W4P3-TR4W-QN99-83"
                "--operation-id"
                operationId
                "--expected-revision"
                "1"


                "--dry-run"
            ]
            @ registration
        )
        |> Result.defaultWith (fun issues -> failtestf "Correction argv must prepare: %A" issues)

    let frame = Frames.admit prepared.Bytes |> CaseBuilders.accepted

    let request =
        OperationSubmissionCodecs.submission.Read "$" (Frames.input frame)
        |> CaseBuilders.accepted
        |> ClaimGrind.TestSupport.Submissions.command

    Expect.equal
        request.Inputs.Values[TaskInputId.Target(InputTarget.Field BusinessField.ClaimedAmount)]
        (InputValue.Text "1.000")
        "Authored amount spelling is preserved"

    Expect.equal
        request.Inputs.Values[TaskInputId.Target(InputTarget.Field BusinessField.PolicyNumber)]
        (InputValue.Text "Synthetic claimant")
        "Selected replacement fields"


[<Tests>]
let tests =
    testList
        "CLI catalog behavior"
        [
            testCase "typed CLI admits every authored command example" commandExamples
            testCase
                "opening accepts erasable identifiers and refuses an authored permanent reference"
                (fun () ->
                    let prepare operands =
                        Grammar.prepareOffline ([ "case"; "open"; "--dry-run" ] @ operands)

                    let prepared =
                        prepare [ "--policy-number"; "SYNTHETIC-EXTERNAL" ]
                        |> CaseBuilders.accepted
                        |> Option.get

                    use frame = System.Text.Json.JsonDocument.Parse prepared.Bytes
                    let input = frame.RootElement.GetProperty "input"
                    let values = input.GetProperty "inputs"

                    Expect.equal
                        (values.GetProperty("field:policyNumber").GetString())
                        "SYNTHETIC-EXTERNAL"
                        "Preserve the business identifier"

                    Expect.isFalse
                        (fst (values.TryGetProperty "field:caseReference"))
                        "The server allocates the reference"

                    Expect.isFalse
                        (fst (input.TryGetProperty "operationId"))
                        "Dry-run allocates no operation ID"

                    Expect.isError
                        (prepare [ "--case-reference"; "CC-0000-0000-0000-0000-98" ])
                        "The retired flag is refused"

                    Expect.isError
                        (prepare [ "CC-0000-0000-0000-0000-98" ])
                        "The retired operand is refused")
            testCase "case parties is available as a paged CLI query" (fun () ->
                let prepared =
                    prepare
                        [
                            "case"
                            "parties"
                            "CC-DZXV-W4P3-TR4W-QN99-83"
                            "--limit"
                            "2"
                            "--dry-run"
                        ]
                    |> CaseBuilders.accepted

                let frame = Frames.admit prepared.Bytes |> CaseBuilders.accepted

                Expect.equal
                    (Frames.value Api.caseParties frame)
                    (Some
                        {
                            Target = CaseSelector.Reference "CC-DZXV-W4P3-TR4W-QN99-83"
                            Limit = 2
                            AfterCursor = None
                        })
                    "The CLI uses the case party lookup contract")
            testCase "case assignees is available as a paged CLI query" (fun () ->
                let prepared =
                    prepare
                        [
                            "case"
                            "assignees"
                            "CC-DZXV-W4P3-TR4W-QN99-83"
                            "--limit"
                            "2"
                            "--dry-run"
                        ]
                    |> CaseBuilders.accepted

                let frame = Frames.admit prepared.Bytes |> CaseBuilders.accepted

                Expect.equal
                    (Frames.value Api.caseAssignees frame)
                    (Some
                        {
                            Target = CaseSelector.Reference "CC-DZXV-W4P3-TR4W-QN99-83"
                            Limit = 2
                            AfterCursor = None
                        })
                    "The CLI uses the case assignee lookup contract")
            testCase "prepared frames enforce exact and multibyte request size bounds" byteLimits
            testCase "correction replacement retains authored values" replacement
            testCase "a dotted unknown verb cannot alias a known verb" (fun () ->
                Expect.isError
                    (prepare (
                        [ "case"; "open.extra"; "CC-DZXV-W4P3-TR4W-QN99-83"; "--dry-run" ]
                        @ registration
                    ))
                    "Only declared verbs are admitted")
            testCase "lookup reports its unsupported preview command" (fun () ->
                let arguments =
                    [ "operation"; "get"; "11111111-2222-7333-8444-555555555555"; "--preview" ]

                match Grammar.prepare (fun () -> "unused") arguments with
                | Error errors ->
                    Expect.equal
                        errors
                        [ UsageError.NotApplicable("--preview", "operation get") ]
                        "Lookup remains a read without a preview mode"
                | Ok _ -> failtest "Lookup cannot be previewed")
        ]
