module ClaimGrind.Tests.CliUsageTests

open ClaimGrind.CommandLine

open System
open System.IO
open System.Text
open System.Collections.Generic
open Expecto
open ClaimGrind.Cli
open CliOffline
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.TestSupport

type private Example =
    {
        Name: string
        Arguments: string list
        Message: string
        Values: (string * string) list
        Suggestion: string option
    }

let private close =
    [ "case"; "close"; "--outcome"; "other"; "REF"; "--expected-revision"; "1" ]

let private correct =
    [
        "case"
        "correct"
        "REF"
        "--expected-revision"
        "1"

    ]

let private examples =
    [
        {
            Name = "missing revision"
            Arguments = [ "case"; "close"; "--outcome"; "other"; "REF" ]
            Message = "missingOption"
            Values = [ "flag", "--expected-revision" ]
            Suggestion = None
        }
        {
            Name = "misspelled option"
            Arguments = [ "case"; "close"; "--outcome"; "other"; "REF"; "--expected-revison"; "1" ]
            Message = "unknownOptionFor"
            Values = [ "flag", "--expected-revison"; "command", "case close" ]
            Suggestion = Some "--expected-revision"
        }
        {
            Name = "misspelled verb"
            Arguments = [ "case"; "closee"; "REF" ]
            Message = "unknownCommand"
            Values = [ "command", "case closee" ]
            Suggestion = Some "claimgrind case close"
        }
        {
            Name = "missing reference"
            Arguments = [ "case"; "close"; "--outcome"; "other"; "--expected-revision"; "1" ]
            Message = "missingOperand"
            Values = [ "operand", "CASE-REFERENCE" ]
            Suggestion = None
        }
        {
            Name = "extra operand"
            Arguments = close @ [ "extra" ]
            Message = "extraOperand"
            Values = [ "operand", "extra" ]
            Suggestion = None
        }
        {
            Name = "invalid integer"
            Arguments =
                [ "case"; "close"; "--outcome"; "other"; "REF"; "--expected-revision"; "three" ]
            Message = "invalidInteger"
            Values = [ "flag", "--expected-revision"; "value", "three" ]
            Suggestion = None
        }
        {
            Name = "invalid choice"
            Arguments =
                [ "case"; "correct"; "REF"; "--expected-revision"; "1"; "--decision"; "swap" ]
            Message = "invalidChoice"
            Values = [ "flag", "--decision"; "value", "swap"; "allowed", "clear" ]
            Suggestion = None
        }
        {
            Name = "retired payment correction input"
            Arguments = correct @ [ "--payment-date"; "2026-01-01" ]
            Message = "unknownOptionFor"
            Values = [ "flag", "--payment-date"; "command", "case correct" ]
            Suggestion = None
        }
        {
            Name = "duplicate option"
            Arguments = close @ [ "--expected-revision"; "2" ]
            Message = "duplicateOption"
            Values = [ "flag", "--expected-revision" ]
            Suggestion = None
        }
        {
            Name = "dangling option"
            Arguments = [ "case"; "close"; "--outcome"; "other"; "REF"; "--expected-revision" ]
            Message = "missingValue"
            Values = [ "flag", "--expected-revision" ]
            Suggestion = None
        }
    ]

