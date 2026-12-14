module ClaimGrind.Tests.Tasks.CaseCorrectTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Tests.TaskBuilders

module Correct = ClaimGrind.Domain.Tasks.Case.Correct

[<Tests>]
let tests =
    testList
        "task case.correct"
        [
            testCase "simultaneous chronology corrections use both proposed groups" (fun () ->
                let state = decided ()

                let values =
                    inputs
                        [
                            text (InputTarget.Field BusinessField.ReceivedDate) "2026-03-01"
                            text (InputTarget.Field BusinessField.PaymentDecisionDate) "2026-03-02"
                        ]

                let after =
                    Correct.decide
                        (context 3)
                        environment
                        (Some(DecisionFacts.fromReplay state))
                        (caseBinding state)
                        values
                    |> accepted
                    |> apply state

                let content = after.Case.Value.Content |> Option.get

                Expect.equal
                    (CalendarDate.format (
                        Registration.receivedDate content.Registration |> Option.get
                    ))
                    "2026-03-01"
                    "Registration correction"

                Expect.equal
                    (content.Finance.Decision |> Option.map (Decision.date >> CalendarDate.format))
                    (Some "2026-03-02")
                    "Decision correction")
            testCase "no-op and missing group refuse while paid decisions can be cleared" (fun () ->
                let state = decided ()

                Correct.decide
                    (context 3)
                    environment
                    (Some(DecisionFacts.fromReplay state))
                    (caseBinding state)
                    InputMap.empty
                |> expectRefusal (Refusal.NoChanges)

                let closed = family () |> setCase Lifecycle.Active CaseStatus.Closed

                Correct.decide
                    (context 3)
                    environment
                    (Some(DecisionFacts.fromReplay closed))
                    (caseBinding closed)
                    clearDecision
                |> expectRefusal (Refusal.Case CaseRefusal.CorrectionRequiresExistingValue)

                let paid = state |> pay 3 "2026-02-02" "10"

                Correct.decide
                    (context 4)
                    environment
                    (Some(DecisionFacts.fromReplay paid))
                    (caseBinding paid)
                    clearDecision
                |> accepted
                |> apply paid
                |> fun cleared ->
                    Expect.equal cleared.Payments paid.Payments "Clearing keeps all entries"

                let offer =
                    Correct.availability
                        environment
                        (Some(DecisionFacts.fromReplay paid))
                        (caseBinding paid)

                Expect.equal
                    offer.Choices[TaskInputId.Target(InputTarget.Group RecordGroup.Decision)]
                    [ "CLEAR" ]
                    "Core offers clearing even with payment entries")
            testCase "only asserted groups require their respective capabilities" (fun () ->
                let state = decided ()

                let registrar =
                    AccessView.ofActor (
                        Some
                            {
                                Actor = actor
                                Grants =
                                    [
                                        {
                                            Role = Role.CaseRegistrar
                                            Scope = Scope.Installation
                                        }
                                    ]
                            }
                    )

                let environment =
                    { environment with
                        Requester = registrar
                    }

                Expect.isOk
                    (Correct.decide
                        (context 3)
                        environment
                        (Some(DecisionFacts.fromReplay state))
                        (caseBinding state)
                        (inputs [ text (InputTarget.Field BusinessField.PolicyNumber) "Corrected" ]))
                    "No decision assertion"

                Correct.decide
                    (context 3)
                    environment
                    (Some(DecisionFacts.fromReplay state))
                    (caseBinding state)
                    clearDecision
                |> expectRefusal (Refusal.Access(AccessRefusal.NotAuthorized Capability.Decide)))
            testCase
                "closed paid corrections preserve payments and all independent current assertion issues"
                (fun () ->
                    let state =
                        decided ()
                        |> pay 3 "2026-02-02" "25"
                        |> setCase Lifecycle.Active CaseStatus.Closed

                    let context = context 5

                    let context =
                        { context with
                            Decision =
                                { context.Decision with
                                    BusinessDate = Some(System.DateOnly(2025, 12, 31))
                                }
                        }

                    let after =
                        Correct.decide
                            context
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            (caseBinding state)
                            (inputs
                                [
                                    text (InputTarget.Field BusinessField.PayableAmount) "1200.000"
                                    text (InputTarget.Field BusinessField.PayableCurrency) "EUR"
                                ])
                        |> accepted
                        |> apply state

                    Expect.equal
                        after.Case.Value.Status
                        CaseStatus.Closed
                        "Correction does not reopen"

                    Expect.equal after.Payments state.Payments "Every accepted entry is retained"

                    let invalid =
                        inputs
                            [
                                text (InputTarget.Field BusinessField.IncidentDate) "2026-11-20"
                                text (InputTarget.Field BusinessField.ReceivedDate) "2026-11-21"
                                text
                                    (InputTarget.Field BusinessField.PolicyNumber)
                                    (String.replicate 201 "A")
                                text
                                    (InputTarget.Field BusinessField.InsurerClaimReference)
                                    (String.replicate 201 "B")
                                text
                                    (InputTarget.Field BusinessField.PaymentDecisionDate)
                                    "2026-11-20"
                            ]

                    let issues =
                        Correct.decide
                            (ClaimGrind.Tests.TaskBuilders.context 5)
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            (caseBinding state)
                            invalid
                        |> expectInputs

                    Expect.equal
                        (issues |> List.map _.Input)
                        [
                            TaskInputId.Target(InputTarget.Field BusinessField.IncidentDate)
                            TaskInputId.Target(InputTarget.Field BusinessField.ReceivedDate)
                            TaskInputId.Target(InputTarget.Field BusinessField.PolicyNumber)
                            TaskInputId.Target(
                                InputTarget.Field BusinessField.InsurerClaimReference
                            )
                            TaskInputId.Target(InputTarget.Field BusinessField.PaymentDecisionDate)
                        ]
                        "Independent current scalar issues")
            testCase "equivalent scalar spelling remains a correction no-op" (fun () ->
                let state = decided ()

                Correct.decide
                    (context 3)
                    environment
                    (Some(DecisionFacts.fromReplay state))
                    (caseBinding state)
                    (inputs
                        [
                            text (InputTarget.Field BusinessField.PayableAmount) "1000.000"
                            text (InputTarget.Field BusinessField.PayableCurrency) "EUR"
                        ])
                |> expectRefusal (Refusal.NoChanges))
            testCase "description-only paid corrections preserve all financial facts" (fun () ->
                let state = decided () |> pay 3 "2026-02-02" "25.12"

                let values =
                    inputs
                        [
                            text
                                (InputTarget.Field BusinessField.IncidentDescription)
                                "A corrected paragraph\nwith joining marks العربية"
                        ]

                let after =
                    Correct.decide
                        (context 4)
                        environment
                        (Some(DecisionFacts.fromReplay state))
                        (caseBinding state)
                        values
                    |> accepted
                    |> apply state

                Expect.equal
                    after.Payments
                    state.Payments
                    "No payment acknowledgement or re-recording"

                Expect.equal
                    (after.Case.Value.Content |> Option.map _.Finance)
                    (state.Case.Value.Content |> Option.map _.Finance)
                    "Exact decision and totals retained"

                Expect.equal
                    (after.Case.Value.Content
                     |> Option.bind (fun content -> Registration.description content.Registration)
                     |> Option.map IncidentDescription.format)
                    (Some "A corrected paragraph\nwith joining marks العربية")
                    "Authored text is not normalized")
        ]
