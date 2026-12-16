namespace ClaimGrind.ContractGeneration

open ClaimGrind.Cli
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json

/// Admit the single Template grammar, language parity and declared producer contracts before publication.
module CatalogValidation =
    let validateIdentity known identity =
        if not (Set.contains identity known) then
            invalidOp ("Unknown core presentation identity: " + identity)

    let private presentationIds () =
        let rec collect =
            function
            | JsonValue.Array items -> items |> List.collect collect
            | JsonValue.Object fields ->
                fields
                |> List.collect (fun (name, value) ->
                    match name, value with
                    | ("labelId" | "shortLabelId" | "reviewedLabelId" | "promptId" | "addLabelId" | "removeLabelId" | "meaningId" | "consequenceId" | "doneId" | "hintId" | "ruleId" | "retainedChoiceLabel"),
                      JsonValue.String key -> [ key ]
                    | _ -> collect value)
            | _ -> []

        [
            ContractCatalog.render ()
            (TaskMetadata.declarationSource () |> System.Text.Encoding.UTF8.GetBytes)
            (TaskMetadata.inputPresentationSource () |> System.Text.Encoding.UTF8.GetBytes)
        ]
        |> List.collect (fun source ->
            source
            |> StrictJson.read System.Int32.MaxValue
            |> Result.defaultWith (fun _ -> invalidOp "Invalid generated presentation metadata.")
            |> collect)
        |> Set.ofList

    let private renderedTerms () =
        Terms.all
        |> List.collect (fun vocabulary -> vocabulary.Labels |> List.map snd)
        |> Set.ofList

    let private producers templates =
        let matches key expected =
            validateIdentity (templates |> Map.keys |> Set.ofSeq) key

            if Template.arguments templates[key] <> expected then
                invalidOp ("Message producer arguments differ: " + key)

        matches "label.operationWindow" (set [ "minutes" ])
        matches PaymentsScreen.progressCaptionId (set [ "paid"; "payable" ])
        matches PresentedValue.absentBalanceMessageId (set [ "currency" ])
        matches "notice.paymentCurrencyMismatch" (set [ "entry"; "decision" ])
        matches "notice.attachmentStoredName" (set [ "stored"; "supplied" ])
        matches "headline.withDetail" (set [ "state"; "detail" ])
        matches "label.reviewNotEntered" (set [ "fields" ])
        matches "label.partyChoice" (set [ "name"; "role" ])
        matches "label.partyChoiceUnnamed" (set [ "role" ])
        matches "label.personChoice" (set [ "person" ])
        matches "label.choiceNotListed" Set.empty

        for KeyValue(_, categories) in Seq.append ListCounts.messages ListCounts.sectionMessages do
            for KeyValue(_, message) in categories do
                matches message (set [ "count" ])

        for KeyValue(_, key) in Affordance.shortLabelIds do
            matches key Set.empty

        for collection in
            TaskDeclarations.all
            |> List.collect _.Collections
            |> List.map _.Collection
            |> List.distinct do
            matches (CollectionPresentation.itemLabelId collection) (set [ "number" ])

        for KeyValue(key, arguments) in CliMessages.contracts do
            matches key arguments

        for KeyValue(key, arguments) in ClaimGrind.Presentation.TimelineEventPresentation.contracts do
            matches key arguments

        for key, arguments in DigestMessage.contracts do
            matches key arguments

        for KeyValue(key, _) in templates do
            if
                key.StartsWith("cli.", System.StringComparison.Ordinal)
                && not (Map.containsKey key CliMessages.contracts)
            then
                matches key Set.empty

        for KeyValue(_, entry) in DiagnosticCode.all do
            let arguments = entry.Parameters |> List.map _.Name |> Set.ofList
            matches entry.MessageKey arguments

            if Map.containsKey (entry.MessageKey + ".gui") templates then
                matches (entry.MessageKey + ".gui") arguments

        for rule in ScalarGuidance.all do
            matches rule.Key (rule.Arguments |> Map.keys |> Set.ofSeq)

    let validateReferences owner keys references =
        let unused = Set.difference keys references

        if not unused.IsEmpty then
            invalidOp ("Unreferenced " + owner + " message keys: " + String.concat ", " unused)

    /// Parameterless core field, input and display labels identify distinct concepts within a locale.
    let validateConceptLabels language (entries: (string * string) list) =
        let isConceptLabel (key: string) =
            key.StartsWith("label.", System.StringComparison.Ordinal)
            || (key.EndsWith(".label", System.StringComparison.Ordinal)
                && (key.StartsWith("field.", System.StringComparison.Ordinal)
                    || key.StartsWith("input.", System.StringComparison.Ordinal)))

        entries
        |> List.filter (fun (key, text) -> isConceptLabel key && not (text.Contains('{')))
        |> List.groupBy (fun (_, text) -> text.Trim().Normalize())
        |> List.iter (fun (text, labels) ->
            if labels.Length > 1 then
                let keys = labels |> List.map fst |> String.concat ", "
                invalidOp ($"{language}: Concept labels share {text}: {keys}."))

    let private countFamily (key: string) =
        let separator = key.LastIndexOf('.')

        if separator > 0 && List.contains key[separator + 1 ..] PluralCategory.categories then
            Some key[.. separator - 1]
        else
            None

    /// A template with a count belongs to a complete cardinal family with one argument contract.
    let validateCountFamilies (templates: Map<string, Template>) =
        for KeyValue(key, template) in templates do
            let arguments = Template.arguments template

            if Set.contains "count" arguments then
                let family =
                    countFamily key
                    |> Option.defaultWith (fun () ->
                        invalidOp ("Count message requires a plural family: " + key))

                for memberId in PluralCategory.messageIds family do
                    match Map.tryFind memberId templates with
                    | Some memberTemplate when Template.arguments memberTemplate = arguments -> ()
                    | _ -> invalidOp ("Incomplete count plural family: " + memberId)

    let validateArgumentKinds message =
        if not (PresentedMessage.validArgumentKinds message) then
            invalidOp ("Template arguments require their declared list shape: " + message.MessageId)

    let validateCatalogs (authored: Map<string, (string * string) list>) =
        MessageRegisters.validateCopy authored
        authored |> Map.iter validateConceptLabels

        if (authored |> Map.keys |> Set.ofSeq) <> Set.ofList LocalizationPolicy.languages then
            invalidOp "Localization languages differ."

        let catalogs =
            authored
            |> Map.map (fun language entries ->
                entries
                |> Messages.catalog
                |> Result.defaultWith (fun issue -> invalidOp (language + ": " + issue))
                |> Messages.templates)

        let english = catalogs["en"]
        let keys = english |> Map.keys |> Set.ofSeq

        validateCountFamilies english

        for KeyValue(id, listArguments) in PresentedMessage.listArguments do
            if not (Set.isSubset listArguments (Template.arguments english[id])) then
                invalidOp ("Missing list parameter in " + id)

        for capability in Capability.all do
            PresentedMessage.authorization capability |> validateArgumentKinds

        let referenceKeys =
            english
            |> Map.toList
            |> List.map (fun (key, template) ->
                if Template.arguments template |> Set.contains "count" then
                    countFamily key |> Option.defaultValue key
                else
                    key)
            |> Set.ofList

        let ui =
            referenceKeys
            |> Set.filter (fun key -> key.StartsWith("ui.", System.StringComparison.Ordinal))

        let cli =
            referenceKeys
            |> Set.filter (fun key -> key.StartsWith("cli.", System.StringComparison.Ordinal))

        validateReferences "browser" ui (AuthoredMessages.references "browser")

        let cliReferences =
            Set.union
                (AuthoredMessages.references "cli")
                (Frames.failureCodes
                 |> List.map (fun code -> "cli.failure." + code)
                 |> Set.ofList)

        validateReferences "CLI" cli cliReferences

        let required =
            Set.union
                (presentationIds ())
                ((TaskDeclarations.all |> List.map _.Id)
                 |> List.choose TaskRouting.act
                 |> List.map PresentationKeys.consequence
                 |> Set.ofList)

        let tokens = renderedTerms ()

        // Rendered vocabulary namespaces come from their validated registry, not a second inventory.
        let families =
            [
                "label"
                "view"
                "endpoint"
                "people"
                "diagnostic"
                "fault"
                "host"
                "notice"
                "scalar"
                "ui"
                "cli"
                "timeline"
                "digest"
                "change"
                "collection"
                "empty"
                "list"
            ]
            @ (Terms.all |> List.map _.Name)

        for key in keys do
            if
                not (
                    families
                    |> List.exists (fun family ->
                        key.StartsWith(family + ".", System.StringComparison.Ordinal))
                )
            then
                invalidOp ("Unknown message family: " + key)

        for KeyValue(language, templates) in catalogs do
            if (templates |> Map.keys |> Set.ofSeq) <> keys then
                invalidOp ("Localization keys differ: " + language)

            for KeyValue(key, template) in templates do
                if Template.arguments template <> Template.arguments english[key] then
                    invalidOp ("Localization arguments differ: " + language + " " + key)

            for key in Set.union required tokens do
                validateIdentity keys key

                if
                    not (key.EndsWith(".rule", System.StringComparison.Ordinal))
                    && not (ScalarGuidance.all |> List.exists (fun guidance -> guidance.Key = key))
                    && Template.arguments templates[key]
                       <> (if key = "endpoint.operation.get.meaning" then
                               set [ "window" ]
                           else
                               Set.empty)
                then
                    invalidOp ("Catalog metadata must not require arguments: " + key)

            producers templates

        catalogs

    let private admitted = lazy (AuthoredMessages.all () |> validateCatalogs)

    let validate () = admitted.Value