let private samples =
    [
        "en",
        [
            "unknownCommand", "Unknown command \"«command»\"."
            "unknownOptionFor", "Unknown option \"«flag»\" for \"«command»\"."
            "suggestion", "Did you mean «suggestion»?"
            "missingOption", "Missing option: «flag»."
            "missingOperand", "Missing operand: «operand»."
            "extraOperand", "Unexpected operand: «operand»."
            "invalidInteger", "Invalid whole-number value «value» for «flag»."
            "invalidChoice", "Invalid value «value» for «flag»; expected «allowed»."
            "notApplicable", "«flag» does not apply with «because»."
            "duplicateOption", "Option supplied more than once: «flag»."
            "missingValue", "Missing value for «flag»."
            "helpTopic", "Unknown help topic «topic»."
            "unknownSchema", "Unknown schema «schema»."
            "schemaOptions", "Schema accepts a name or an endpoint and direction, without options."
            "versionOptions", "The `version` command accepts only --json."
            "invocation",
            "Invalid invocation of «command». This command accepts no options or operands."
        ]
        "lv",
        [
            "unknownCommand", "Nezināma komanda \"«command»\"."
            "unknownOptionFor", "Nezināma opcija \"«flag»\" komandai \"«command»\"."
            "suggestion", "Vai bija domāts «suggestion»?"
            "missingOption", "Trūkst opcijas: «flag»."
            "missingOperand", "Trūkst argumenta: «operand»."
            "extraOperand", "Negaidīts arguments: «operand»."
            "invalidInteger", "Nederīga vesela skaitļa vērtība «value» opcijai «flag»."
            "invalidChoice", "Nederīga vērtība «value» opcijai «flag»; jābūt «allowed»."
            "notApplicable", "«flag» nav piemērojams kopā ar «because»."
            "duplicateOption", "Opcija norādīta vairākas reizes: «flag»."
            "missingValue", "Trūkst vērtības opcijai «flag»."
            "helpTopic", "Nezināma palīdzības tēma «topic»."
            "unknownSchema", "Nezināma shēma «schema»."
            "schemaOptions", "Schema pieņem nosaukumu vai galapunktu un virzienu bez opcijām."
            "versionOptions", "Komanda `version` pieņem tikai --json."
            "invocation", "Nederīgs «command» izsaukums. Šī komanda nepieņem opcijas vai operandus."
        ]
        "ar",
        [
            "unknownCommand", "أمر غير معروف \"«command»\"."
            "unknownOptionFor", "خيار غير معروف \"«flag»\" للأمر \"«command»\"."
            "suggestion", "هل تقصد «suggestion»؟"
            "missingOption", "الخيار مفقود: «flag»."
            "missingOperand", "المعامل مفقود: «operand»."
            "extraOperand", "معامل غير متوقع: «operand»."
            "invalidInteger", "قيمة عدد صحيح غير صالحة «value» للخيار «flag»."
            "invalidChoice", "قيمة غير صالحة «value» للخيار «flag»؛ المتوقع «allowed»."
            "notApplicable", "لا ينطبق «flag» مع «because»."
            "duplicateOption", "تم تقديم الخيار أكثر من مرة: «flag»."
            "missingValue", "قيمة الخيار «flag» مفقودة."
            "helpTopic", "موضوع المساعدة «topic» غير معروف."
            "unknownSchema", "المخطط «schema» غير معروف."
            "schemaOptions", "يقبل schema اسمًا أو نقطة نهاية واتجاهًا، دون خيارات."
            "versionOptions", "لا يقبل الأمر `version` سوى --json."
            "invocation", "استدعاء «command» غير صالح. لا يقبل هذا الأمر خيارات أو معاملات."
        ]
    ]
    |> List.map (fun (language, entries) -> language, Map.ofList entries)
    |> Map.ofList

// Independent literal expectations for the CLI dispatcher.
let private expected language key values =
    (samples[language][key], values)
    ||> List.fold (fun text (name, value) -> text.Replace("«" + name + "»", value))

let private qualify example () =

    // These full error oracles are independently authored for EN/LV/AR.
    for KeyValue(language, _) in samples do
        let result =
            CliOffline.invoke
                (example.Arguments @ [ "--language"; language ])
                (Dictionary<string, string>())
                None

        Expect.equal result.ExitCode 64 "Usage refuses before configuration or dispatch"
        Expect.equal result.StandardOutput.Length 0 "Invalid input emits no request/reply"
        let text = Encoding.UTF8.GetString result.StandardError

        Expect.stringContains
            text
            (expected language example.Message example.Values)
            "The specific localized error agrees with independent literal text"

        example.Suggestion
        |> Option.iter (fun suggestion ->
            Expect.stringContains
                text
                (expected language "suggestion" [ "suggestion", suggestion ])
                "Relevant spelling suggestion")

        let lines = text.TrimEnd().Split('\n')

        let topic =
            if example.Arguments[1] = "closee" then
                "close"
            else
                example.Arguments[1]

        Expect.equal lines.Length 2 "One issue and one help route"

        Expect.stringContains
            lines[1]
            ("claimgrind help case " + topic)
            "The matched command owns the help route"

