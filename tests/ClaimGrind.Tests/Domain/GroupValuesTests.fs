module ClaimGrind.Tests.GroupValuesTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.TestSupport

[<Tests>]
let tests =
    testList
        "complete typed business groups"
        [
            testCase
                "authored constructors reject incomplete money pairs, duplicate and foreign fields"
                (fun () ->
                    let values = RegistrationInput.values DomainInputs.registration

                    Expect.isError
                        (RegistrationInput.create (
                            values |> List.filter (fst >> (<>) BusinessField.ClaimedAmount)
                        ))
                        "A lone currency is invalid"

                    Expect.isError
                        (RegistrationInput.create (
                            values @ [ BusinessField.IncidentDate, "2026-08-01" ]
                        ))
                        "A field cannot occur twice"

                    Expect.isError
                        (DecisionInput.create values)
                        "Registration values cannot construct a decision"

                    Expect.isOk
                        (RegistrationInput.create values)
                        "A complete authored group remains constructible")
            testCase "admitted constructors enforce value kinds and completeness" (fun () ->
                let values =
                    Registration.values (
                        DomainInputs.admittedRegistration DomainInputs.registration
                    )

                let wrongKind =
                    values
                    |> List.map (fun (field, value) ->
                        field,
                        if field = BusinessField.IncidentDate then
                            Admitted.Name(DomainInputs.name "Synthetic")
                        else
                            value)

                Expect.isError (Registration.create wrongKind) "A name cannot occupy a date field"

                Expect.isError
                    (Registration.create (
                        values |> List.filter (fst >> (<>) BusinessField.ClaimedCurrency)
                    ))
                    "A lone amount is invalid"

                Expect.isOk
                    (Registration.create values)
                    "Complete typed values remain constructible")
        ]
