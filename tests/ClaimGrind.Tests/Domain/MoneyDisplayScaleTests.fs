module ClaimGrind.Tests.MoneyDisplayScaleTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.TestSupport

[<Tests>]
let tests =
    testList
        "core money display scale"
        [
            testCase
                "ISO display data has its pinned publication shape independently of eligibility"
                (fun () ->
                    Expect.equal
                        CurrencyMinorUnits.all.Count
                        165
                        "SIX 2026-09-17 has 165 distinct codes with numeric units"

                    Expect.equal
                        (CurrencyMinorUnits.all |> Map.values |> Seq.countBy id |> Map.ofSeq)
                        (Map.ofList [ 0, 17; 2, 139; 3, 7; 4, 2 ])
                        "The independent source distribution protects the vendored set"

                    Expect.equal
                        CurrencyMinorUnits.maximumOffered
                        3
                        "Offered currencies cap amount precision"

                    for code in [ "CLF"; "UYW" ] do
                        Expect.equal
                            CurrencyMinorUnits.all[code]
                            4
                            "Retain the complete reference table"

                        Expect.isError
                            (Currency.parse code)
                            "These four-place codes are outside the offered set"

                    for code in [ "ZZZ"; "XAU"; "XXX" ] do
                        Expect.isNone
                            (Map.tryFind code CurrencyMinorUnits.all)
                            "Unknown and N.A. values prescribe no minimum")
            testCase "money rejects fractional digits beyond each currency's minor units" (fun () ->
                for amount, currency, expected in
                    [
                        "100.000", "EUR", 2
                        "1234.56", "EUR", 2
                        "150000.000", "JPY", 0
                        "1", "JPY", 0
                        "0.01", "USD", 2
                        "1", "BHD", 3
                        "1.234", "KWD", 3
                    ] do
                    Expect.equal
                        (Money.displayScale (DomainInputs.money amount currency))
                        expected
                        "Valid currency scale preserves every accepted digit"

                let parse amount currency =
                    MoneyInput.parse
                        BusinessField.ClaimedAmount
                        BusinessField.ClaimedCurrency
                        { Amount = amount; Currency = currency }

                for amount, currency, violation in
                    [
                        "1.234", "EUR", Violation.MoneyFractionDigits 2
                        "1.5", "JPY", Violation.MoneyWholeNumbers "JPY"
                        "0.001", "EUR", Violation.MoneyFractionDigits 2
                    ] do
                    Expect.equal
                        (parse amount currency)
                        (Error [ BusinessField.ClaimedAmount, violation ])
                        "The amount issue carries the maximum for its currency"

                Expect.isOk (parse "1.234" "KWD") "Three minor digits are usable"

                Expect.equal
                    CodeVocabularies.currencies.Length
                    155
                    "All offered currencies are covered"

                for code in CodeVocabularies.currencies do
                    Expect.isOk (parse "1" code) code

                for code in [ "EUR"; "JPY"; "BHD" ] do
                    Expect.equal
                        (Money.displayScale (DomainInputs.money "100.000" code))
                        (Money.displayScale (DomainInputs.money "100" code))
                        "Trailing-zero input is an independent negative witness against stored decimal scale")
        ]