[<Tests>]
let tests =
    examples
    |> List.map (fun example -> testCase example.Name (qualify example))
    |> testList "offline CLI usage errors"
    |> testSequenced

let private hostExamples =
    [
        "help topic", [ "help"; "unknown-topic" ], "helpTopic", [ "topic", "unknown-topic" ], "help"
        "help selector",
        [ "help"; "case"; "bad" ],
        "unknownCommand",
        [ "command", "case bad" ],
        "help case"
        "schema selector",
        [ "schema"; "unknown-schema" ],
        "unknownSchema",
        [ "schema", "unknown-schema" ],
        "help schema"
        "schema option",
        [ "schema"; "invocation"; "--draft" ],
        "unknownOptionFor",
        [ "flag", "--draft"; "command", "schema" ],
        "help schema"
        "version option",
        [ "version"; "--bad" ],
        "unknownOptionFor",
        [ "flag", "--bad"; "command", "version" ],
        "help version"
        "call option",
        [ "call"; "--retry" ],
        "unknownOptionFor",
        [ "flag", "--retry"; "command", "call" ],
        "help call"
        "batch operand", [ "batch"; "extra" ], "extraOperand", [ "operand", "extra" ], "help batch"
    ]

let private qualifyHost (arguments, key, values, syntax) () =
    for KeyValue(language, _) in samples do
        let environment = Dictionary<string, string>()
        environment["CLAIMGRIND_LANGUAGE"] <- language
        let result = CliOffline.invoke arguments environment None

        Expect.equal result.ExitCode 64 "Offline refusal before configuration or stdin"
        Expect.isEmpty result.StandardOutput "No request or reply is emitted"
        let lines = (Encoding.UTF8.GetString result.StandardError).TrimEnd().Split('\n')
        Expect.equal lines.Length 2 "One issue and one help route"

        Expect.equal
            lines[0]
            (expected language key values)
            "The issue names the actual invalid input"

        Expect.stringContains
            lines[1]
            ("claimgrind " + syntax)
            "The route names the owning help topic"

[<Tests>]
let hostTests =
    hostExamples
    |> List.map (fun (name, arguments, key, values, syntax) ->
        testCase name (qualifyHost (arguments, key, values, syntax)))
    |> testList "offline CLI host usage errors"
    |> testSequenced

[<Tests>]
let localizedDiscovery =
    testCase "offline help and operation discovery render every supported language" (fun () ->
        // Hand-authored literals keep these process checks independent of catalog lookups.
        let languages =
            [
                "en", "Case facts and decisions", "Open a case", "Claimed amount"
                "lv", "Lietu fakti un lēmumi", "Atvērt lietu", "Pieprasītā summa"
                "ar", "وقائع الملفات والقرارات", "فتح ملف", "المبلغ المطالب به"
                "ko", "청구 건 정보 및 결정", "청구 건 등록", "청구 금액"
                "ja", "案件情報と決定", "案件を登録", "請求額"
                "zh-Hans", "案件资料与决定", "新建理赔案件", "索赔金额"
                "zh-Hant", "案件資料與決定", "新建理賠案件", "索賠金額"
                "es",
                "Datos del expediente y decisiones",
                "Abrir un expediente",
                "Importe reclamado"
                "de", "Falldaten und Entscheidungen", "Fall eröffnen", "Geforderter Betrag"
            ]

        Expect.equal
            (languages |> List.map (fun (language, _, _, _) -> language) |> Set.ofList)
            (LocalizationPolicy.languages |> Set.ofList)
            "Every real language has independent help and description samples"


        for language, family, act, amount in languages do
            for arguments, literals in
                [
                    [ "help"; "--language"; language ], [ family; "claimgrind help" ]
                    [ "help"; "case"; "open"; "--format"; "text"; "--language"; language ],
                    [ act; amount; "claimgrind case open"; "--claimed-amount" ]
                ] do
                let result = CliOffline.invoke arguments (Dictionary<string, string>()) None

                Expect.equal result.ExitCode 0 (language + " discovery succeeds offline")
                Expect.isEmpty result.StandardError (language + " discovery emits no errors")
                let text = Encoding.UTF8.GetString result.StandardOutput

                for literal in literals do
                    Expect.stringContains text literal (language + " independent language sample")

                for key in
                    [ "cli.family.case"; "task.case.open.label"; "field.claimedAmount.label" ] do
                    Expect.isFalse
                        (text.Contains(key, StringComparison.Ordinal))
                        (language + " discovery never exposes untranslated keys"))

