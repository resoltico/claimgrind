namespace ClaimGrind.Presentation

open System
open ClaimGrind.Json

/// Language and display preferences are independent, finite consumer capabilities.
module LocalizationPolicy =
    let languageOptions =
        [
            {|
                value = "en"
                required = true
                label = "English"
                direction = "ltr"
                displayLocale = "en-GB"
            |}
            {|
                value = "lv"
                required = true
                label = "Latviešu"
                direction = "ltr"
                displayLocale = "lv-LV"
            |}
            {|
                value = "ar"
                required = true
                label = "العربية"
                direction = "rtl"
                displayLocale = "ar-AE"
            |}
            {|
                value = "ko"
                required = false
                label = "한국어"
                direction = "ltr"
                displayLocale = "ko-KR"
            |}
            {|
                value = "zh-Hans"
                required = false
                label = "简体中文"
                direction = "ltr"
                displayLocale = "zh-CN"
            |}
            {|
                value = "zh-Hant"
                required = false
                label = "繁體中文"
                direction = "ltr"
                displayLocale = "zh-TW"
            |}
            {|
                value = "ja"
                required = false
                label = "日本語"
                direction = "ltr"
                displayLocale = "ja-JP"
            |}
            {|
                value = "es"
                required = false
                label = "Español"
                direction = "ltr"
                displayLocale = "es-ES"
            |}
            {|
                value = "de"
                required = false
                label = "Deutsch"
                direction = "ltr"
                displayLocale = "de-DE"
            |}
        ]

    let languages = languageOptions |> List.map _.value
    let pseudolanguage = "en-XA"

    // Written Chinese defaults follow CLDR; an explicit script takes precedence over region.
    let languageAliases =
        [
            "zh", "zh-Hans"
            "zh-CN", "zh-Hans"
            "zh-SG", "zh-Hans"
            "zh-TW", "zh-Hant"
            "zh-HK", "zh-Hant"
            "zh-MO", "zh-Hant"
        ]
        |> Map.ofList

    let tryLanguage (tag: string) =
        let choices =
            (languages |> List.map (fun language -> language, language))
            @ Map.toList languageAliases

        let rec lookup (candidate: string) =
            match
                choices
                |> List.tryFind (fun (range, _) ->
                    String.Equals(range, candidate, StringComparison.OrdinalIgnoreCase))
            with
            | Some(_, language) -> Some language
            | None ->
                let separator = candidate.LastIndexOf '-'

                if separator < 0 then
                    None
                else
                    lookup candidate[.. separator - 1]

        if String.IsNullOrWhiteSpace tag || tag.Length > 64 then
            None
        else
            lookup tag

    let languageOption language =
        languageOptions |> List.find (fun option -> option.value = language)

    let displayOptions =
        [
            {|
                value = "en-GB"
                language = "en"
                label = "English — United Kingdom"
                mediumDatePattern = "d MMM yyyy"
                listSeparator = ", "
            |}
            {|
                value = "en-US"
                language = "en"
                label = "English — United States"
                mediumDatePattern = "MMM d, yyyy"
                listSeparator = ", "
            |}
            {|
                value = "lv-LV"
                language = "lv"
                label = "Latviešu — Latvija"
                mediumDatePattern = "yyyy. 'gada' d. MMM"
                listSeparator = ", "
            |}
            {|
                value = "ar-EG"
                language = "ar"
                label = "العربية — مصر"
                mediumDatePattern = "dd\u200f'/'MM\u200f'/'yyyy"
                listSeparator = "، "
            |}
            {|
                value = "ar-AE"
                language = "ar"
                label = "العربية — الإمارات العربية المتحدة"
                mediumDatePattern = "dd\u200f'/'MM\u200f'/'yyyy"
                listSeparator = "، "
            |}
            {|
                value = "de-DE"
                language = "de"
                label = "Deutsch — Deutschland"
                mediumDatePattern = "dd.MM.yyyy"
                listSeparator = ", "
            |}
            {|
                value = "fr-FR"
                language = "fr"
                label = "Français — France"
                mediumDatePattern = "d MMM yyyy"
                listSeparator = ", "
            |}
            {|
                value = "ko-KR"
                language = "ko"
                label = "한국어 — 대한민국"
                mediumDatePattern = "yyyy. M. d."
                listSeparator = ", "
            |}
            {|
                value = "zh-CN"
                language = "zh-Hans"
                label = "中文 — 中国大陆"
                mediumDatePattern = "yyyy'年'M'月'd'日'"
                listSeparator = "、"
            |}
            {|
                value = "zh-TW"
                language = "zh-Hant"
                label = "中文 — 台灣"
                mediumDatePattern = "yyyy'年'M'月'd'日'"
                listSeparator = "、"
            |}
            {|
                value = "zh-HK"
                language = "zh-Hant"
                label = "中文 — 香港"
                mediumDatePattern = "yyyy'年'M'月'd'日'"
                listSeparator = "、"
            |}
            {|
                value = "ja-JP"
                language = "ja"
                label = "日本語 — 日本"
                mediumDatePattern = "yyyy'/'MM'/'dd"
                listSeparator = "、"
            |}
            {|
                value = "es-ES"
                language = "es"
                label = "Español — España"
                mediumDatePattern = "d MMM yyyy"
                listSeparator = ", "
            |}
            {|
                value = "es-MX"
                language = "es"
                label = "Español — México"
                mediumDatePattern = "d MMM yyyy"
                listSeparator = ", "
            |}
            {|
                value = "es-AR"
                language = "es"
                label = "Español — Argentina"
                mediumDatePattern = "d MMM yyyy"
                listSeparator = ", "
            |}
            {|
                value = "de-AT"
                language = "de"
                label = "Deutsch — Österreich"
                mediumDatePattern = "dd.MM.yyyy"
                listSeparator = ", "
            |}
            {|
                value = "de-CH"
                language = "de"
                label = "Deutsch — Schweiz"
                mediumDatePattern = "dd.MM.yyyy"
                listSeparator = ", "
            |}
        ]

    let displayLocales = displayOptions |> List.map _.value

    let displayOption locale =
        displayOptions |> List.find (fun option -> option.value = locale)

    let defaultLanguage = "en"
    let defaultDisplayLocale = "en-GB"

    let accents = [ "green"; "blue" ]
    let modes = [ "system"; "light"; "dark" ]

    type Translation = { Text: string; Source: string }

    type Issue =
        {
            Language: string
            Key: string
            Reason: string
        }

    /// Publication requires every offered language, independently of development fallback policy.
    let releaseReady (issues: Issue list) = List.isEmpty issues

    let sourceHash (text: string) =
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes text)
        |> Convert.ToHexStringLower
        |> fun value -> value[..11]

    /// English owns every key. A translation is current only for its exact English source.
    let resolve language (english: Map<string, string>) (translated: Map<string, Translation>) =
        for KeyValue(key, _) in translated do
            if not (Map.containsKey key english) then
                invalidOp ("Unknown translation key: " + language + " " + key)

        let entries =
            english
            |> Map.map (fun key original ->
                match Map.tryFind key translated with
                | Some entry when entry.Source = sourceHash original -> entry.Text
                | _ -> original)

        let issues =
            english
            |> Map.toList
            |> List.choose (fun (key, original) ->
                let reason =
                    match Map.tryFind key translated with
                    | None -> Some "missing"
                    | Some entry when entry.Source <> sourceHash original -> Some "stale"
                    | _ -> None

                reason
                |> Option.map (fun reason ->
                    {
                        Language = language
                        Key = key
                        Reason = reason
                    }))

        entries, issues

    let private fields owner bytes =
        match ClaimGrind.Json.StrictJson.read Int32.MaxValue bytes with
        | Ok(ClaimGrind.Json.JsonValue.Object fields) -> fields
        | _ -> invalidOp ("Invalid localization object: " + owner)

    let private unique owner pairs =
        let entries = List.collect id pairs
        let result = Map.ofList entries

        if result.Count <> entries.Length then
            invalidOp ("Duplicate localization key: " + owner)

        result

    /// Keep authored English metadata available to publication checks.
    let readEnglish sources =
        sources |> List.map (fields "en") |> unique "en"

    let englishTexts authoredEnglish =
        authoredEnglish
        |> Map.map (fun key value ->
            match value with
            | JsonValue.Object members ->
                match List.tryFind (fst >> (=) "text") members with
                | Some(_, JsonValue.String text) -> text
                | _ -> invalidOp ("English localization requires text: " + key)
            | _ -> invalidOp ("English localization requires a message entry: " + key))

    // A recorded reference identifies the fluent review of the locale's authored catalogs.
    let private fluentReviews: Map<string, string> = Map.empty

    let private requireMachineMade language key properties =
        if
            not (Map.containsKey language fluentReviews)
            && Map.tryFind "machineMade" properties <> Some(JsonValue.Boolean true)
        then
            invalidOp ($"Unreviewed translation requires machineMade: {language} {key}.")

    let readTranslations language translatedSources =
        translatedSources
        |> List.map (fun bytes ->
            fields language bytes
            |> List.map (fun (key, value) ->
                match value with
                | ClaimGrind.Json.JsonValue.Object members ->
                    match Map.ofList members with
                    | properties when
                        properties.ContainsKey "text"
                        && properties.ContainsKey "source"
                        && (members.Length = 2
                            || (members.Length = 3
                                && Map.tryFind "machineMade" properties =
                                    Some(ClaimGrind.Json.JsonValue.Boolean true)))
                        ->
                        requireMachineMade language key properties

                        match properties["text"], properties["source"] with
                        | ClaimGrind.Json.JsonValue.String text,
                          ClaimGrind.Json.JsonValue.String source when
                            System.Text.RegularExpressions.Regex.IsMatch(
                                source,
                                @"^[0-9a-f]{12}\z",
                                System.Text.RegularExpressions.RegexOptions.CultureInvariant
                            )
                            ->
                            key, { Text = text; Source = source }
                        | _ ->
                            invalidOp (
                                "Invalid translation text or source: " + language + " " + key
                            )
                    | _ ->
                        invalidOp (
                            "Translation requires text and source: " + language + " " + key
                        )
                | _ -> invalidOp ("Translation requires text and source: " + language + " " + key)))
        |> unique language

    /// Parse authored resources without filesystem, assembly or HTTP access.
    let load language englishSources translatedSources =
        if not (List.contains language languages) then
            invalidArg (nameof language) "Unknown localization language."

        let english = readEnglish englishSources |> englishTexts

        if language = "en" then
            english, []
        else
            resolve language english (readTranslations language translatedSources)

    let browserCatalog (entries: (string * string) list) =
        let values predicate =
            entries
            |> List.filter (fst >> predicate)
            |> List.map (fun (key, value) -> key, JsonValue.String value)
            |> JsonValue.Object

        let chrome (key: string) =
            key.StartsWith("ui.", StringComparison.Ordinal)

        let core (key: string) =
            not (chrome key) && not (key.StartsWith("cli.", StringComparison.Ordinal))

        JsonValue.Object [ "core", values core; "chrome", values chrome ]
        |> CanonicalWriter.bytes
