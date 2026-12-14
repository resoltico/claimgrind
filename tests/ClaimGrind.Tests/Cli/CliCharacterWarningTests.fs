module ClaimGrind.Tests.CliCharacterWarningTests

open ClaimGrind.CommandLine

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Application.Contracts

open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open ClaimGrind.TestSupport
open ClaimGrind.Json
open ClaimGrind.Cli

let private warningCases =
    [
        "Synthetic᠎Name", [ "U+180E" ]
        "Synthetic👩‍💻", [ "U+200D" ]
        "Synthetic\U000E0001Name", [ "U+E0001" ]
        "Synthetic\U000E0020Name", [ "U+E0020" ]
    ]

let private scalarWarnings () =
    for value, expected in warningCases do
        let actual = TextDisplay.warning value
        Expect.equal actual.CodePoints expected "The independent scalar identity is visible"
        Expect.isFalse actual.Truncated "A single distinct warning is complete"

let private ordinaryText () =
    for value in [ "Synthetic Name"; "Synthétic"; "SyntheticName"; "Synthetic😀👩💻" ] do
        let actual = TextDisplay.warning value

        Expect.isEmpty
            actual.CodePoints
            "Plain, combining, private-use and ordinary emoji do not warn"

        Expect.isFalse actual.Truncated "No warning does not imply truncation"

let private warningBudget () =
    let eight = "᠎​‌‍⁠⁡⁢⁣"

    let expected =
        [
            "U+180E"
            "U+200B"
            "U+200C"
            "U+200D"
            "U+2060"
            "U+2061"
            "U+2062"
            "U+2063"
        ]

    let exact = TextDisplay.warning (eight + eight)

    Expect.equal
        exact.CodePoints
        expected
        "Duplicates preserve the first eight distinct points in scalar order"

    Expect.isFalse exact.Truncated "Eight distinct points fit, even with repeated occurrences"
    let over = TextDisplay.warning (eight + "⁤" + eight)

    Expect.equal
        over.CodePoints
        expected
        "The ninth distinct point is outside the bounded annotation"

    Expect.isTrue over.Truncated "A ninth distinct point marks truncation"
    let repeated = TextDisplay.warning (String.replicate 12 "᠎")
    Expect.equal repeated.CodePoints [ "U+180E" ] "Repeated invisible points consume one slot"
    Expect.isFalse repeated.Truncated "Duplicate occurrences do not cause truncation"

type private Example =
    | Current
    | Reviewed
    | Accepted

let private example kind =
    let endpoint, value =
        match kind with
        | Current ->
            "case.get",
            Api.caseGet.Output.Write(
                HumanReplies.read
                    HumanCaseDocument.ofCore
                    (Outcome.Succeeded ResponseExamples.caseRead)
                |> RepresentationReply.Human
            )
        | Reviewed ->
            let before = ResponseExamples.snapshot
            let fields = CaseState.fields before.State |> Option.get

            let registration =
                Registration.replace
                    [
                        BusinessField.PolicyNumber,
                        Admitted.Identifier(Identifier.parse "After" |> CaseBuilders.accepted)
                    ]
                    fields.Registration
                |> CaseBuilders.accepted

            let after =
                { before with
                    Revision = Revision.successor before.Revision
                    State =
                        CaseState.Active
                            { fields with
                                Registration = registration
                            }
                }

            let input =
                Submissions.create
                    "case.amendRegistration"
                    (OperationId.value ResponseExamples.receipt.OperationId)
                    (Binding.Case(CaseSelector.Id before.CaseId, before.Revision))
                    (Submissions.fields [ BusinessField.PolicyNumber, "After" ])

            let review =
                Reviews.caseReview
                    input.Task
                    (Submissions.command input).Binding
                    (Some before)
                    after
                    {
                        ProductVersion = "fixture"
                        Basis = DomainInputs.workBasis
                    }

            "operation.preview",
            Api.operationPreview.Output.Write(
                RepresentationReply.Human(
                    HumanReplies.previewSubmission
                        input
                        {
                            PreviewReply.OperationId = input.OperationId
                            Outcome = Outcome.Succeeded(Previewed.Reviewed review)
                        }
                )
            )
        | Accepted ->
            "operation.execute",
            Api.operationExecute.Output.Write(
                RepresentationReply.Human(
                    HumanReplies.execute
                        {
                            ExecuteReply.OperationId =
                                OperationId.value ResponseExamples.receipt.OperationId
                            Outcome = ExecuteResult.Accepted ResponseExamples.receipt
                        }
                )
            )

    endpoint, JsonNode.Parse(WireWriter.bytes value) |> nonNull

let private memberPath (path: string list) (root: JsonNode) =
    path |> List.fold (fun (node: JsonNode) key -> node[key] |> nonNull) root

