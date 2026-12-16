module ClaimGrind.Tests.CliHelpTests

open ClaimGrind.CommandLine

open System.Text
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Application.Contracts
open ClaimGrind.Cli

let private descriptions () =
    for language in LocalizationPolicy.languages do
        for operation in CommandGrammar.operations do
            let words = CommandGrammar.words operation

            Expect.equal
                (CliInvocations.admit ([ "help" ] @ words @ [ "--language"; language ]))
                (Ok(
                    CliInvocation.CommandHelp(words, (RenderingContext.forLanguage language), false)
                ))
                "Every declared verb resolves through help before rendering"

            let output =
                Discovery.commandHelp (RenderingContext.forLanguage language) words
                |> Option.get

            Expect.stringContains
                output
                (CommandGrammar.synopsis operation)
                "Description uses the operation grammar"

            let inputs = CommandGrammar.inputs operation

            for input in inputs do
                if input.Argument <> CommandArgument.Implicit then
                    Expect.stringContains
                        output
                        (ContractDiscovery.localized language (input.LabelId))
                        "Every admitted input has its localized label"

            Expect.isFalse (output.Contains "CommandInput") "Internal types do not leak into help"

[<Tests>]
let tests =
    testCase "every operation describes its actual inputs in all languages" descriptions

[<Tests>]
let semanticHelp =
    testCase
        "JSON command help supplies semantic task controls without wire paths or catalog aliases"
        (fun () ->
            let bytes =
                Discovery.commandHelpJson (RenderingContext.forLanguage "en") [ "people"; "admit" ]
                |> Option.get

            use document = System.Text.Json.JsonDocument.Parse(bytes: byte array)
            let operation = document.RootElement.GetProperty("operations")[0]

            Expect.isFalse
                (operation.TryGetProperty("catalog") |> fst)
                "Retired transport binding is not a compatibility output"

            let task = operation.GetProperty("task")

            Expect.equal
                (task.GetProperty("id").GetString())
                "people.admit"
                "Semantic task identity"

            let collection = task.GetProperty("collections")[0]

            Expect.equal
                (collection.GetProperty("id").GetString())
                "peopleGrants"
                "Semantic collection"

            Expect.equal
                (collection.GetProperty("minimumRows").GetInt32())
                1
                "A compound admission includes a role"

            Expect.equal
                (collection.GetProperty("maximumRows").GetInt32())
                48
                "Authored collection bound"

            Expect.isFalse
                (document.RootElement
                    .GetRawText()
                    .Contains("\"path\"", System.StringComparison.Ordinal))
                "No member paths define controls"

            Expect.isFalse
                (document.RootElement
                    .GetRawText()
                    .Contains("\"branches\"", System.StringComparison.Ordinal))
                "No wire branch interpreter")

[<Tests>]
let legalNotice =
    testCase
        "offline CLI help carries public rights and the actual build source location"
        (fun () ->
            let text =
                ContractDiscovery.helpTopic
                    (RenderingContext.forLanguage "en")
                    (CliTopic.Help HelpTopic.Overview)

            Expect.stringContains text "AGPL-3.0-only" "Public license is explicit"
            Expect.stringContains text "No warranty" "Warranty notice is visible"

            Expect.stringContains
                text
                "source for this build: SOURCE.tar.gz"
                "Source is adjacent to the published application"

            Expect.stringContains
                text
                "PROJECT-NOTICE.md"
                "Separate project terms remain accessible")

[<Tests>]
let documentedHelpForms =
    testCase
        "documented case and nested people verb help resolves without a new grammar path"
        (fun () ->
            for words in [ [ "case"; "open" ]; [ "people"; "requests"; "dismiss" ] ] do
                Expect.equal
                    (CliInvocations.admit ("help" :: words))
                    (Ok(
                        CliInvocation.CommandHelp(
                            words,
                            (RenderingContext.forLanguage "en"),
                            false
                        )
                    ))
                    "Existing documented form is admitted"

                Expect.isSome
                    (Discovery.commandHelp (RenderingContext.forLanguage "en") words)
                    "Existing command help renders")


[<Tests>]
let dryRunUsage =
    testCase "verb help shows the dry-run usage once, labelled, and only when it differs" (fun () ->
        let usageLines words =
            Discovery.commandHelp (RenderingContext.forLanguage "en") words
            |> Option.get
            |> fun (text: string) -> text.Split '\n'
            |> Array.filter (fun line ->
                line.Contains("claimgrind " + String.concat " " words + " "))

        let opening = usageLines [ "case"; "open" ]
        Expect.equal opening.Length 1 "Identical execution and dry-run usage is shown once"

        let deciding = usageLines [ "case"; "decide" ]
        Expect.equal deciding.Length 2 "A differing dry-run usage is shown in addition"

        Expect.isTrue
            (deciding[1].StartsWith "With --dry-run: claimgrind case decide")
            "The dry-run usage is labelled"

        Expect.stringContains
            deciding[1]
            "[--expected-revision N]"
            "Dry-run admits an omitted revision")

