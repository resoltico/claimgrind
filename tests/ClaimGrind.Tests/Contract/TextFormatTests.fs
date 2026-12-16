module ClaimGrind.Tests.TextFormatTests

open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Tests.CaseBuilders
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Tests.TaskBuilders

let private restored (name: string) =
    let encoded =
        ClaimGrind.Tests.CaseBuilders.opened ()
        |> CaseFamily.snapshot
        |> Option.get
        |> ClaimGrind.RecordFormat.CaseRecord.encodeSnapshot

    let root =
        System.Text.Json.Nodes.JsonNode.Parse(Text.Encoding.UTF8.GetString encoded)
        |> nonNull

    let state = root["state"] |> nonNull
    let fields = state["fields"] |> nonNull
    let registration = fields["registration"] |> nonNull
    registration["policyNumber"] <- System.Text.Json.Nodes.JsonValue.Create name
    registration["insurerClaimReference"] <- System.Text.Json.Nodes.JsonValue.Create name

    root.ToJsonString()
    |> Text.Encoding.UTF8.GetBytes
    |> ClaimGrind.RecordFormat.CaseRecord.decodeSnapshot (opened ()).Reference

let private authored name =
    let values =
        openingInputs.Values
        |> Map.add
            (TaskInputId.Target(InputTarget.Field BusinessField.PolicyNumber))
            (InputValue.Text name)
        |> Map.add
            (TaskInputId.Target(InputTarget.Field BusinessField.InsurerClaimReference))
            (InputValue.Text name)

    InputMap.create values Map.empty |> Option.get

let private format name =
    let values =
        [ BusinessField.PolicyNumber, name; BusinessField.InsurerClaimReference, name ]
        |> RegistrationInput.create
        |> accepted

    Registration.parse values

let private formatBoundaries () =
    for value in [ String('a', 320); String.replicate 80 "😀"; String('\u0001', 320) ] do
        Expect.isOk
            (restored value)
            "Accepted history is judged by format, independently of admission"

        Expect.isOk (format value) "Request format uses the same permanent byte bound"

    for value in [ String('a', 321); String.replicate 81 "😀"; String('\u0001', 321) ] do
        Expect.isError (restored value) "History cannot exceed the byte grammar"
        Expect.isError (format value) "New requests cannot exceed the byte grammar"

let private admissionInsideFormat () =
    Expect.isLessThanOrEqual
        (4 * Identifier.MaximumCharacters)
        Identifier.MaximumBytes
        "Every admitted scalar sequence fits the permanent byte bound"

    let name = String.replicate 80 "😀"

    let decide value =
        openCase (context 1) environment None (Binding.CaseNew Revision.zero) (authored value)

    Expect.isOk (decide name) "320 UTF-8 bytes admit"
    Expect.isOk (format (String.replicate 81 "a")) "Format still admits"
    Expect.isError (decide (String.replicate 81 "a")) "Admission refuses"

let private stewardshipBoundaries () =
    for check in
        [
            ClaimGrind.Domain.Tasks.Case.Void.check
            ClaimGrind.Domain.Tasks.Case.Reinstate.check
        ] do
        let proposed value =
            InputMap.create
                (Map.ofList [ TaskInputId.Target InputTarget.Reason, InputValue.Text value ])
                Map.empty
            |> Option.get

        Expect.isOk (Reason.parse (String('a', 1024))) "Retained reason format boundary admits"

        Expect.isError (Reason.parse (String('a', 1025))) "Retained reason format boundary refuses"

        Expect.isFalse
            (check (proposed (String('a', 1024))) |> List.isEmpty)
            "Offline authoring enforces the smaller current limit"

[<Tests>]
let tests =
    testList
        "permanent text byte bounds"
        [
            testCase
                "identifiers use UTF-8 byte boundaries on requests and restoration"
                formatBoundaries
            testCase
                "new assertions retain the scalar admission limit inside format"
                admissionInsideFormat
            testCase "both reason-bearing acts enforce the format bound" stewardshipBoundaries
        ]
