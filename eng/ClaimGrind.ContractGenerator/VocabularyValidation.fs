namespace ClaimGrind.ContractGeneration

open System
open System.Globalization
open System.Text
open System.Text.RegularExpressions
open ClaimGrind.Json
open Meziantou.Framework

/// Check the glossary and the human-language uses of its declared concepts.
module VocabularyValidation =
    let private normalize (text: string) =
        let arabicMark (character: char) =
            CharUnicodeInfo.GetUnicodeCategory character = UnicodeCategory.NonSpacingMark
            && ((character >= '\u0600' && character <= '\u08FF')
                || (character >= '\uFB50' && character <= '\uFEFF'))

        text.Normalize(NormalizationForm.FormC).ToLowerInvariant().Replace("ß", "ss")
        |> Seq.filter (fun character -> character <> '\u0640' && not (arabicMark character))
        |> Array.ofSeq
        |> String

    let private plain text =
        Regex.Replace(text, @"\{[A-Za-z][A-Za-z0-9_]*\}", "") |> normalize

    let private objectAt owner =
        function
        | JsonValue.Object fields -> Map.ofList fields
        | _ -> invalidOp ($"{owner} must be an object.")

    let private arrayAt owner =
        function
        | JsonValue.Array entries -> entries
        | _ -> invalidOp ($"{owner} must be an array.")

    let private textAt owner =
        function
        | JsonValue.String text when not (String.IsNullOrWhiteSpace text) -> text
        | _ -> invalidOp ($"{owner} requires nonblank text.")

    let private field name owner source =
        Map.tryFind name source
        |> Option.defaultWith (fun () -> invalidOp ($"{owner} requires {name}."))

    let private fieldsOf owner required permitted source =
        let entries = objectAt owner source
        let actual = entries |> Map.keys |> Set.ofSeq

        if not (Set.isSubset required actual && Set.isSubset actual permitted) then
            invalidOp ($"{owner} has missing or unknown properties.")

        entries

    let private strings owner data =
        arrayAt owner data |> List.map (textAt owner)

    type private Lexeme =
        {
            Term: string
            Accepted: string list
            Rejected: string list
        }

    let private letterCount (text: string) =
        text.EnumerateRunes() |> Seq.filter Rune.IsLetter |> Seq.length

    let private usesEastAsianScripts (term: string) =
        let letters = term.EnumerateRunes() |> Seq.filter Rune.IsLetter |> Seq.toList

        not letters.IsEmpty
        && (letters
            |> List.forall (fun rune ->
                match UnicodeScripts.GetScript rune with
                | UnicodeScript.Han
                | UnicodeScript.Hiragana
                | UnicodeScript.Katakana
                | UnicodeScript.Hangul -> true
                | _ -> false))

    let private lexeme owner data =
        let required = set [ "term"; "stem"; "forms"; "rejected" ]
        let optional = set [ "irregular"; "machineMade" ]
        let entry = fieldsOf owner required (Set.union required optional) data
        let term = textAt owner entry["term"]
        let stemText = textAt owner entry["stem"]
        let stem = normalize stemText

        if not (usesEastAsianScripts term) then
            let valid =
                if letterCount term < 4 then
                    stem = normalize term
                else
                    letterCount stemText >= 4

            if not valid then
                invalidOp (
                    $"{owner} stem must have at least four letters or be the whole shorter term."
                )

        let regular = term :: strings owner entry["forms"] |> List.map normalize

        if
            String.IsNullOrWhiteSpace stem
            || (regular
                |> List.exists (fun form -> not (form.Contains(stem, StringComparison.Ordinal))))
        then
            invalidOp ($"{owner} has a form that does not contain its stem.")

        let irregular =
            Map.tryFind "irregular" entry
            |> Option.map (arrayAt owner)
            |> Option.defaultValue []
            |> List.map (fun data ->
                let expected = set [ "form"; "reason" ]
                let entry = fieldsOf (owner + " irregular form") expected expected data
                let form = textAt owner entry["form"] |> normalize
                textAt (owner + " irregular reason") entry["reason"] |> ignore

                if
                    String.IsNullOrWhiteSpace form || form.Contains(stem, StringComparison.Ordinal)
                then
                    invalidOp (
                        $"{owner} declares an irregular form that contains its stem or is empty."
                    )

                form)

        match Map.tryFind "machineMade" entry with
        | Some(JsonValue.Boolean true)
        | None -> ()
        | _ -> invalidOp ($"{owner} has an invalid machine-made mark.")

        let accepted = regular @ irregular

        if (Set.ofList accepted).Count <> accepted.Length then
            invalidOp ($"{owner} repeats an approved form.")

        let rejected = strings owner entry["rejected"] |> List.map normalize

        if List.exists String.IsNullOrWhiteSpace rejected then
            invalidOp ($"{owner} has an empty rejected form.")

        {
            Term = term
            Accepted = accepted
            Rejected = rejected
        }

    type private Definition =
        {
            Id: string
            Meaning: string
            Languages: Map<string, Lexeme>
        }

    let private definition languages data =
        let required = set ("id" :: "definition" :: "technicalNames" :: languages)
        let entry = fieldsOf "Concept" required required data
        let id = textAt "Concept id" entry["id"]
        let names = strings id entry["technicalNames"]

        if
            names.IsEmpty
            || (names |> List.exists (fun name -> name.Contains("->") || name.Contains('→')))
        then
            invalidOp ($"{id} needs current technical names.")

        {
            Id = id
            Meaning = textAt id entry["definition"]
            Languages =
                languages
                |> List.map (fun language -> language, lexeme ($"{language}/{id}") entry[language])
                |> Map.ofList
        }

    [<NoComparison; NoEquality>]
    type private Pattern =
        {
            Concept: string
            Expression: Regex
            Length: int
        }

    let private pattern language concept (form: string) =
        let escaped = Regex.Escape form

        let expression =
            if language = "en" then
                $@"(?<!\w){escaped}(?!\w)"
            else
                escaped

        {
            Concept = concept
            Expression = Regex(expression, RegexOptions.CultureInvariant)
            Length = form.Length
        }

    let private patterns language definitions =
        let declared =
            definitions |> List.map (fun concept -> concept.Id, concept.Languages[language])

        let index getForms =
            declared
            |> List.collect (fun (id, value) -> getForms value |> List.map (fun form -> form, id))

        let accepted = index _.Accepted
        let rejected = index _.Rejected
        let rejectedForms = rejected |> List.map fst |> Set.ofList

        for form, entries in List.groupBy fst accepted do
            if entries.Length > 1 then
                invalidOp ($"{language} shares '{form}' between multiple concepts.")

            if Set.contains form rejectedForms then
                invalidOp ($"{language} both allows and rejects '{form}'.")

        let compile = List.map (fun (form, id) -> pattern language id form)
        accepted |> compile |> List.sortByDescending _.Length, compile rejected

    let private matches (accepted: Pattern list) (text: string) =
        let used = Array.zeroCreate<bool> text.Length

        let mark found (pattern: Pattern) =
            pattern.Expression.Matches text
            |> Seq.fold
                (fun found matched ->
                    let indices = [ matched.Index .. matched.Index + matched.Length - 1 ]

                    if indices |> List.exists (fun index -> used[index]) then
                        found
                    else
                        for index in indices do
                            used[index] <- true

                        Set.add pattern.Concept found)
                found

        let concepts = List.fold mark Set.empty accepted

        let remaining =
            text
            |> Seq.mapi (fun index character -> if used[index] then '\u0000' else character)
            |> Array.ofSeq
            |> String

        concepts, remaining

    type private Message =
        {
            Text: string
            Terms: Set<string>
            OtherSenses: Set<string>
            Context: string option
        }

    let private message concepts key entry =
        let required = set [ "text"; "terms" ]

        let source =
            fieldsOf key required (Set.union required (set [ "not"; "context" ])) entry

        let terms = strings key source["terms"]

        let otherSenses =
            Map.tryFind "not" source
            |> Option.map (arrayAt key)
            |> Option.defaultValue []
            |> List.map (fun entry ->
                let required = set [ "term"; "sense" ]
                let note = fieldsOf (key + " other sense") required required entry
                textAt (key + " other sense") note["sense"] |> ignore
                textAt key note["term"])

        let declared = terms @ otherSenses

        if
            (Set.ofList declared).Count <> declared.Length
            || not (Set.isSubset (Set.ofList declared) concepts)
        then
            invalidOp ($"{key} declares conflicting, repeated or unknown concepts.")

        {
            Text = textAt key (field "text" key source)
            Terms = Set.ofList terms
            OtherSenses = Set.ofList otherSenses
            Context = Map.tryFind "context" source |> Option.map (textAt (key + " context"))
        }

    let private duplicateIssues messages catalogs =
        [
            for _, group in messages |> Map.toList |> List.groupBy (snd >> _.Text) do
                if group.Length > 1 then
                    let keys = group |> List.map fst |> String.concat ", "
                    let contexts = group |> List.choose (snd >> _.Context)

                    let unqualified =
                        group
                        |> List.choose (fun (key, entry) ->
                            if entry.Context.IsNone then Some key else None)

                    if unqualified.Length > 1 || (Set.ofList contexts).Count <> contexts.Length then
                        yield "Duplicate English requires distinct meaning or grammar: " + keys

                    if unqualified.Length > 1 then
                        for KeyValue(language, entries) in catalogs do
                            let variants =
                                unqualified
                                |> List.choose (fun key -> Map.tryFind key entries)
                                |> Set.ofList

                            if variants.Count > 1 then
                                yield
                                    $"{language}: unqualified duplicate messages have different translations: {keys}"
        ]

    let private termIssues
        languages
        definitions
        messages
        (catalogs: Map<string, Map<string, string>>)
        =
        let byLanguage =
            languages
            |> List.map (fun language -> language, patterns language definitions)
            |> Map.ofList

        [
            for KeyValue(key, entry) in messages do
                for language in languages do
                    let location = $"{language}/{key}"

                    match Map.tryFind key catalogs[language] with
                    | None -> yield $"{location}: missing translation."
                    | Some text ->
                        let allowed, rejected = byLanguage[language]
                        let normalized = plain text
                        let present, remaining = matches allowed normalized

                        let expected =
                            if language = "en" then
                                Set.union entry.Terms entry.OtherSenses
                            else
                                entry.Terms

                        for concept in Set.difference expected present do
                            yield $"{location}: missing form of {concept}."

                        if language = "en" then
                            for concept in Set.difference present expected do
                                yield $"{location}: undeclared English term {concept}."

                        let rejectText = if language = "en" then normalized else remaining

                        for item in rejected do
                            if item.Expression.IsMatch rejectText then
                                yield $"{location}: rejected form for {item.Concept}."
        ]
        |> List.distinct

    let verify
        concepts
        languages
        source
        glossary
        english
        (catalogs: Map<string, Map<string, string>>)
        =
        try
            let required = Set.singleton "concepts"

            let root =
                match StrictJson.read Int32.MaxValue source with
                | Ok data -> fieldsOf "Vocabulary" required required data
                | Error _ -> invalidOp "Invalid vocabulary JSON."

            let definitions =
                arrayAt "Concepts" root["concepts"] |> List.map (definition languages)

            let identities = List.map _.Id definitions

            if Set.ofList identities <> concepts || identities.Length <> concepts.Count then
                invalidOp "Vocabulary definitions do not cover the closed Presentation concept set."

            let expected =
                definitions
                |> List.map (fun value ->
                    let term = value.Languages["en"].Term
                    $"| {term} | {value.Meaning} |")

            let recorded =
                glossary
                |> Seq.filter (fun (line: string) ->
                    line.StartsWith("| ", StringComparison.Ordinal))
                |> Seq.skip 2
                |> List.ofSeq

            if expected <> recorded then
                invalidOp "The glossary definitions differ from the Presentation concept set."

            let messages = Map.map (message concepts) english

            duplicateIssues messages catalogs
            @ termIssues languages definitions messages catalogs
        with :? InvalidOperationException as error ->
            [ error.Message ]
