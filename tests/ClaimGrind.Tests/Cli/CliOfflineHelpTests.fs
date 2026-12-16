module ClaimGrind.Tests.CliOfflineHelpTests

open ClaimGrind.CommandLine

open ClaimGrind.Cli
open System.Collections.Generic
open System.Text
open System.Text.Json
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

let private invoke arguments source =
    CliOffline.invoke arguments (Dictionary<string, string>()) source

let private commandHelp language arguments =
    let result =
        invoke ("help" :: arguments @ [ "--format"; "text"; "--language"; language ]) None

    Expect.equal result.ExitCode 0 "Published selected human description"
    Expect.equal result.StandardError.Length 0 "No prose on stderr"
    Encoding.UTF8.GetString result.StandardOutput

let private selectedInputs () =
    // CliHelpTests covers the complete operation/input/language product in process.
    // CliUsageTests.localizedDiscovery checks every offline language with independent literals.
    for operation in CommandGrammar.operations do
        let output = commandHelp "en" (CommandGrammar.words operation)

        Expect.stringContains
            output
            (CommandGrammar.synopsis operation)
            "Published grammar follows semantic task declarations"

        let inputs = CommandGrammar.inputs operation

        for input in inputs do
            if input.Argument <> CommandArgument.Implicit then
                Expect.stringContains
                    output
                    (ClaimGrind.Cli.ContractDiscovery.localized "en" input.LabelId)
                    "Published input labels survive"

let private principalRefusal arguments =
    let result = invoke (arguments @ [ "--dry-run"; "--format"; "json" ]) None
    Expect.equal result.ExitCode 2 "Noncanonical issuer is refused before dispatch"
    Expect.equal result.StandardError.Length 0 "The refusal is one machine frame"
    use document = JsonDocument.Parse result.StandardOutput
    let frame = document.RootElement
    Expect.equal (frame.GetProperty("delivery").GetString()) "NOT_SENT" "Offline refusal"

    Expect.isFalse
        (frame.TryGetProperty("operationId") |> fst)
        "An offline syntax refusal never invents an executable identity"

    let diagnostic = frame.GetProperty "diagnostic"
    Expect.equal (diagnostic.GetProperty("code").GetString()) "INVALID_INPUT" "Input diagnostic"
    Expect.equal (diagnostic.GetProperty("action").GetString()) "CORRECT_INPUT" "Repair action"
    let issues = diagnostic.GetProperty "issues"
    Expect.equal (issues.GetArrayLength()) 1 "Exactly the authored principal issue"

    Expect.equal
        (issues[0].GetProperty("input").GetString())
        "input:principal.issuer"
        "Issuer target"

    Expect.equal
        (issues[0].GetProperty("code").GetString())
        "PRINCIPAL_FORMAT"
        "Canonical issuer rule"

let private commandExamples () =
    let rows =
        System.IO.File.ReadAllLines(
            System.IO.Path.Combine(
                ClaimGrind.TestSupport.RepositoryRoot.find (),
                "tests/fixtures/cli-commands.txt"
            )
        )

    let captured =
        rows
        |> Array.map (fun row ->
            let arguments = CliExamples.fromCapture row

            CommandGrammar.operations
            |> List.sortByDescending (CommandGrammar.words >> List.length)
            |> List.find (fun operation ->
                let words = CommandGrammar.words operation
                List.truncate words.Length arguments = words))
        |> Set.ofArray

    let expected = CommandGrammar.operations |> Set.ofList
    Expect.equal captured expected "Every semantic task has an independent captured frame"

    Expect.equal
        (rows |> Array.distinct |> Array.length)
        rows.Length
        "Captured invocation arguments are distinct"

    for row in rows do
        let arguments = CliExamples.fromCapture row
        let result = invoke (arguments @ [ "--dry-run" ]) None
        Expect.equal result.ExitCode 0 row
        Expect.equal result.StandardError.Length 0 "Offline preparation emits only the frame"

        Expect.isOk
            (Frames.admit result.StandardOutput)
            "Published dry-run output is an admissible frame"

    principalRefusal
        [
            "people"
            "register"
            "--principal-kind"
            "human"
            "--issuer"
            "https://id.example"
            "--subject"
            "synthetic"
            "--name"
            "Example"
        ]

let private diagnosticRoute () =
    let result = invoke [ "call" ] (Some(Encoding.UTF8.GetBytes "{invalid-frame"))

    Expect.equal result.ExitCode 64 "Malformed input is a local precondition failure"
    Expect.equal result.StandardError.Length 0 "Exactly one machine frame, no prose"
    use frame = JsonDocument.Parse result.StandardOutput
    let root = frame.RootElement

    Expect.equal
        (root.GetProperty("result").GetProperty("localFailure").GetProperty("code").GetString())
        "INVALID_FRAME"
        "Observed protocol category"

    Expect.equal (root.GetProperty("delivery").GetString()) "NOT_SENT" "No dispatch"
    let id = InputDiagnostics.protocolId

    for language in LocalizationPolicy.languages do
        let help = invoke [ "help"; id; "--language"; language ] None
        Expect.equal help.ExitCode 0 "Returned ID is an admitted core help route"
        let guidance = Encoding.UTF8.GetString help.StandardOutput

        for route in
            [
                "claimgrind schema invocation"
                "claimgrind schema response"
                "claimgrind help call"
                "claimgrind help batch"
                "docs/integrating.md#cli-use"
            ] do
            Expect.stringContains guidance route "Repairable framing and schema guidance"

