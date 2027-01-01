module internal ClaimGrind.Domain.Tasks.People.Admit

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    create
        "people.admit"
        AggregateKind.Person
        ActSubject.People
        true
        ActFamily.Business
        Consequence.Routine
        AccessEffect.Access
        [ Capability.ManageAccess ]
        (operation :: principal @ profile)
        [
            {
                Collection = TaskCollectionId.PeopleGrants
                MinimumRows = PeopleAdmission.MinimumGrants
                Inputs = grantAdmission
                RowConstraints = []
            }
        ]

type private Command =
    {
        Principal: PrincipalKey
        Profile: ActorProfile
        Grants: GrantInput list
    }

let private parse retained inputs =
    Admission.map2
        (fun (principal, profile) grants ->
            {
                Principal = principal
                Profile = profile
                Grants = grants
            })
        (Admission.map2
            (fun principal profile -> principal, profile)
            (PersonInputs.principal inputs)
            (PersonInputs.profile retained inputs))
        (PersonInputs.grants declaration.Collections.Head.MinimumRows inputs)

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
        |> Result.bind (fun () ->
            PersonRules.admitGrants environment command.Principal command.Grants)
        |> Result.map (fun grants ->
            [ PersonRules.create context command.Principal command.Profile grants ]))
    |> Parsing.reject
    |> Result.map (TaskContext.changes context)

let decideRetained context environment state binding inputs =
    PersonRules.admit
        context
        environment
        (PersonRules.permission declaration environment)
        (fun () -> Ok())
    |> Result.bind (fun () ->
        Admission.map2
            (fun principal grants -> principal, grants)
            (PersonInputs.principal inputs)
            (PersonInputs.grants declaration.Collections.Head.MinimumRows inputs))
    |> Result.bind (fun (principal, grants) ->
        PersonRules.registration environment state binding principal false
        |> Result.bind (fun () -> PersonRules.admitGrants environment principal grants)
        |> Result.map (fun grants ->
            [ PersonRules.createValue context principal (ProfileValue.Present None) grants ]))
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
