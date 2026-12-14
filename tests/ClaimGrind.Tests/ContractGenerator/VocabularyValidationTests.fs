module ClaimGrind.Tests.VocabularyValidationTests

open System.Text
open Expecto
open ClaimGrind.ContractGeneration
open ClaimGrind.Json

let private english source =
    match StrictJson.read 4096 (Encoding.UTF8.GetBytes(source: string)) with
    | Ok(JsonValue.Object fields) -> Map.ofList fields
    | _ -> failtest "Invalid test catalog."

let private definition id meaning en ar =
    $$"""{"id":"{{id}}","definition":"{{meaning}}","technicalNames":["{{id}}"],"en":{{en}},"ar":{{ar}}}"""

let private caseEnglish =
    """{"term":"case","stem":"case","forms":["cases"],"rejected":["matter"]}"""

let private caseArabic =
    """{"term":"ملف","stem":"ملف","forms":["ملفات"],"rejected":["قضية"]}"""

let private partyEnglish =
    """{"term":"party","stem":"part","forms":["parties"],"rejected":[]}"""

let private partyArabic =
    """{"term":"طرف","stem":"طرف","forms":[],"rejected":[],"irregular":[{"form":"أطراف","reason":"Broken plural."}]}"""

let private caseDefinition en ar = definition "case" "One claim." en ar

let private partyDefinition en ar =
    definition "party" "A named participant." en ar

let private baseline =
    [
        caseDefinition caseEnglish caseArabic
        partyDefinition partyEnglish partyArabic
    ]

let private table =
    [
        "| Concept | Meaning |"
        "| --- | --- |"
        "| case | One claim. |"
        "| party | A named participant. |"
    ]

let private check definitions glossary concepts source translations =
    let source = english source

    let texts =
        source
        |> Map.map (fun _ ->
            function
            | JsonValue.Object members ->
                members
                |> List.pick (function
                    | "text", JsonValue.String text -> Some text
                    | _ -> None)
            | _ -> failtest "Invalid message fixture.")

    let catalogs = Map [ "en", texts; "ar", Map.ofList translations ]
    let definitions = "{\"concepts\":[" + String.concat "," definitions + "]}"

    VocabularyValidation.verify
        concepts
        [ "en"; "ar" ]
        (Encoding.UTF8.GetBytes definitions)
        glossary
        source
        catalogs

let private verify definitions source translations =
    check definitions table (set [ "case"; "party" ]) source translations

let private basic = """{"fixture.label":{"text":"Case","terms":["case"]}}"""
let private basicArabic = [ "fixture.label", "مَلَفّ" ]

let private reports text returned =
    Expect.isTrue
        (returned |> List.exists (fun (item: string) -> item.Contains(text: string)))
        (String.concat "\n" returned)

