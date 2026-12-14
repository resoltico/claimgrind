module ClaimGrind.Tests.OperationIntentTests

open ClaimGrind.Domain.Aggregates
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.RecordFormat
open ClaimGrind.Tests.RecordBuilders

module Tasks = ClaimGrind.Tests.TaskBuilders

let private declaration token =
    ClaimGrind.Domain.Tasks.Registry.findDeclaration (TaskId.ofLiteral token)
    |> Option.get

let private parent = (Tasks.family ()).Id

let private resolve =
    function
    | CaseSelector.Reference _ -> Some parent
    | CaseSelector.Id id -> Some id

let private hash task binding inputs =
    OperationIntent.hash (declaration task) binding inputs resolve

[<Tests>]
let tests =
    testList
        "operation input identity"
        [
            testCase "case identity normalizes decimal and resolved reference spelling" (fun () ->
                let first =
                    hash
                        "case.decide"
                        (Binding.Case(
                            CaseSelector.Reference "CC-KZC7-7B45-3H7C-VC65-27",
                            Revision.first
                        ))
                        (Tasks.decisionInputs "2026-01-02" "10.000" "EUR")

                let same =
                    hash
                        "case.decide"
                        (Binding.Case(CaseSelector.Id parent, Revision.first))
                        (Tasks.decisionInputs "2026-01-02" "10" "EUR")

                Expect.equal first same "Same typed target and business amount"

                Expect.notEqual
                    first
                    (hash
                        "case.decide"
                        (Binding.Case(CaseSelector.Id parent, Revision.first))
                        (Tasks.decisionInputs "2026-01-02" "11" "EUR"))
                    "Changed business input"

                Expect.notEqual
                    first
                    (hash
                        "case.decide"
                        (Binding.Case(
                            CaseSelector.Id(CaseId.ofOperationId (Tasks.operation 99)),
                            Revision.first
                        ))
                        (Tasks.decisionInputs "2026-01-02" "10" "EUR"))
                    "Different target"

                Expect.notEqual
                    first
                    (hash
                        "case.decide"
                        (Binding.Case(CaseSelector.Id parent, Revision.create 2L |> Option.get))
                        (Tasks.decisionInputs "2026-01-02" "10" "EUR"))
                    "Reviewed version is intent")
            testCase
                "erased authored inputs stay unavailable rather than receiving a fabricated fingerprint"
                (fun () ->
                    let record = caseRecord ()

                    Expect.isSome
                        (OperationIntent.accepted record resolve)
                        "Available complete input"

                    Expect.isNone
                        (OperationIntent.accepted (clear record) resolve)
                        "No unsalted persisted private-input digest")
            testCase
                "grant scopes compare by resolved case identity and preserve the person binding"
                (fun () ->
                    let actor = ActorId.ofOperationId (Tasks.operation 7)
                    let binding = Binding.People(actor, Revision.first)

                    let referenced =
                        Tasks.inputs
                            [
                                Tasks.text InputTarget.Role "CASE_READER"
                                TaskInputId.Scope,
                                InputValue.GrantScope(
                                    ClaimGrind.TestSupport.Submissions.caseGrantReference
                                        "CC-KZC7-7B45-3H7C-VC65-27"
                                )
                            ]

                    let selected =
                        Tasks.inputs
                            [
                                Tasks.text InputTarget.Role "CASE_READER"
                                TaskInputId.Scope, InputValue.GrantScope(GrantTarget.caseId parent)
                            ]

                    Expect.equal
                        (hash "people.grant" binding referenced)
                        (hash "people.grant" binding selected)
                        "Reference alias equals retained ID"

                    Expect.notEqual
                        (hash "people.grant" binding selected)
                        (hash
                            "people.grant"
                            (Binding.People(
                                ActorId.ofOperationId (Tasks.operation 8),
                                Revision.first
                            ))
                            selected)
                        "Another person cannot borrow intent")
            testCase
                "clearable profile contact null equals absence while work clear differs from omission"
                (fun () ->
                    let values = Tasks.inputs Tasks.profileInputs

                    let withoutContact =
                        InputMap.create
                            (Map.remove
                                (TaskInputId.Target InputTarget.ProfileContact)
                                values.Values)
                            Map.empty
                        |> Option.get

                    let nullContact =
                        InputMap.create
                            (Map.add
                                (TaskInputId.Target InputTarget.ProfileContact)
                                InputValue.Null
                                withoutContact.Values)
                            Map.empty
                        |> Option.get

                    Expect.equal
                        (hash
                            "people.setProfile"
                            (Tasks.personBinding (Tasks.person ()))
                            withoutContact)
                        (hash
                            "people.setProfile"
                            (Tasks.personBinding (Tasks.person ()))
                            nullContact)
                        "Clearable complete-profile contact"

                    let binding = Binding.Work(CaseSelector.Id parent, Revision.first)

                    let keep =
                        Tasks.inputs
                            [
                                Tasks.text
                                    (InputTarget.Field BusinessField.ResponsibleActor)
                                    (ActorId.format Tasks.actorId)
                            ]

                    let clear =
                        InputMap.create
                            (Map.add
                                (TaskInputId.Target(
                                    InputTarget.Field BusinessField.HandlingSummary
                                ))
                                InputValue.Null
                                keep.Values)
                            Map.empty
                        |> Option.get

                    Expect.notEqual
                        (hash "work.update" binding keep)
                        (hash "work.update" binding clear)
                        "Explicit clear has a different meaning")
            testCase "collection order is retained in complete authored intent" (fun () ->
                let values = Tasks.peopleInputs Tasks.newPrincipal

                let rows =
                    [
                        (Tasks.grantInputs Role.CaseReader "INSTALLATION").Values
                        (Tasks.grantInputs Role.Auditor "INSTALLATION").Values
                    ]

                let first =
                    InputMap.create
                        values.Values
                        (Map.ofList [ TaskCollectionId.PeopleGrants, rows ])
                    |> Option.get

                let reversed =
                    InputMap.create
                        values.Values
                        (Map.ofList [ TaskCollectionId.PeopleGrants, List.rev rows ])
                    |> Option.get

                Expect.notEqual
                    (hash "people.admit" (Binding.PeopleNew Revision.zero) first)
                    (hash "people.admit" (Binding.PeopleNew Revision.zero) reversed)
                    "Ordinals survive intent normalization")
        ]
