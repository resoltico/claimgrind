module ClaimGrind.Tests.DomainValidationTests

open ClaimGrind.TestSupport


open Expecto
open ClaimGrind.Domain
open ClaimGrind.Tests.CaseBuilders

let private snapshot state =
    ClaimGrind.Domain.Aggregates.CaseFamily.snapshot state |> Option.get

let private isInvalid =
    function
    | Error(Rejection.Input _) -> true
    | _ -> false

let private opening overrides =
    let values = ClaimGrind.Tests.TaskBuilders.openingInputs.Values

    let values =
        overrides
        |> List.fold
            (fun values (field, value) ->
                Map.add
                    (TaskInputId.Target(InputTarget.Field field))
                    (InputValue.Text value)
                    values)
            values

    let input = InputMap.create values Map.empty |> Option.get

    ClaimGrind.Tests.TaskBuilders.openCase
        (ClaimGrind.Tests.TaskBuilders.context 1)
        ClaimGrind.Tests.TaskBuilders.environment
        None
        (Binding.CaseNew Revision.zero)
        input
    |> Result.bind (fun changes ->
        changes
        |> List.fold
            (fun state change ->
                state
                |> Result.bind (fun state ->
                    ClaimGrind.Domain.Aggregates.CaseFamily.apply state change
                    |> Result.map Some
                    |> Result.mapError Rejection.InvalidState))
            (Ok None))
    |> Result.map (Option.get >> snapshot)

let private chronologyTests =
    testList
        "observed dates"
        [
            testCase "future payment is rejected" (fun () ->
                Expect.isTrue
                    (let state = decided ()

                     ClaimGrind.Domain.Tasks.Case.RecordPayment.decide
                         (ClaimGrind.Tests.TaskBuilders.context 3)
                         ClaimGrind.Tests.TaskBuilders.environment
                         (Some(ClaimGrind.Domain.Aggregates.DecisionFacts.fromReplay state))
                         (Binding.PaymentNew(CaseSelector.Id state.Id))
                         (ClaimGrind.Tests.TaskBuilders.paymentInputs "2099-09-08" "750" "EUR")
                     |> isInvalid)
                    "No future payment recorded as done")
        ]

let private restorationTests =
    testList
        "restoration integrity"
        [
            testCase "retained snapshots keep the exact-integer format bound" (fun () ->
                let original = snapshot (opened ())

                let terminal =
                    { original with
                        Revision = CaseFixtures.revision 9007199254740991L
                    }

                Expect.isOk
                    (ClaimGrind.Domain.Aggregates.CaseFamily.validateSnapshot terminal)
                    "The format boundary remains readable"

                Expect.isNone (Revision.create 9007199254740992L) "Beyond safe range")
        ]

let private precisionAndRoundTripTests =
    testList
        "precision and round trips"
        [
            testCase "maximum amount stays exact" (fun () ->
                let maximum = "999999999999999999.99"

                let claim = opening [ BusinessField.ClaimedAmount, maximum ] |> accepted

                Expect.equal
                    (Registration.claimed ((viewFields claim).Registration)
                     |> Option.get
                     |> Money.format)
                    maximum
                    "No rounding")
            testCase "all supported state views rehydrate" (fun () ->
                for state in
                    [
                        opened ()
                        decided ()
                        paid ()
                        opened ()
                        |> apply
                            "case.close"
                            (ClaimGrind.Tests.TaskBuilders.closingInputs "SETTLED")
                        |> accepted
                    ] do
                    let view = snapshot state

                    Expect.isTrue
                        ((ClaimGrind.Domain.Aggregates.CaseFamily.validateSnapshot view
                          |> Result.map (fun () -> view))
                            =
                            Ok view)
                        "Round trip")
        ]

let private decimalGrammarTests =
    testList
        "decimal grammar"
        [
            for index, value in
                [
                    "-1"
                    "+1"
                    "1,20"
                    "01"
                    "1e2"
                    "1.00001"
                    "1000000000000000000"
                    ".5"
                    "NaN"
                    "Infinity"
                    "1."
                    "1\n"
                ]
                |> List.indexed do
                testCase $"invalid decimal case {index + 1:D2}" (fun () ->
                    Expect.isTrue
                        (opening [ BusinessField.ClaimedAmount, value ] |> isInvalid)
                        "Exact decimal grammar")
        ]

let private dateGrammarTests =
    testList
        "date grammar"
        [
            for index, value in
                [ "2026-02-30"; "2026-8-01"; "01/08/2026"; "+10000-01-01" ] |> List.indexed do
                testCase $"invalid date case {index + 1:D2}" (fun () ->
                    Expect.isTrue
                        (opening [ BusinessField.IncidentDate, value ] |> isInvalid)
                        "Calendar grammar")
        ]

let private currencyGrammarTests =
    testList
        "currency grammar"
        [
            for index, value in [ ""; " EUR"; "eur"; "EURO"; "€"; "EUR\n" ] |> List.indexed do
                testCase $"invalid currency case {index + 1:D2}" (fun () ->
                    Expect.isTrue
                        (opening [ BusinessField.ClaimedCurrency, value ] |> isInvalid)
                        "Currency grammar")
        ]

let private authoredUnicodeRoundTrip () =
    for value in [ "نام‌خانوادگی"; "اسم‍"; "é"; "A️" ] do
        let snapshot = opening [ BusinessField.PolicyNumber, value ] |> accepted

        Expect.equal
            (Registration.policyNumber ((viewFields snapshot).Registration)
             |> Option.get
             |> Identifier.format)
            value
            "Authored scalar content remains exact."

        Expect.equal
            (ClaimGrind.Domain.Aggregates.CaseFamily.validateSnapshot snapshot
             |> Result.map (fun () -> snapshot))
            (Ok snapshot)
            "Historical restoration preserves the same text contract."

[<Tests>]
let tests =
    testList
        "domain validation"
        [
            testCase
                "business Unicode preserves joining and authored orthographic selectors through restoration"
                authoredUnicodeRoundTrip
            chronologyTests
            restorationTests
            precisionAndRoundTripTests
            decimalGrammarTests
            dateGrammarTests
            currencyGrammarTests
        ]
