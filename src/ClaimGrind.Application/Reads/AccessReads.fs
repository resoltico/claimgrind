namespace ClaimGrind.Application.Reads

open System
open System.Threading
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.RecordFormat
open Npgsql

module internal AccessReads =
    type AssigneeQuery =
        {
            CaseId: CaseId
            AfterActorId: ActorId option
            Limit: int
        }

    /// Reads run in one snapshot. Once the requester's rows equal the person folded from
    /// accepted history, every later access query in that snapshot reads folded authority, so a
    /// tampered row fails the read instead of widening or narrowing it.
    let verifyRequester (tx: ReadTx) (actor: Actor) =
        task {
            let! person = PersonAcquisition.person tx actor.ActorId

            if person.IsNone then
                raise (
                    RecordCorruptException "The requester's person disappeared from the snapshot."
                )
        }

    let admitRequester (tx: ReadTx) principal (view: AccessView) =
        task {
            match view.Actor with
            | Some actor when not actor.Enabled ->
                do! verifyRequester tx actor
                tx.RequesterResolved actor.ActorId
                return view
            | Some actor ->
                do! verifyRequester tx actor
                tx.RequesterResolved actor.ActorId
                let! usable = Credentials.admits tx principal

                return
                    if usable then
                        view
                    else
                        { AccessView.empty with
                            RequesterStatus = Some RequesterKind.SignInRequired
                        }
            | None ->
                let! association = PersonAcquisition.association tx principal None

                match association with
                | PrincipalAssociation.Former ->
                    return
                        { view with
                            RequesterStatus = Some RequesterKind.FormerIdentity
                        }
                | PrincipalAssociation.NeverBound ->
                    let! pending = AccessRequests.pending tx principal

                    return
                        { view with
                            RequesterStatus =
                                if pending then Some RequesterKind.AccessPending else None
                        }
                | PrincipalAssociation.Current _ ->
                    return
                        invalidOp
                            "A requester without a current actor cannot have a current association."
        }

    /// A requester refused at admission keeps no scoped read either.
    let private admitInstallation (tx: ReadTx) principal (installation: InstallationAccessView) =
        task {
            let! view = admitRequester tx principal installation.View

            return
                {
                    View = view
                    HasScopedCases = installation.HasScopedCases && view.Actor.IsSome
                }
        }

    let globalReadFacts (tx: ReadTx) principal =
        task {
            let! facts = Projections.globalReadFacts tx.Connection principal tx.CancellationToken
            let! people = admitInstallation tx principal facts.People

            return
                { facts with
                    People = people
                    AssignedRoles = if people.View.Actor.IsSome then facts.AssignedRoles else []
                }
        }

    let accessCases (tx: ReadTx) (principal, ids) =
        task {
            let! view =
                Projections.actor tx.Connection principal (List.distinct ids) tx.CancellationToken

            return! admitRequester tx principal view
        }

    /// Installation roles and whether any scoped case read exists, for list visibility.
    let installation (tx: ReadTx) principal =
        task {
            let! view =
                Projections.actorWithVisibility tx.Connection principal tx.CancellationToken

            return! admitInstallation tx principal view
        }

    let assigneePage (tx: ReadTx) (query: AssigneeQuery) =
        let connection = tx.Connection
        let token = tx.CancellationToken

        task {
            let eligibility =
                AssigneeSelectionSql.predicate
                    Access.assigneeSelection
                    "$2"
                    AssigneeSelectionSql.Source.SelectedCase

            let! rows =
                DatabaseSession.rows
                    connection
                    $"SELECT a.actor_id,a.principal_kind,a.issuer,a.subject,a.enabled,a.display_name,a.contact FROM claimgrind.actors a WHERE {eligibility} AND ($3::uuid IS NULL OR a.actor_id>$3) ORDER BY a.actor_id LIMIT $4"
                    [|
                        box (CaseId.value query.CaseId)
                        AssigneeSelectionSql.parameters Access.assigneeSelection
                        DatabaseSession.parameter (query.AfterActorId |> Option.map ActorId.value)
                        box (query.Limit + 1)
                    |]
                    token

            let actors = rows |> List.map Projections.actorRow

            // Each offered candidate's rows must equal its folded history; a page holds at most
            // the bounded page size plus its probe row.
            for actor in actors do
                let! person = PersonAcquisition.person tx actor.ActorId

                if person.IsNone then
                    raise (RecordCorruptException "An assignee candidate has no person.")

            return
                actors
                |> List.map Actor.currentReference
                |> TransactionPages.page query.Limit _.ActorId
        }
