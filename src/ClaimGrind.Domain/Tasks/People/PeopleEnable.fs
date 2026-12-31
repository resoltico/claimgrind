module internal ClaimGrind.Domain.Tasks.People.Enable

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    create
        "people.enable"
        AggregateKind.Person
        ActSubject.People
        false
        ActFamily.Business
        Consequence.Routine
        AccessEffect.Access
        [ Capability.ManageAccess ]
        [ operation; required TaskInputId.ActorId |> bound; revision ]
        []

type private Command = { Enabled: bool }
let check (_: InputMap) = []

let availability environment (state: Person option) binding =
    let offered = PersonRules.availability declaration environment state binding

    if state |> Option.exists (fun person -> person.Actor.Enabled) then
        { offered with
            Applicable = false
            Blocked = offered.Blocked |> Option.orElse (Some Refusal.NoChanges)
        }
    else
        offered

let decide context environment (state: Person option) binding (_: InputMap) =
    PersonRules.admit
        context
        environment
        (PersonRules.permission declaration environment)
        (fun () -> Ok())
    |> Result.bind (fun () -> PersonRules.existing environment state binding)
    |> Result.bind (fun state ->
        Ok()
        |> Result.map (fun () ->
            let command = { Enabled = true }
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