[<Tests>]
let closedFlagsBeforeInput =
    testCase "all verbs reject undeclared flags while stdin remains open" (fun () ->

        let captured =
            File.ReadAllLines(
                Path.Combine(RepositoryRoot.find (), "tests/fixtures/cli-commands.txt")
            )
            |> Array.map (fun row -> CliExamples.fromCapture row)
            |> Array.toList

        let host =
            [
                [ "help" ]
                [ "version" ]
                [ "help" ]
                [ "schema"; "invocation" ]
                [ "call" ]
                [ "batch" ]
                [ "shell" ]
                [ "configure" ]
                [
                    "attachment"
                    "download"
                    "CC-NVJN-9VCD-PZVY-CKAX-07"
                    "11111111-2222-7333-8444-555555555554"
                    "--output"
                    "sample.txt"
                ]
            ]

        for index, arguments in List.indexed (captured @ host) do
            // Only closed command words are logged; the index identifies the complete fixture.
            let words = arguments |> List.truncate 2 |> String.concat " "
            let command = words.Substring(0, min 80 words.Length)
            let flag = "--undeclared-flag-" + string index

            let context =
                $"Closed CLI syntax probe index={index}; command={command}; flag={flag}."

            let result =
                CliOffline.invoke (arguments @ [ flag ]) (Dictionary<string, string>()) None

            Expect.equal
                result.ExitCode
                64
                (context + " Every verb refuses the unknown flag before stdin or dispatch")

            Expect.isEmpty
                result.StandardOutput
                (context + " Refused syntax emits no request or reply"))

[<Tests>]
let referenceDigits =
    testCase "reference usage distinguishes an invalid check digit from malformed syntax" (fun () ->
        let run reference =
            let result =
                CliOffline.invoke
                    [ "case"; "get"; reference; "--dry-run" ]
                    (Dictionary<string, string>())
                    None

            Expect.equal result.ExitCode 64 "Reference is refused before a request"
            Encoding.UTF8.GetString result.StandardError

        Expect.equal
            (run "CC-7K3M-Q8T2-PW6D-X9HR-48")
            "Invalid value CC-7K3M-Q8T2-PW6D-X9HR-48 for CASE-REFERENCE. Check the last two digits of the case reference.\nRun claimgrind help case get.\n"
            "A well-formed reference with a wrong digit receives direct repair guidance"

        Expect.stringContains
            (run "REF")
            "Use the complete case reference"
            "A malformed reference explains the required format")

[<Tests>]
let missingSchemaName =
    testCase "offline schema without a selector names the operand and its help topic" (fun () ->
        let result = CliOffline.invoke [ "schema" ] (Dictionary<string, string>()) None

        Expect.equal result.ExitCode 64 "Missing schema selection is usage"
        Expect.isEmpty result.StandardOutput "No data output on usage failure"

        Expect.equal
            (Encoding.UTF8.GetString result.StandardError)
            "Missing operand: SCHEMA.\nRun claimgrind help schema.\n"
            "The two-line refusal gives the specific repair command")
