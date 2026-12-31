module internal ClaimGrind.Domain.Tasks.People.ChangeSignInIdentity

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    create
        "people.changeSignInIdentity"
        AggregateKind.Person
        ActSubject.People
        false
        ActFamily.Business
        Consequence.Routine
        AccessEffect.Identity
        [ Capability.ManageAccess ]
        (operation
         :: (required TaskInputId.ActorId |> bound)
         :: revision
         :: signInIdentity)
        []

let private handover (environment: PersonEnvironment) (target: Person) =
    if
        PersonRules.owner target
        && (environment.Requester.Actor
            |> Option.exists (fun actor -> actor.ActorId = target.Id))
    then
        Error(Refusal.People PeopleRefusal.DistinctOwnerRequired)
    else
        Ok()

let private availability environment state binding =
    let offered = PersonRules.availability declaration environment state binding

    match offered.Blocked, state with
    | None, Some target ->
        match handover environment target with
        | Ok() -> offered
        | Error refusal -> { offered with Blocked = Some refusal }
    | _ -> offered

let private decide context environment state binding inputs =
    PersonRules.admit
        context
        environment
        (PersonRules.permission declaration environment)
        (fun () -> Ok())
    |> Result.bind (fun () -> PersonRules.existing environment state binding)
    |> Result.bind (fun state ->
        let kind, _, _ = PrincipalKey.parts state.Actor.Principal

        PersonInputs.identity kind inputs
        |> Result.bind (fun principal ->
            // An unchanged identity requires no handover and cannot reach its permission check.
            if principal = state.Actor.Principal then
                Error(Refusal.NoChanges)
            else
                PersonRules.signInIdentity state principal environment
                |> Result.bind (fun naturalKey ->
                    handover environment state |> Result.map (fun () -> naturalKey))
                |> Result.map (fun naturalKey ->
                    [
                        PersonRules.changeIdentity
                            context
                            state
                            state.Actor.Enabled
                            []
                            principal
                            naturalKey
                    ])))
    |> Parsing.reject
    |> Result.map (TaskContext.changes context)

let task =
    Task.Person
        {
            Declaration = declaration
            Authorize =
                fun principal access _ -> PersonRules.permissionFor declaration principal access
            Check = Parsing.check (PersonInputs.identity PrincipalKind.Human)
            Availability = availability
            DecisionFactsAvailable = fun _ _ -> true
            Describe = ClaimGrind.Domain.Changes.PartDescriptions.person
            Plan = decide
            DecideRetained = decide
        }
