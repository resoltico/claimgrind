module ClaimGrind.Tests.MessageRegisterTests

open System
open Expecto
open ClaimGrind.ContractGeneration

let private update language key text source =
    source
    |> Map.change
        language
        (Option.map (List.map (fun (name, value) -> name, if name = key then text else value)))

let private rejects fragment action =
    let mutable message = ""

    try
        action ()
    with :? InvalidOperationException as error ->
        message <- error.Message

    Expect.stringContains
        message
        fragment
        "The intended register or glossary guard rejects the control"

[<Tests>]
let tests =
    testList
        "message language registers"
        [
            testCase "the real catalogs satisfy register and glossary checks" (fun () ->
                CatalogValidation.validate () |> ignore)
            testCase "duplicated translated concept labels are refused" (fun () ->
                rejects "Concept labels share" (fun () ->
                    CatalogValidation.validateConceptLabels
                        "ko"
                        [ "field.status.label", "상태"; "label.overview", "상태" ]))
            testCase "timeline event sentences obey the GUI terminology register" (fun () ->
                AuthoredMessages.all ()
                |> update "en" "task.case.open.activity" "A snapshot was recorded"
                |> fun source ->
                    rejects "Implementation terminology in GUI copy" (fun () ->
                        MessageRegisters.validateCopy source))
            testCase "wire hints are refused in every language" (fun () ->
                for language in ClaimGrind.Presentation.LocalizationPolicy.languages do
                    AuthoredMessages.all ()
                    |> update language "field.incidentDate.hint" "Use YYYY-MM-DD."
                    |> fun source ->
                        rejects "Wire-format text" (fun () -> MessageRegisters.validateCopy source))
            testCase "a repeated sentence is refused without relying on wire tokens" (fun () ->
                let source = AuthoredMessages.all ()
                let rule = source["en"] |> List.find (fst >> (=) "field.status.rule") |> snd

                source
                |> update "en" "field.status.hint" rule
                |> fun source ->
                    rejects "Repeated sentence" (fun () -> MessageRegisters.validateCopy source))
            testCase
                "missing all-language hint and malformed GUI arguments stop publication"
                (fun () ->
                    let source = AuthoredMessages.all ()

                    let missing =
                        source
                        |> Map.map (fun _ entries ->
                            entries |> List.filter (fst >> ((<>) "field.policyNumber.hint")))

                    rejects "Unknown core presentation identity" (fun () ->
                        CatalogValidation.validateCatalogs missing |> ignore)

                    let changed =
                        source
                        |> Map.map (fun _ entries ->
                            entries
                            |> List.map (fun (k, v) ->
                                k,
                                if k = "diagnostic.CALENDAR_DATE_REQUIRED.gui" then
                                    "Enter {unexpected}."
                                else
                                    v))

                    rejects "Message producer arguments differ" (fun () ->
                        CatalogValidation.validateCatalogs changed |> ignore))
            testCase
                "every domain part, aggregate and role maps to a Presentation concept"
                (fun () ->
                    let expected = ClaimGrind.Presentation.Concept.all |> Set.ofList

                    let mapped =
                        (ClaimGrind.Domain.Vocabulary.all
                            ClaimGrind.Domain.Changes.PartKind.vocabulary
                         |> List.map ClaimGrind.Presentation.Concept.part)
                        @ ([
                            ClaimGrind.Domain.AggregateKind.Family
                            ClaimGrind.Domain.AggregateKind.Person
                           ]
                           |> List.map ClaimGrind.Presentation.Concept.aggregate)
                        @ (ClaimGrind.Domain.Role.all
                           |> List.map ClaimGrind.Presentation.Concept.role)

                    Expect.isTrue
                        (mapped |> List.forall (fun concept -> Set.contains concept expected))
                        "Every mapping is in the closed set")
        ]
