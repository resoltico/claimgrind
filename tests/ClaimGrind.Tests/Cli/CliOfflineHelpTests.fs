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

// Creation captures principal syntax; existing-person verbs now bind an actor ID.
let private noncanonicalPeopleExample arguments =
    match arguments with
    | "people" :: "register" :: _ ->
        arguments
        |> List.windowed 2
        |> List.contains [ "--issuer"; "https://id.example" ]
    | _ -> false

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

    let mutable localRefusals = 0

    for row in rows do
        let arguments = CliExamples.fromCapture row

        if noncanonicalPeopleExample arguments then
            localRefusals <- localRefusals + 1
            principalRefusal arguments
        else
            let result = invoke (arguments @ [ "--dry-run" ]) None
            Expect.equal result.ExitCode 0 row
            Expect.equal result.StandardError.Length 0 "Offline preparation emits only the frame"

            Expect.isOk
                (Frames.admit result.StandardOutput)
                "Published dry-run output is an admissible frame"

    Expect.equal
        localRefusals
        1
        "Creation retains the issuer rejection; existing-person verbs use actor IDs"

let private diagnosticRoute () =
    let result = invoke [ "call" ] (Some(Encoding.UTF8.GetBytes "{invalid-frame"))

    Expect.equal result.ExitCode 2 "Malformed input preserves protocol refusal"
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
