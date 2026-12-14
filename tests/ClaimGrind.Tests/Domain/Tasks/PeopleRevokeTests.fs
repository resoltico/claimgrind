module ClaimGrind.Tests.Tasks.PeopleRevokeTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Tests.TaskBuilders

module Revoke = ClaimGrind.Domain.Tasks.People.Revoke

[<Tests>]
let tests =
    testList
        "task people.revoke"
        [
            testCase "current grant rows receive fixed authored selections from the task" (fun () ->
                let state = owner ()
                let environment = peopleEnvironment state.Actor.Principal
                let offered = Revoke.availability environment (Some state) (personBinding state)

                let selection =
                    Map.ofList
                        [
                            TaskInputId.Target InputTarget.Role, InputValue.Text "OWNER"
                            TaskInputId.Scope, InputValue.Text "INSTALLATION"
                        ]

                Expect.contains
                    offered.Selections
                    selection
                    "The active owner grant has a fixed row selection"

                let denied =
                    Revoke.availability
                        { environment with
                            Requester = AccessView.empty
                        }
                        (Some state)
                        (personBinding state)

                Expect.isEmpty denied.Selections "An unauthorized reader receives no row actions")
            testCase "revoking an absent grant changes no assignment" (fun () ->
                let state = person ()
                let id = CaseId.ofOperationId (operation 9)

                let environment =
                    { peopleEnvironment newPrincipal with
                        TargetCases = Map.ofList [ GrantTarget.caseId id, id ]
                    }

                let values =
                    inputs
                        [
                            text InputTarget.Role "OWNER"
                            TaskInputId.Scope, InputValue.GrantScope(GrantTarget.caseId id)
                        ]

                Revoke.decide (context 3) environment (Some state) (personBinding state) values
                |> expectRefusal Refusal.NoChanges)
            testCase "the last enabled human owner cannot lose owner rights" (fun () ->
                let state = owner ()

                let environment =
                    { peopleEnvironment newPrincipal with
                        EnabledHumanOwners = 1
                    }

                Revoke.decide
                    (context 3)
                    environment
                    (Some state)
                    (personBinding state)
                    (grantInputs Role.Owner "INSTALLATION")
                |> expectRefusal (Refusal.People PeopleRefusal.LastOwner)

                let after =
                    Revoke.decide
                        (context 3)
                        { environment with
                            EnabledHumanOwners = 2
                        }
                        (Some state)
                        (personBinding state)
                        (grantInputs Role.Owner "INSTALLATION")
                    |> accepted
                    |> personApply state

                Expect.isEmpty after.Grants "Another enabled human owner permits revocation")
        ]
