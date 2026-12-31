module internal ClaimGrind.Domain.Tasks.People.Register

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    create
        "people.register"
        AggregateKind.Person
        ActSubject.People
        true
        ActFamily.Business
        Consequence.Routine
        AccessEffect.Access
        [ Capability.ManageAccess ]
        (operation :: principal @ profile)
        []

type private Command =
    {
        Principal: PrincipalKey
        Profile: ActorProfile
    }

let private parse retained inputs =
    Admission.map2
        (fun principal profile ->
            {
                Principal = principal
                Profile = profile
            })
        (PersonInputs.principal inputs)
        (PersonInputs.profile retained inputs)

let check inputs = Parsing.check (parse false) inputs

let availability environment state binding =
    let allowed =
        PersonRules.permission declaration environment
        |> Result.bind (fun () -> PersonRules.newBinding binding)
        |> Result.bind (fun () ->
            match state with
            | Some _ -> Error(Refusal.People PeopleRefusal.ActorAlreadyRegistered)
            | None -> Ok())

    Declarations.availability
        declaration
        (match allowed with
         | Error refusal -> Some refusal
         | Ok() when environment.Maintenance -> Some Refusal.RegisterMaintenance
         | Ok() -> None)

let decide context environment (state: Person option) binding inputs =
    PersonRules.admit
        context
        environment
        (PersonRules.permission declaration environment)
        (fun () -> Ok())
    |> Result.bind (fun () -> parse (context.Decision.Lifetime = DecisionLifetime.Recorded) inputs)
    |> Result.bind (fun command ->
        PersonRules.registration environment state binding command.Principal false
        |> Result.map (fun () ->
            [ PersonRules.create context command.Principal command.Profile [] ]))
    |> Parsing.reject
    |> Result.map (TaskContext.changes context)

let decideRetained context environment state binding inputs =
    PersonRules.admit
        context
        environment
        (PersonRules.permission declaration environment)
        (fun () -> Ok())
    |> Result.bind (fun () -> PersonInputs.principal inputs)
    |> Result.bind (fun principal ->
        PersonRules.registration environment state binding principal false
        |> Result.map (fun () ->
            [ PersonRules.createValue context principal (ProfileValue.Present None) [] ]))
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
            DecideRetained = decideRetained
            DecisionFactsAvailable = fun _ _ -> true
            Describe = PartDescriptions.person
        }
