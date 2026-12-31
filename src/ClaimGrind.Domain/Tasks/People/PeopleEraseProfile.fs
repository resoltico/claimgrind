module internal ClaimGrind.Domain.Tasks.People.EraseProfile

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    create
        "people.eraseProfile"
        AggregateKind.Person
        ActSubject.People
        false
        ActFamily.Business
        Consequence.Irreversible
        AccessEffect.Identity
        [ Capability.ManageAccess ]
        [ operation; required TaskInputId.ActorId |> bound; revision ]
        []

type private Command = { Owner: CompartmentOwner }
let check (_: InputMap) = []

let availability environment state binding =
    PersonRules.availability declaration environment state binding

let decide context environment (state: Person option) binding (_: InputMap) =
    PersonRules.admit
        context
        environment
        (PersonRules.permission declaration environment)
        (fun () -> Ok())
    |> Result.bind (fun () -> PersonRules.existing environment state binding)
    |> Result.map (fun state ->
        let command =
            {
                Owner = CompartmentOwner.Profile state.Id
            }

        [
            { PersonRules.change context state state.Actor.Enabled ProfileValue.Absent [] with
                Erases = Some command.Owner
            }
        ])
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