let private setSavedName example root (value: string) =
    let path =
        if example = Reviewed then
            [ "outcome"; "review"; "document"; "screen"; "regions" ]
        else
            [ "outcome"; "document"; "screen"; "regions" ]

    let entries =
        (memberPath path root).AsArray()
        |> Seq.map nonNull
        |> Seq.collect (fun region ->
            let content = region["content"] |> nonNull

            if (content["kind"] |> nonNull).GetValue<string>() = "ENTRIES" then
                (content["entries"] |> nonNull).AsArray() :> seq<_>
            else
                Seq.empty)
        |> Seq.map nonNull
        |> Seq.filter (fun entry -> (entry["key"] |> nonNull).GetValue<string>() = "policyNumber")
        |> Seq.toList

    Expect.isNonEmpty entries "The authored Screen has the saved claimant fact being exercised"

    for entry in entries do
        (entry["value"] |> nonNull)["value"] <- JsonValue.Create value

let private annotated language value points =
    let separator =
        match language with
        | "ar" -> "، "
        | "ja"
        | "zh-Hans"
        | "zh-Hant" -> "、"
        | _ -> ", "

    let annotation =
        MessageCatalogs.render
            language
            "label.characterWarning"
            (Map.ofList [ "characters", String.concat separator points ])

    value + " [" + annotation + "]"

let private rendered exampleName customize verify =
    let endpoint, document = example exampleName
    customize document

    // Mutate supplied HUMAN facts: the consumer has no raw machine DTO from which to rebuild them.
    let value =
        StrictJson.read
            Limits.MaximumResponseBytes
            (Encoding.UTF8.GetBytes(document.ToJsonString()))
        |> Result.defaultWith (fun _ -> failtest "Synthetic frozen reply remains JSON")

    let frame =
        {
            Endpoint = Some(ClaimGrind.Tests.CliReplies.endpointId endpoint)
            OperationId =
                JsonValue.tryMember "operationId" value
                |> Option.map (fun operation ->
                    Codec.uuid.Read "$.operationId" operation
                    |> Result.defaultWith (string >> failtest))
            Delivery = DeliveryState.Delivered
            Result =
                FrameResult.Reply(
                    ServiceReply.read (Api.tryFind endpoint |> Option.get) value
                    |> Result.defaultWith (fun _ -> failtest "Frozen DTO")
                )
        }

    let bytes = Frames.encode frame
    let original = Array.copy bytes

    for language in LocalizationPolicy.languages do
        let text =
            ReplyText.bytes (RenderingContext.forLanguage language) frame
            |> Encoding.UTF8.GetString

        verify language text
        Expect.isTrue (bytes = original) "Human annotations never mutate the structured reply bytes"

        Expect.isTrue
            (Frames.encode frame = original)
            "Structured frame encoding remains byte-identical"

let private currentWarnings () =
    for value, points in warningCases do
        rendered Current (fun root -> setSavedName Current root value) (fun language text ->
            Expect.isTrue
                (text.Contains(annotated language value points, System.StringComparison.Ordinal))
                "Current fields retain the value and show its localized scalar warning")

let private previewWarnings () =
    let before = "Synthetic᠎Before"
    let after = "Synthetic👩‍💻After"

    rendered
        Reviewed
        (fun root ->
            let changes =
                (memberPath [ "outcome"; "review"; "presentation"; "changes" ] root).AsArray()

            let change =
                changes
                |> Seq.map nonNull
                |> Seq.find (fun value ->
                    (value["key"] |> nonNull)
                        .GetValue<string>()
                        .EndsWith(".policyNumber", System.StringComparison.Ordinal))

            (change["before"] |> nonNull)["value"] <- JsonValue.Create before
            (change["after"] |> nonNull)["value"] <- JsonValue.Create after)
        (fun language text ->
            let expected =
                annotated language before [ "U+180E" ]
                + " → "
                + annotated language after [ "U+200D" ]

            Expect.isTrue
                (text.Contains(expected, System.StringComparison.Ordinal))
                "Both differing review sides retain their own value and independent warning")

let private acceptedWarnings () =
    for value, points in warningCases do
        rendered Accepted (fun root -> setSavedName Accepted root value) (fun language text ->
            Expect.isTrue
                (text.Contains(annotated language value points, System.StringComparison.Ordinal))
                "An accepted receipt retains its value and localized warning")

let private humanBudgetAndOrdinaryControl () =
    let values = "Synthetic᠎​‌‍⁠⁡⁢⁣⁤"

    let points =
        [
            "U+180E"
            "U+200B"
            "U+200C"
            "U+200D"
            "U+2060"
            "U+2061"
            "U+2062"
            "U+2063"
            "…"
        ]

    rendered Current (fun root -> setSavedName Current root values) (fun language text ->
        Expect.isTrue
            (text.Contains(annotated language values points, System.StringComparison.Ordinal))
            "Human annotation visibly marks the ninth-point truncation"

        Expect.isFalse
            (text.Contains("U+2064", System.StringComparison.Ordinal))
            "Ninth code-point identity is outside the visible annotation budget")

    for value in [ "Synthetic Name"; "Synthétic"; "SyntheticName"; "Synthetic😀👩💻" ] do
        rendered Current (fun root -> setSavedName Current root value) (fun language text ->
            let label = MessageCatalogs.render language "field.policyNumber.label" Map.empty

            Expect.isTrue
                (text.Split('\n')
                 |> Array.exists (fun line ->
                     line.StartsWith(label + ":", System.StringComparison.Ordinal)
                     && line.Substring(label.Length + 1).TrimStart(' ') = value))
                "Ordinary text has no warning suffix")