[<Tests>]
let relatedCaseSelection =
    testCase
        "link add explains the required related case in execute, preview and dry-run"
        (fun () ->
            for mode in [ []; [ "--preview" ]; [ "--dry-run" ] ] do
                for flags in
                    [
                        []
                        [
                            "--related-case-reference"
                            "CC-55KW-SSJ4-8HMS-G1BH-73"
                            "--related-case-id"
                            "10000000-0000-4000-8000-000000000002"
                        ]
                    ] do
                    let result =
                        invoke ([ "link"; "add"; "CC-NVJN-9VCD-PZVY-CKAX-07" ] @ mode @ flags) None

                    let feedback =
                        Encoding.UTF8.GetString result.StandardOutput
                        + Encoding.UTF8.GetString result.StandardError

                    Expect.equal
                        result.ExitCode
                        2
                        "A missing or competing related selection is refused"

                    Expect.stringContains
                        feedback
                        "Choose a related case by reference or ID."
                        "The required case owns its guidance"

                    Expect.isFalse
                        (feedback.Contains "use neither for all cases")
                        "Related cases have no installation alternative")

[<Tests>]
let tests =
    testCase "offline CLI help and captured dry-runs" (fun () ->
        selectedInputs ()
        commandExamples ()
        diagnosticRoute ())

[<Tests>]
let destinationPreflight =
    testCase "CLI attachment output preconditions refuse before authentication" (fun () ->
        let invokeDownload path =
            invoke
                [
                    "attachment"
                    "download"
                    "CC-DZXV-W4P3-TR4W-QN99-83"
                    "10000000-0000-7000-8000-000000000001"
                    "--output"
                    path
                ]
                None

        let result = invokeDownload "-"
        Expect.equal result.ExitCode 64 "Standard output is refused"

        Expect.stringContains
            (Encoding.UTF8.GetString result.StandardError)
            "Use a file path; standard output is not supported."
            "The refusal explains the supported destination"

        let file = System.IO.Path.GetTempFileName()

        try
            let result = invokeDownload file
            Expect.equal result.ExitCode 64 "An occupied output path is a usage failure"
            Expect.isEmpty result.StandardOutput "No output is published"
            Expect.isTrue (System.IO.File.Exists file) "The existing file is kept"
        finally
            System.IO.File.Delete file)

[<Tests>]
let wording =
    testCase "CLI help and decimal refusal use binding and currency guidance" (fun () ->
        let close = invoke [ "case"; "close"; "--help" ] None
        let help = Encoding.UTF8.GetString close.StandardOutput

        Expect.stringContains
            help
            "Use the subject version you reviewed."
            "Case close uses the reviewed revision"

        Expect.isFalse
            (help.Contains("account creation", System.StringComparison.OrdinalIgnoreCase))
            "Account creation guidance is not shared"

        let reminder = invoke [ "help"; "reminder"; "add" ] None
        Expect.equal reminder.ExitCode 0 "The add verb has help"

        let former = invoke [ "reminder"; "create"; "--dry-run" ] None
        Expect.equal former.ExitCode 64 "The former verb has no alias"

        let jpy =
            invoke
                [
                    "case"
                    "open"
                    "--claimed-amount"
                    "1.5"
                    "--claimed-currency"
                    "JPY"
                    "--dry-run"
                ]
                None

        Expect.equal jpy.ExitCode 2 "JPY fractions are refused"

        Expect.stringContains
            (Encoding.UTF8.GetString jpy.StandardError)
            "Use whole numbers for JPY."
            "The diagnostic names the currency")

[<Tests>]
let choiceHelp =
    testCase "case opening help links to a standalone CLI code list" (fun () ->
        let openHelp = invoke [ "case"; "open"; "--help" ] None
        let output = Encoding.UTF8.GetString openHelp.StandardOutput

        Expect.stringContains
            output
            "claimgrind help choices"
            "The command points to the code list"

        Expect.isFalse (output.Contains "AED AFN ALL") "The command help stays compact"

        let choices = invoke [ "help"; "choices" ] None
        let output = Encoding.UTF8.GetString choices.StandardOutput
        Expect.equal choices.ExitCode 0 "The listing is available offline"
        Expect.stringContains output "ISO 3166-1" "Country codes have their own heading"
        Expect.stringContains output "AED AFN ALL" "Currency codes are present")
