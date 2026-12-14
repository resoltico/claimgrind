module ClaimGrind.Tests.Tasks.WorkUpdateTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Tests.TaskBuilders

module Update = ClaimGrind.Domain.Tasks.Work.Update

let private decide context environment state binding values =
    match Update.task with
    | ClaimGrind.Domain.Tasks.Task.Family task ->
        task.Decide context environment state binding values
    | _ -> failtest "Expected the work family task."

[<Tests>]
let tests =
    testList
        "task work.update"
        [
            testCase
                "permanent syntax and state-dependent admission remain distinct for blank summaries"
                (fun () ->
                    let state = family ()

                    let values =
                        inputs [ text (InputTarget.Field BusinessField.HandlingSummary) "\n" ]

                    Expect.isEmpty
                        (Update.check values)
                        "Retained syntax does not apply current text policy without state"

                    let issues =
                        decide
                            (context 2)
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            (Binding.Work(target state, Revision.zero))
                            values
                        |> expectInputs

                    Expect.equal
                        (issues |> List.map (fun issue -> issue.Input, issue.Violation))
                        [
                            TaskInputId.Target(InputTarget.Field BusinessField.HandlingSummary),
                            Violation.TextRequired
                        ]
                        "Changed blank assertions fail current admission")
            testCase "omission preserves values and explicit null clears them" (fun () ->
                let state = family ()

                let values =
                    inputs
                        [
                            text
                                (InputTarget.Field BusinessField.ResponsibleActor)
                                (ActorId.format actorId)
                            text (InputTarget.Field BusinessField.HandlingSummary) "Summary"
                        ]

                let changes =
                    decide
                        (context 2)
                        environment
                        (Some(DecisionFacts.fromReplay state))
                        (Binding.Work(target state, Revision.zero))
                        values
                    |> accepted

                let state = apply state changes

                let clear =
                    inputs
                        [
                            TaskInputId.Target(InputTarget.Field BusinessField.HandlingSummary),
                            InputValue.Null
                        ]

                let changes =
                    decide
                        (context 3)
                        environment
                        (Some(DecisionFacts.fromReplay state))
                        (Binding.Work(target state, Revision.first))
                        clear
                    |> accepted

                let after = apply state changes
                let work = after.Work |> Option.get |> _.Value |> Option.get
                Expect.equal work.Responsible (Some actorId) "Omission preserves responsibility"
                Expect.equal work.Summary None "Null clears the summary"
                Expect.equal after.Case.Revision Revision.first "The work revision is independent")
            testCase "closed cases allow summary edits and refuse assignment changes" (fun () ->
                let state = family () |> setCase Lifecycle.Active CaseStatus.Closed
                let binding = Binding.Work(target state, Revision.zero)

                Expect.isOk
                    (decide
                        (context 3)
                        environment
                        (Some(DecisionFacts.fromReplay state))
                        binding
                        (inputs
                            [
                                text
                                    (InputTarget.Field BusinessField.HandlingSummary)
                                    "After closing"
                            ]))
                    "Summary stays editable"

                decide
                    (context 3)
                    environment
                    (Some(DecisionFacts.fromReplay state))
                    binding
                    (inputs
                        [
                            text
                                (InputTarget.Field BusinessField.ResponsibleActor)
                                (ActorId.format actorId)
                        ])
                |> expectRefusal (Refusal.Case(CaseRefusal.NotOffered CaseHeadline.Closed))

                let offer =
                    Update.availability environment (Some(DecisionFacts.fromReplay state)) binding

                Expect.isFalse
                    (List.contains
                        (TaskInputId.Target(InputTarget.Field BusinessField.ResponsibleActor))
                        offer.Editable)
                    "Core owns editable selection")
            testCase
                "eligibility, stale revisions, empty updates and unchanged updates refuse"
                (fun () ->
                    let state = family ()
                    let binding = Binding.Work(target state, Revision.zero)

                    let assignment =
                        inputs
                            [
                                text
                                    (InputTarget.Field BusinessField.ResponsibleActor)
                                    (ActorId.format actorId)
                            ]

                    decide
                        (context 2)
                        { environment with
                            AssigneeEligible = fun _ -> false
                        }
                        (Some(DecisionFacts.fromReplay state))
                        binding
                        assignment
                    |> expectRefusal (Refusal.Case CaseRefusal.AssigneeUnavailable)

                    Expect.isNonEmpty
                        (decide
                            (context 2)
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            binding
                            InputMap.empty
                         |> expectInputs)
                        "No authored change"

                    let state =
                        decide
                            (context 2)
                            environment
                            (Some(DecisionFacts.fromReplay state))
                            binding
                            assignment
                        |> accepted
                        |> apply state

                    decide
                        (context 3)
                        environment
                        (Some(DecisionFacts.fromReplay state))
                        binding
                        assignment
                    |> expectRefusal (Refusal.revisionConflict Revision.first)

                    decide
                        (context 3)
                        environment
                        (Some(DecisionFacts.fromReplay state))
                        (Binding.Work(target state, Revision.first))
                        assignment
                    |> expectRefusal (Refusal.NoChanges))
            testCase
                "permission uses the actual requester and maintenance in the action snapshot"
                (fun () ->
                    let state = family ()
                    let binding = Binding.Work(target state, Revision.zero)

                    let values =
                        inputs [ text (InputTarget.Field BusinessField.HandlingSummary) "Summary" ]

                    decide
                        (context 2)
                        { environment with
                            Requester = AccessView.empty
                        }
                        (Some(DecisionFacts.fromReplay state))
                        binding
                        values
                    |> expectRefusal (Refusal.Access AccessRefusal.ResourceUnavailable)

                    decide
                        (context 2)
                        { environment with Maintenance = true }
                        (Some(DecisionFacts.fromReplay state))
                        binding
                        values
                    |> expectRefusal Refusal.RegisterMaintenance

                    let foreign = PrincipalKey.human "https://issuer.example/" "other" |> accepted
                    let context = context 2

                    decide
                        { context with
                            Decision =
                                { context.Decision with
                                    Principal = foreign
                                }
                        }
                        environment
                        (Some(DecisionFacts.fromReplay state))
                        binding
                        values
                    |> expectRefusal (Refusal.Access AccessRefusal.ResourceUnavailable))
        ]