let private retainedTerminalControls () =
    let value = "retained\u001B[31m\r\n\t\b\u009B\u202Ename"

    let verify _ (text: string) =
        for control in [ '\u001B'; '\r'; '\t'; '\b'; '\u009B'; '\u202E' ] do
            Expect.isFalse
                (text.Contains control)
                "Frozen business data cannot emit terminal instructions"

        Expect.isTrue
            (text.Contains "retained\\u{001B}[31m\\u{000D}\\u{000A}")
            "Embedded breaks are visibly data"

    rendered Current (fun root -> setSavedName Current root value) verify

    rendered Accepted (fun root -> setSavedName Accepted root value) verify

    rendered
        Reviewed
        (fun root ->
            let changes =
                (memberPath [ "outcome"; "review"; "presentation"; "changes" ] root).AsArray()

            let change =
                changes
                |> Seq.map nonNull
                |> Seq.find (fun row ->
                    (row["key"] |> nonNull)
                        .GetValue<string>()
                        .EndsWith(".policyNumber", System.StringComparison.Ordinal))

            (change["before"] |> nonNull)["value"] <- JsonValue.Create value
            (change["after"] |> nonNull)["value"] <- JsonValue.Create "safe")
        verify

let private terminalEscapeProfile () =
    let cases =
        [
            "\u001B[31m", "\\u{001B}[31m"
            "\u001B]0;title\u0007", "\\u{001B}]0;title\\u{0007}"
            "\r\n\t\b\u0000\u007F\u0085\u009B",
            "\\u{000D}\\u{000A}\\u{0009}\\u{0008}\\u{0000}\\u{007F}\\u{0085}\\u{009B}"
            "\u061C\u200E\u200F\u202A\u202B\u202C\u202D\u202E",
            "\\u{061C}\\u{200E}\\u{200F}\\u{202A}\\u{202B}\\u{202C}\\u{202D}\\u{202E}"
            "\u2066\u2067\u2068\u2069\u2028\u2029",
            "\\u{2066}\\u{2067}\\u{2068}\\u{2069}\\u{2028}\\u{2029}"
            "literal\\u{001B}", "literal\\\\u{001B}"
            "العربية\u200C\u200D👩‍💻", "العربية\u200C\u200D👩‍💻"
        ]

    for authored, expected in cases do
        Expect.equal (TerminalText.data authored) expected "Independent terminal encoding profile"

    Expect.equal
        (TerminalText.data (String.replicate 10000 "x"))
        (String.replicate 10000 "x")
        "Long data is not silently truncated"

let private terminalDataBoundaries () =
    let dangerous =
        "subject"
        + string (char 27)
        + "[31m"
        + "\r\n\t\b"
        + string (char 0x85)
        + "\u202Ename"

    for language in LocalizationPolicy.languages do
        for text in
            [
                ReplyTextFormat.displayed (RenderingContext.forLanguage language) (Some dangerous)
                UsageText.render language [] [ UsageError.ExtraOperand dangerous ]
            ] do
            Expect.isFalse (text.Contains(char 27)) "Human data must never emit ESC"
            Expect.isFalse (text.Contains('\r')) "Data cannot overwrite a line"
            Expect.isFalse (text.Contains('\b')) "Data cannot erase text"
            Expect.isFalse (text.Contains('\u202E')) "Data cannot reverse its visible identity"

[<Tests>]
let tests =
    testList
        "CLI character warning text"
        [
            testCase
                "retained current, accepted and reviewed business text escapes terminal controls"
                retainedTerminalControls
            testCase
                "terminal encoding escapes controls but preserves Arabic and joining"
                terminalEscapeProfile
            testCase
                "terminal data boundaries escape reply and usage controls"
                terminalDataBoundaries
            testCase
                "invisible supplementary and joining scalars have explicit identities"
                scalarWarnings
            testCase "ordinary combining private-use and emoji scalars do not warn" ordinaryText
            testCase
                "annotation has eight distinct scalar slots with truthful truncation"
                warningBudget
            testCase "current case values warn in every language" currentWarnings
            testCase "core-supplied differing preview sides warn in every language" previewWarnings
            testCase "accepted values warn in every language" acceptedWarnings
            testCase
                "human annotations are bounded and ordinary text stays unannotated"
                humanBudgetAndOrdinaryControl
        ]