[<Tests>]
let tests =
    testList
        "single-lemma vocabulary admission"
        [
            testCase "accepts Arabic combining marks and an explained broken plural" (fun () ->
                verify baseline basic basicArabic
                |> fun errors -> Expect.isEmpty errors "Case and accent folding"

                let source = """{"fixture.label":{"text":"Parties","terms":["party"]}}"""

                verify baseline source [ "fixture.label", "أطراف" ]
                |> fun errors -> Expect.isEmpty errors "Arabic broken plural")
            testCase "refuses two lexemes offered as inflections of one stem" (fun () ->
                let other = caseEnglish.Replace("\"cases\"", "\"cases\",\"claim\"")

                verify [ caseDefinition other caseArabic; baseline[1] ] basic basicArabic
                |> reports "does not contain its stem")
            testCase "refuses a stem shorter than four letters or its whole shorter term" (fun () ->
                let english = caseEnglish.Replace("\"stem\":\"case\"", "\"stem\":\"ca\"")
                let arabic = caseArabic.Replace("\"stem\":\"ملف\"", "\"stem\":\"مل\"")

                for en, ar in [ english, caseArabic; caseEnglish, arabic ] do
                    verify [ caseDefinition en ar; baseline[1] ] basic basicArabic
                    |> reports "stem must have at least four letters or be the whole shorter term")
            testCase "applies the stem rule by script in a synthetic language" (fun () ->
                let verifyTerm language term stem =
                    let other =
                        $$"""{"term":"{{term}}","stem":"{{stem}}","forms":[],"rejected":[]}"""

                    let data =
                        $$"""{"concepts":[{"id":"case","definition":"One claim.","technicalNames":["case"],"en":{{caseEnglish}},"{{language}}":{{other}}}]}"""

                    let catalogs =
                        Map
                            [
                                "en", Map [ "fixture.label", "Case" ]
                                language, Map [ "fixture.label", term ]
                            ]

                    VocabularyValidation.verify
                        (set [ "case" ])
                        [ "en"; language ]
                        (Encoding.UTF8.GetBytes data)
                        (List.take 3 table)
                        (english basic)
                        catalogs

                verifyTerm "el" "περίπτωση" "πε"
                |> reports "stem must have at least four letters"

                verifyTerm "ja" "漢abc" "漢" |> reports "stem must have at least four letters"

                verifyTerm "zz" "𠀀かなカナ한글" "𠀀"
                |> fun errors -> Expect.isEmpty errors "Only letters in the four exempt scripts")
            testCase
                "refuses a form allowed and rejected even when the translation uses it"
                (fun () ->
                    let other = caseArabic.Replace("\"قضية\"", "\"ملف\"")

                    verify [ caseDefinition caseEnglish other; baseline[1] ] basic basicArabic
                    |> reports "both allows and rejects")
            testCase "refuses a form owned by two concepts" (fun () ->
                let shared =
                    """{"term":"party","stem":"part","forms":["parties"],"rejected":[],"irregular":[{"form":"case","reason":"Synthetic collision."}]}"""

                verify [ baseline[0]; partyDefinition shared partyArabic ] basic basicArabic
                |> reports "shares 'case'")
            testCase "longer related case consumes case without an exemption" (fun () ->
                let en =
                    """{"term":"related case","stem":"related case","forms":[],"rejected":[]}"""

                let ar = """{"term":"ملف مرتبط","stem":"ملف مرتبط","forms":[],"rejected":[]}"""

                check
                    (baseline @ [ definition "relatedCase" "A linked claim." en ar ])
                    (table @ [ "| related case | A linked claim. |" ])
                    (set [ "case"; "party"; "relatedCase" ])
                    """{"fixture.label":{"text":"Related case","terms":["relatedCase"]}}"""
                    [ "fixture.label", "ملف مرتبط" ]
                |> fun errors -> Expect.isEmpty errors "The inner concept is consumed")
            testCase
                "duplicate English is grouped by text across key roles and term declarations"
                (fun () ->
                    let source =
                        """{"case.label":{"text":"Case","terms":["case"]},"case.meaning":{"text":"Case","terms":[],"not":[{"term":"case","sense":"A grammar example."}]}}"""

                    let errors =
                        verify baseline source [ "case.label", "ملف"; "case.meaning", "قضية" ]

                    reports "Duplicate English" errors
                    reports "different translations" errors)
            testCase "a grammatically distinct meaning can share the English text" (fun () ->
                let source =
                    """{"case.label":{"text":"Case","terms":["case"]},"case.meaning":{"text":"Case","terms":["case"],"context":"Possessive phrase introducing ownership."}}"""

                verify baseline source [ "case.label", "ملف"; "case.meaning", "الملف" ]
                |> fun errors -> Expect.isEmpty errors "Distinct meaning or grammar is recorded")
            testCase "an irregular form needs a reason" (fun () ->
                let other = partyArabic.Replace(",\"reason\":\"Broken plural.\"", "")

                verify [ baseline[0]; partyDefinition partyEnglish other ] basic basicArabic
                |> reports "irregular form has missing")
            testCase "an undeclared English term still fails" (fun () ->
                verify baseline (basic.Replace("[\"case\"]", "[]")) basicArabic
                |> reports "undeclared English term case")
            testCase "a genuine other sense does not exempt a rejected translation" (fun () ->
                let source =
                    """{"fixture.label":{"text":"Just in case","terms":[],"not":[{"term":"case","sense":"Contingency rather than a claim."}]}}"""

                verify baseline source [ "fixture.label", "تحسبًا" ]
                |> fun errors -> Expect.isEmpty errors "Other sense"

                verify baseline source [ "fixture.label", "قضية" ]
                |> reports "rejected form for case")
        ]