[<Tests>]
let moneyUsage =
    testCase
        "CLI usage groups only paired money options and shows paired clears as one alternative"
        (fun () ->
            let rendering = RenderingContext.forLanguage "en"

            let claimed =
                "[--claimed-amount VALUE --claimed-currency VALUE | --clear-claimed-amount --clear-claimed-currency]"

            let payable = "[--payable-amount VALUE --payable-currency VALUE]"

            for verb, expected, excluded in
                [
                    "open", [ "[--claimed-amount VALUE --claimed-currency VALUE]" ], []
                    "amend-registration", [ claimed; "[--clear-policy-number]" ], []
                    "correct", [ claimed; payable ], []
                    "revise-decision", [ payable ], []
                    "decide",
                    [ "--payable-amount VALUE --payable-currency VALUE" ],
                    [ "[--payable-amount"; "[--payable-currency" ]
                    "record-payment",
                    [ "--paid-amount VALUE --paid-currency VALUE" ],
                    [ "[--paid-amount"; "[--paid-currency" ]
                    "correct-payment", [ "[--paid-amount VALUE] [--paid-currency VALUE]" ], []
                ] do
                let words = [ "case"; verb ]

                let operation =
                    CommandGrammar.operations
                    |> List.find (fun id -> CommandGrammar.words id = words)

                let text = Discovery.commandHelp rendering words |> Option.get
                let bytes = Discovery.commandHelpJson rendering words |> Option.get
                use document = System.Text.Json.JsonDocument.Parse(bytes: byte array)
                let entry = document.RootElement.GetProperty("operations")[0]

                let json =
                    match entry.GetProperty("synopsis").GetString() with
                    | null -> failwith "Expected a JSON synopsis string."
                    | value -> value

                let textUsage =
                    text.Split '\n'
                    |> Array.filter (fun line -> line.Contains("claimgrind case " + verb + " "))

                Expect.equal
                    textUsage[0]
                    ("claimgrind " + json)
                    "Text and JSON share execution usage"

                let draft = CommandGrammar.synopsisForDraft true operation

                if draft <> json then
                    Expect.equal
                        textUsage.Length
                        2
                        "Text help also publishes different draft usage"

                for synopsis in json :: draft :: Array.toList textUsage do
                    for fragment in expected do
                        Expect.stringContains synopsis fragment verb

                    for fragment in
                        excluded @ [ "[--clear-claimed-amount]"; "[--clear-claimed-currency]" ] do
                        Expect.isFalse (synopsis.Contains fragment) verb

            let correction = Discovery.commandHelp rendering [ "case"; "correct" ] |> Option.get

            Expect.stringContains
                correction
                "When clearing the decision, leave its fields blank. You can still update registration facts."
                "The decision selector explains the scope of the clear rule")

[<Tests>]
let usageRequiredness =
    testCase "usage reflects executable and draft requirements and lists schema exports" (fun () ->
        let erase = "case.erase"
        let execute = CommandGrammar.synopsis erase

        Expect.stringContains
            execute
            "[--operation-id VALUE]"
            "The CLI allocates an omitted identity"

        Expect.isFalse
            (execute.Contains "[--confirm")
            "Irreversible execution requires confirmation"

        Expect.isFalse
            (execute.Contains "[--expected-revision")
            "Direct execution requires a revision"

        let draft = CommandGrammar.synopsisForDraft true erase

        Expect.stringContains
            draft
            "[--expected-revision N]"
            "Dry-run admits an incomplete revision"

        Expect.isFalse (draft.Contains "--confirm") "Dry-run does not acquire consent"

        let helpText =
            Discovery.commandHelp (RenderingContext.forLanguage "en") [ "case"; "erase" ]
            |> Option.get

        let publishedForms =
            helpText.Split '\n'
            |> Array.filter (fun line ->
                line.StartsWith("claimgrind case erase ", System.StringComparison.Ordinal))

        Expect.hasLength
            publishedForms
            3
            "Help shows separate automation, preview and interactive forms"

        let preview = publishedForms |> Array.find _.Contains("--preview")
        let interactive = publishedForms |> Array.find _.Contains("--format text")
        let automation = publishedForms |> Array.find _.Contains("--confirm CASE-REFERENCE")

        Expect.stringContains helpText ("Preview\n" + preview) "Preview has a separate label"

        Expect.stringContains
            helpText
            ("Interactive review (requires terminal input and output)\n" + interactive)
            "The interactive command states its terminal requirement beside the usage line"

        Expect.stringContains
            helpText
            ("Automation\n" + automation)
            "Automation has a separate label"

        for form in [ preview; interactive ] do
            Expect.stringContains
                form
                "[--expected-revision N]"
                "Explicit revisions remain available"

            Expect.isFalse
                (form.Contains "--confirm")
                "The review form has no command-line consent"

            Expect.isFalse
                (form.Contains "--erasure-review-token")
                "The review form acquires its token"

        Expect.stringContains
            automation
            "(--erasure-review-token VALUE | --erasure-review-token-file PATH)"
            "Automation requires one token source"

        let usage =
            UsageText.renderHost "en" [ "schema" ] (UsageError.MissingOperand "SCHEMA")

        let help =
            ContractDiscovery.helpTopic
                (RenderingContext.forLanguage "en")
                (CliTopic.Help HelpTopic.Schema)

        Expect.equal
            usage
            "Missing operand: SCHEMA.\nRun claimgrind help schema.\n"
            "Missing selector sends the reader to schema help"

        for name in CliSchemas.names do
            Expect.stringContains help name "Schema help lists every named export"
            Expect.isSome (ContractDiscovery.schema name) "Every advertised export resolves")
