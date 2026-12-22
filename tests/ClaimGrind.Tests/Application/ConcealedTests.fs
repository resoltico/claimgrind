module ClaimGrind.Tests.ConcealedTests

open System
open Expecto
open ClaimGrind.Application.ReadModel

/// A record shaped like a read-model row that captures private values beside public ones.
type private Row =
    {
        Reference: string
        Amount: Concealed<decimal>
        FollowUp: Concealed<DateOnly>
        Responsible: Concealed<Guid>
        Dues: Concealed<DateOnly> array
    }

let private amount = 9876543.21m
let private followUp = DateOnly(2091, 7, 13)
let private responsible = Guid.Parse "5eaf0d1e-7a11-4c0d-9e1d-c0ffee5ec2e7"

let private planted =
    [ "9876543"; "2091"; "07/13"; "7/13"; "5eaf0d1e"; "c0ffee5ec2e7" ]

let private row =
    {
        Reference = "PUBLIC-REF"
        Amount = Concealed amount
        FollowUp = Concealed followUp
        Responsible = Concealed responsible
        Dues = [| Concealed followUp |]
    }

let private absent (rendering: string) (form: string) =
    for value in planted do
        Expect.isFalse (rendering.Contains value) $"{form} does not show the private value {value}"

    Expect.isTrue
        (rendering.Contains "<concealed>" || form.StartsWith "exception")
        $"{form} shows the placeholder"

[<Tests>]
let tests =
    testList
        "concealed values"
        [
            testCase "formatting never shows a concealed value"
            <| fun () ->
                absent (sprintf "%A" row) "%A of a row"
                absent (sprintf "%A" row.Amount) "%A of a value"
                absent (sprintf "%O" row) "%O of a row"
                absent (string row) "string of a row"
                absent (row.ToString()) "ToString of a row"
                absent (string row.FollowUp) "string of a value"
                absent $"{row.Responsible}" "interpolation of a value"
                absent $"{row}" "interpolation of a row"
                absent (sprintf "%A" row.Dues) "%A of an array"

                let failure =
                    try
                        failwithf "Could not apply %A" row
                    with error ->
                        error

                absent failure.Message "exception message"
                absent (failure.ToString()) "exception text"

                let wrapped = InvalidOperationException($"Row {row} failed", failure)
                absent (wrapped.ToString()) "exception text with an inner exception"

            testCase "the value stays available to the code that reads it"
            <| fun () ->
                Expect.equal row.Amount.Reveal amount "The amount"
                Expect.equal row.FollowUp.Reveal followUp "The date"
                Expect.equal row.Responsible.Reveal responsible "The actor"
        ]
