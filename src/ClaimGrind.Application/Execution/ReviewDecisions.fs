namespace ClaimGrind.Application.Execution

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Application.Contracts

/// What a review says about a decision, computed from the decision alone. The service reads what
/// these ask for and passes it in.
module internal ReviewDecisions =
    let target before after =
        match before, after with
        | _, AggregateState.Family(Some family) -> ReviewTarget.Case(family.Id, family.Reference)
        | AggregateState.Person before, AggregateState.Person _ ->
            ReviewTarget.Person(
                before |> Option.map (fun person -> Actor.currentReference person.Actor)
            )
        | _ -> invalidOp "An admitted decision has no resulting aggregate."

    let private linkedContents part =
        match part.Description with
        | PartDescription.Link link -> [ link.Before; link.After ] |> List.choose id
        | _ -> []

    let linkTargets descriptions =
        descriptions
        |> List.collect linkedContents
        |> List.map _.Target
        |> List.distinct

    /// A link that would disclose a case the requester may not see is left out as a whole.
    let withVisibleLinks visible descriptions =
        descriptions
        |> List.filter (
            linkedContents
            >> List.forall (fun content -> Set.contains content.Target visible)
        )

    let payments descriptions =
        descriptions
        |> List.choose (fun part ->
            match part.Description with
            | PartDescription.Payment description -> description.Entry
            | _ -> None)

    /// The first payment that stays recorded in a currency other than the case's.
    let paymentCurrencyMismatch after descriptions =
        match after with
        | AggregateState.Family(Some family) ->
            family.Case.Value.Content
            |> Option.bind (fun case ->
                descriptions
                |> List.tryPick (fun part ->
                    match part.Description with
                    | PartDescription.Payment payment when
                        (payment.Removed |> Option.bind _.After) = Some false
                        ->
                        payment.Entry
                        |> Option.bind (fun entry ->
                            FinancialPosition.paymentCurrencyMismatch
                                (PaymentEntry.money entry |> Money.currencyValue)
                                case.Finance)
                    | _ -> None))
        | _ -> None

    let peopleAccess before after descriptions : ReviewedPeopleAccess option =
        match before, after with
        | AggregateState.Person before, AggregateState.Person after ->
            let proposed = after |> Option.map Person.access

            let assignments =
                descriptions
                |> List.collect (fun part ->
                    match part.Description with
                    | PartDescription.Person person -> person.Grants
                    | _ -> [])

            Some
                {
                    AssignmentChanged =
                        if assignments.IsEmpty then
                            None
                        else
                            Some(
                                assignments
                                |> List.exists (fun grant -> grant.Before <> grant.After)
                            )
                    Capabilities =
                        Access.review
                            (before |> Option.map Person.access)
                            proposed
                            (assignments |> List.map _.Grant)
                    RestrictedGrants =
                        proposed
                        |> Option.toList
                        |> List.collect (fun actor ->
                            let kind, _, _ = PrincipalKey.parts actor.Principal

                            assignments
                            |> List.filter _.After
                            |> List.map _.Grant
                            |> GrantRestriction.forGrants kind)
                }
        | _ -> None

    let changesOwnSignInIdentity (requester: Actor option) descriptions =
        requester
        |> Option.exists (fun actor ->
            descriptions
            |> List.exists (fun part ->
                match part.Description with
                | PartDescription.Person description ->
                    part.PartId = ActorId.value actor.ActorId
                    && PersonDescription.changesSignInIdentity description
                | _ -> false))

    /// The requester returns the erasure token they were given, so the review repeats that one.
    let binding submitted decided =
        match submitted with
        | Binding.CaseErase(_, _, ErasureReview.Token token) ->
            match decided with
            | Binding.CaseErase(target, revision, _) ->
                Binding.CaseErase(target, revision, ErasureReview.Token token)
            | _ -> invalidOp "Reviewed erasure lost its binding."
        | _ -> decided
