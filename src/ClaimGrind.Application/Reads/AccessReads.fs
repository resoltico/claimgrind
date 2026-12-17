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

    let admitRequester (tx: ReadTx) principal (view: AccessView) =
        task {
            match view.Actor with
            | Some actor when not actor.Enabled ->
                tx.RequesterResolved actor.ActorId
                return view
            | Some actor ->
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

    let globalReadFacts (tx: ReadTx) principal =
        task {
            let! facts = Projections.globalReadFacts tx.Connection principal tx.CancellationToken
            let! people = admitRequester tx principal facts.People

            return
                { facts with
                    People = people
                    AssignedRoles = if people.Actor.IsSome then facts.AssignedRoles else []
                }
        }

    let accessCases (tx: ReadTx) (principal, ids) =
        task {
            let! view =
                Projections.actor tx.Connection principal (List.distinct ids) tx.CancellationToken

            return! admitRequester tx principal view
        }

    let access (tx: ReadTx) principal caseId =
        match caseId with
        | Some id -> accessCases tx (principal, [ id ])
        | None ->
            task {
                let! view =
                    Projections.actorWithVisibility tx.Connection principal tx.CancellationToken

                return! admitRequester tx principal view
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

            return
                rows
                |> List.map (Projections.actorRow >> Actor.currentReference)
                |> TransactionPages.page query.Limit _.ActorId
        }
