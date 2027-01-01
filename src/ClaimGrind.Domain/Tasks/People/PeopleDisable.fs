module internal ClaimGrind.Domain.Tasks.People.Disable

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    create
        "people.disable"
        AggregateKind.Person
        ActSubject.People
        false
        ActFamily.Business
        Consequence.Stewardship
        AccessEffect.Access
        [ Capability.ManageAccess ]
        [ operation; required TaskInputId.ActorId |> bound; revision ]
        []

type private Command = { Enabled: bool }
let check (_: InputMap) = []

let availability environment state binding =
    let offered = PersonRules.availability declaration environment state binding

    match offered.Blocked, state with
    | _, Some state when not state.Actor.Enabled ->
        { offered with
            Applicable = false
            Blocked = offered.Blocked |> Option.orElse (Some Refusal.NoChanges)
        }
    | None, Some state ->
        match PersonRules.protectOwner environment state with
        | Ok() -> offered
        | Error refusal -> { offered with Blocked = Some refusal }
    | _ -> offered

let decide context environment (state: Person option) binding (_: InputMap) =
    PersonRules.admit
        context
        environment
        (PersonRules.permission declaration environment)
        (fun () -> Ok())
    |> Result.bind (fun () -> PersonRules.existing environment state binding)
    |> Result.bind (fun state ->
        PersonRules.protectOwner environment state
        |> Result.map (fun () ->
            let command = { Enabled = false }
            [ PersonRules.change context state command.Enabled state.Profile [] ]))
    |> Parsing.reject
    |> Result.map (TaskContext.changes context)

let task =
    Task.Person
        {
            Declaration = declaration
            Authorize =
                fun principal access _ -> PersonRules.permissionFor declaration principal access
            Check = check
            Availability = availability
            Plan = decide
            DecideRetained = decide
            DecisionFactsAvailable = fun _ _ -> true
            Describe = PartDescriptions.person
        }
