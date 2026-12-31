/// Ends the access a person has obtained so far, and changes nothing else about them.
module internal ClaimGrind.Domain.Tasks.People.EndAccess

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations

let declaration =
    { create
          "people.endAccess"
          AggregateKind.Person
          ActSubject.People
          false
          ActFamily.Business
          Consequence.Routine
          AccessEffect.Access
          []
          [ operation ]
          [] with
        Exposure = TaskExposure.Operator
    }

let private availability (environment: PersonEnvironment) (state: Person option) binding =
    let blocked =
        match PersonRules.existing environment state binding with
        | Ok _ -> None
        | Error refusal -> Some refusal

    Declarations.availability declaration blocked

// Stating the sign-in identity again, even the same one, ends every earlier sign-in with it.
let private decide context (environment: PersonEnvironment) state binding _ =
    PersonRules.admit context { environment with Maintenance = false } (Ok()) (fun () -> Ok())
    |> Result.bind (fun () -> PersonRules.existing environment state binding)
    |> Result.map (fun person ->
        [
            PersonRules.changeIdentity
                context
                person
                person.Actor.Enabled
                []
                person.Actor.Principal
                None
        ])
    |> Parsing.reject
    |> Result.map (TaskContext.changes context)

let task =
    Task.Person
        {
            Declaration = declaration
            Authorize = fun _ _ _ -> Ok()
            Availability = availability
            Check = fun _ -> []
            DecisionFactsAvailable = fun _ _ -> true
            Plan = decide
            DecideRetained = decide
            Describe = PartDescriptions.person
        }
