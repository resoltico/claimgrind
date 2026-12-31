module internal ClaimGrind.Domain.Tasks.People.Revoke

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    create
        "people.revoke"
        AggregateKind.Person
        ActSubject.People
        false
        ActFamily.Business
        Consequence.Routine
        AccessEffect.Access
        [ Capability.ManageAccess ]
        (operation
         :: (required TaskInputId.ActorId |> bound)
         :: revision
         :: grantSelection)
        []

type private Command = { Grant: GrantInput }

let private parse inputs =
    PersonInputs.grant inputs |> Result.map (fun grant -> { Grant = grant })

let check inputs = Parsing.check parse inputs

let availability environment (state: Person option) binding =
    let offered = PersonRules.availability declaration environment state binding

    let selections =
        if offered.Blocked.IsSome then
            Set.empty
        else
            state
            |> Option.toList
            |> List.collect (fun state ->
                state.Grants
                |> Map.keys
                |> Seq.filter (Access.grantRefusal state.Actor.Principal >> Option.isNone)
                |> Seq.map (fun grant ->
                    [
                        target InputTarget.Role, InputValue.Text(Role.token grant.Role)
                        TaskInputId.Scope,
                        InputValue.Text(
                            ScopeKind.token (
                                match grant.Scope with
                                | Scope.Installation -> ScopeKind.Installation
                                | Scope.Case _ -> ScopeKind.Case
                            )
                        )
                        match grant.Scope with
                        | Scope.Case id -> TaskInputId.CaseId, InputValue.Text(CaseId.format id)
                        | Scope.Installation -> ()
                    ]
                    |> Map.ofList)
                |> Seq.toList)
            |> Set.ofList

    if Set.isEmpty selections then
        { offered with
            Applicable = false
            Blocked = offered.Blocked |> Option.orElse (Some Refusal.NoChanges)
        }
    else
        { offered with Selections = selections }

let decide context environment (state: Person option) binding inputs =
    PersonRules.admit
        context
        environment
        (PersonRules.permission declaration environment)
        (fun () -> Ok())
    |> Result.bind (fun () -> PersonRules.existing environment state binding)
    |> Parsing.reject
    |> Result.bind (fun state ->
        (parse inputs
         |> Result.bind (fun command -> PersonRules.resolveGrant environment command.Grant)
         |> Result.bind (fun grant ->
             TaskChanges.requireEffect (Map.containsKey grant state.Grants)
             |> Result.map (fun () -> grant)))
        |> Parsing.reject
        |> Result.bind (fun grant ->
            // An inadmissible assignment can only come from corrupt stored state.
            if Access.grantRefusal state.Actor.Principal grant |> Option.isSome then
                Error(Rejection.InvalidState RecordViolation.InvalidSubjectState)
            else
                (if grant.Role = Role.Owner && grant.Scope = Scope.Installation then
                     PersonRules.protectOwner environment state
                 else
                     Ok())
                |> Parsing.reject
                |> Result.map (fun () ->
                    [
                        PersonRules.change
                            context
                            state
                            state.Actor.Enabled
                            state.Profile
                            [ { Grant = grant; Active = false } ]
                    ])))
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
