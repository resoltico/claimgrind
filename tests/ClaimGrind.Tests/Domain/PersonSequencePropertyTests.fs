module ClaimGrind.Tests.PersonSequencePropertyTests

open Expecto
open Hedgehog
open Hedgehog.FSharp
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Tasks
open ClaimGrind.Tests.TaskBuilders
open ClaimGrind.Tests.PropertyHarness

let private fold changes =
    changes
    |> List.fold
        (fun state change ->
            state |> Result.bind (fun state -> Person.apply state change |> Result.map Some))
        (Ok None)

let private check steps =
    let created =
        ClaimGrind.Domain.Tasks.People.Register.decide
            (context 2)
            (peopleEnvironment newPrincipal)
            None
            (Binding.PeopleNew Revision.zero)
            (peopleInputs newPrincipal)
        |> accepted

    let mutable records = created
    let mutable current = fold created |> accepted |> Option.get
    let mutable enabled = true
    let mutable name = Some "New Person"
    let mutable granted = false

    for index, step in List.indexed steps do
        let number = index + 3

        let step = if step = 3 && name.IsNone then 2 else step

        let task, values =
            match step with
            | 0 ->
                enabled <- not enabled
                (if enabled then "people.enable" else "people.disable"), inputs []
            | 1 ->
                granted <- not granted

                (if granted then "people.grant" else "people.revoke"),
                inputs
                    [
                        text InputTarget.Role "CASE_READER"
                        TaskInputId.Scope, InputValue.GrantScope GrantTarget.Installation
                    ]
            | 2 ->
                name <- Some(sprintf "Replacement %d" number)

                "people.setProfile",
                inputs
                    [
                        text InputTarget.ProfileDisplayName name.Value
                        TaskInputId.Target InputTarget.ProfileContact, InputValue.Null
                    ]
            | _ ->
                name <- None
                "people.eraseProfile", inputs []

        let selected =
            match Registry.find (TaskId.ofLiteral task) with
            | Some(Task.Person task) -> task
            | _ -> failtest "Person task"

        let changes =
            selected.Decide
                (context number)
                (peopleEnvironment newPrincipal)
                (Some current)
                (personBinding current)
                values
            |> accepted

        let next = personApply current changes
        records <- records @ changes
        let replayed = fold records |> accepted |> Option.get
        Expect.equal replayed next "Every accepted prefix independently folds to the live person"
        Expect.equal next.Actor.Enabled enabled "Enablement follows generated operations"

        Expect.equal
            (next.Actor.Profile
             |> Option.map (fun profile -> PartyName.format profile.DisplayName))
            name
            "Erasure and replacement have distinct presence"

        Expect.equal
            (next.Grants |> Map.keys |> Seq.toList)
            (if granted then
                 [
                     {
                         ActorGrant.Role = Role.CaseReader
                         Scope = Scope.Installation
                     }
                 ]
             else
                 [])
            "Grant state follows the independent toggle model"

        Expect.equal
            (Revision.value next.Revision)
            (int64 index + 2L)
            "One person revision per accepted operation"

        Expect.equal next.Actor.Principal newPrincipal "Immutable principal"
        current <- next

    records

/// Projected rows are trusted only when they equal the folded history; each altered field is refused.
let private restoreAgainstHistory () =
    // register, grant CASE_READER, rename, disable, enable: the grant is not in the latest change.
    let records = check [ 1; 2; 0; 0 ]
    let folded = Person.extend None records |> accepted
    let genuine = folded.Grants |> Map.values |> Seq.exactlyOne

    Expect.equal
        (Some folded)
        (fold records |> accepted)
        "Extending from no person agrees with the independent replay"

    let prefix = Person.extend None (List.take 2 records) |> accepted

    Expect.equal
        (Person.extend (Some prefix) (List.skip 2 records))
        (Ok folded)
        "Extending a folded prefix with the later changes equals the complete fold"

    Expect.equal
        (Person.extend (Some prefix) (List.skip 3 records))
        (Error RecordViolation.InvalidRevisionSequence)
        "Extending across a missing change is refused"

    let restore (actor: Actor) revision boundary grants =
        Person.restore folded actor revision boundary grants

    Expect.equal
        (restore folded.Actor folded.Revision folded.CredentialBoundary folded.Grants)
        (Ok folded)
        "Rows equal to the folded history are restored"

    let refused message result =
        Expect.equal result (Error RecordViolation.InvalidSubjectState) message

    let withGrant grant = Map.add grant genuine folded.Grants

    refused
        "An added installation grant citing a genuine grant effect is refused"
        (restore
            folded.Actor
            folded.Revision
            folded.CredentialBoundary
            (withGrant
                {
                    ActorGrant.Role = Role.Owner
                    Scope = Scope.Installation
                }))

    refused
        "An added case grant beside a genuine grant is refused"
        (restore
            folded.Actor
            folded.Revision
            folded.CredentialBoundary
            (withGrant
                {
                    ActorGrant.Role = Role.CaseHandler
                    Scope = Scope.Case(CaseId.ofOperationId (operation 90))
                }))

    refused
        "A removed grant older than the latest change is refused"
        (restore folded.Actor folded.Revision folded.CredentialBoundary Map.empty)

    refused
        "A grant moved to another genuine effect is refused"
        (restore
            folded.Actor
            folded.Revision
            folded.CredentialBoundary
            (folded.Grants
             |> Map.map (fun _ _ ->
                 EffectPosition.create (Sequence.create 2L |> Option.get) 0 |> Option.get)))

    refused
        "An earlier credential cutoff is refused"
        (restore
            folded.Actor
            folded.Revision
            { folded.CredentialBoundary with
                CredentialCutoff = folded.CredentialBoundary.CredentialCutoff.AddSeconds -1.0
            }
            folded.Grants)

    refused
        "A different credential generation is refused"
        (restore
            folded.Actor
            folded.Revision
            { folded.CredentialBoundary with
                CredentialGeneration = Sequence.create 2L |> Option.get
            }
            folded.Grants)

    refused
        "A flipped enabled flag is refused"
        (restore
            { folded.Actor with
                Enabled = not folded.Actor.Enabled
            }
            folded.Revision
            folded.CredentialBoundary
            folded.Grants)

    refused
        "Rows ahead of the folded history are refused"
        (Person.restore
            (Person.extend None (List.take (records.Length - 1) records) |> accepted)
            folded.Actor
            folded.Revision
            folded.CredentialBoundary
            folded.Grants)

[<Tests>]
let tests =
    testList
        "person accepted sequence replay"
        [
            testCase "restored rows must equal the folded history" restoreAgainstHistory
            testCase
                "generated profile presence grants and enablement prefixes replay to independently expected state"
                (fun () ->
                    run
                        "person accepted sequence replay"
                        (property {
                            let! steps =
                                Gen.list
                                    (Range.constant 1 (sequenceMaximum ()))
                                    (Gen.int32 (Range.constant 0 3))

                            check steps |> ignore
                            return true
                        }))
            testCase
                "replay rejects a missing predecessor and a corrupt profile-erasure effect"
                (fun () ->
                    let records = check [ 2; 3; 2; 1; 0 ]
                    let missing = records.Head :: (records |> List.skip 2)
                    Expect.isError (fold missing) "A missing revision cannot be replayed"

                    let corrupt =
                        records
                        |> List.map (fun change ->
                            if change.Erases.IsSome then
                                { change with Erases = None }
                            else
                                change)

                    Expect.isError
                        (fold corrupt)
                        "A disappearing profile requires an erasing effect")
        ]
