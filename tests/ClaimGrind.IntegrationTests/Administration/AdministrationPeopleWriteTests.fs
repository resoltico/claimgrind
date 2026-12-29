module ClaimGrind.IntegrationTests.AdministrationPeopleWriteTests

open System
open Expecto
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private principal subject =
    PrincipalKey.human "https://issuer.example/" subject
    |> Result.defaultWith (fun issue -> failtestf "Synthetic identity: %A" issue)

/// An installation with its owner and one further enabled person, whose ID it returns.
let private withPerson (database: PostgresFixture.Database) subject number =
    task {
        let fixture = database.Fixture
        let! owner = bootstrap fixture

        let! submission =
            personSubmission
                fixture.Store
                (id fixture number)
                (principal subject)
                None
                "people.register"
                (Submissions.profile DomainInputs.actorProfile)

        let! registered = ApprovedService.executeSubmission owner submission token
        acceptedPeople registered
        return CaseFixtures.actorId (id fixture number)
    }

let rec private sqlState (error: exn) =
    match error with
    | :? PostgresException as error -> Some error.SqlState
    | :? AggregateException as error -> error.InnerExceptions |> Seq.tryPick sqlState
    | error ->
        match error.InnerException with
        | null -> None
        | inner -> sqlState inner

let private flipEnabled (connection: NpgsqlConnection) (person: ActorId) =
    DatabaseSession.execute
        connection
        "UPDATE claimgrind.actors SET enabled=NOT enabled WHERE actor_id=$1"
        [| box (ActorId.value person) |]
        token

let private enabled (database: PostgresFixture.Database) (person: ActorId) =
    DatabaseSession.read database.OwnerSource token (fun connection ->
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT enabled FROM claimgrind.actors WHERE actor_id=$1"
                    [| box (ActorId.value person) |]
                    token

            return DatabaseSession.value<bool> 0 (List.exactlyOne rows)
        })

let private recovery subject =
    {
        Principal = principal subject
        ActorId = None
        Name = Some "Recovered Owner"
    }

let private directChangeRefused (database: PostgresFixture.Database) =
    task {
        let! person = withPerson database "people-write-direct" 401

        let! attempt =
            task {
                try
                    let! _ =
                        DatabaseSession.transaction
                            database.AdminSource
                            Data.IsolationLevel.ReadCommitted
                            token
                            (fun connection transaction ->
                                task {
                                    let! _ = flipEnabled connection person
                                    do! DatabaseSession.commit transaction token
                                })

                    return None
                with error ->
                    return sqlState error
            }

        Expect.equal
            attempt
            (Some "CC003")
            "A direct change of a person without a record is refused"

        let! stillEnabled = enabled database person
        Expect.isTrue stillEnabled "The person is unchanged"
    }

let private ownRecoveryAdmitted (database: PostgresFixture.Database) =
    task {
        let! _ = withPerson database "people-write-own" 401

        let! recovered =
            LedgerAdministration.recoverOwner
                database.AdminSource
                database.MasterKey
                PostgresFixture.ledgerKey
                BuildIdentity.current.Version
                (recovery "people-write-recovered")
                token

        match recovered with
        | OwnerRecoveryResult.Recovered _ -> ()
        | other -> failtestf "Recovery outside a pause records its own person: %A" other
    }

let private otherPersonRefused (database: PostgresFixture.Database) =
    task {
        let! person = withPerson database "people-write-other" 401

        let! attempt =
            task {
                try
                    let! _ =
                        LedgerAdministration.recoverOwnerWith
                            (fun connection ->
                                task {
                                    let! _ = flipEnabled connection person
                                    return ()
                                })
                            database.AdminSource
                            database.MasterKey
                            PostgresFixture.ledgerKey
                            BuildIdentity.current.Version
                            (recovery "people-write-recovered")
                            token

                    return None
                with error ->
                    return sqlState error
            }

        Expect.equal
            attempt
            (Some "CC003")
            "An operator operation for one person does not admit a change to another"

        let! stillEnabled = enabled database person
        Expect.isTrue stillEnabled "The other person is unchanged"
    }

let private pausedChangeStopsResume (database: PostgresFixture.Database) =
    task {
        let! person = withPerson database "people-write-paused" 401
        let pause = Guid.Parse "10000000-0000-4000-8000-000000000301"

        let! paused =
            MaintenanceChanges.change
                database.AdminSource
                database.MasterKey
                (MaintenanceChange.Acquire(0L, pause))
                token

        Expect.isTrue paused.State.Active "The register is paused"

        do!
            DatabaseSession.transaction
                database.AdminSource
                Data.IsolationLevel.ReadCommitted
                token
                (fun connection transaction ->
                    task {
                        let! _ = flipEnabled connection person
                        do! DatabaseSession.commit transaction token
                    })

        let! stillEnabled = enabled database person
        Expect.isFalse stillEnabled "A pause admits the direct change"

        let! resumed =
            task {
                try
                    let! _ =
                        MaintenanceChanges.change
                            database.AdminSource
                            database.MasterKey
                            (MaintenanceChange.Resume(paused.State.Handle |> Option.get))
                            token

                    return None
                with :? OperatorFaultException as fault ->
                    return Some fault.Fault
            }

        Expect.equal
            resumed
            (Some OperatorFault.IntegrityFailure)
            "Resume refuses while a person differs from accepted history"

        let! state =
            DatabaseSession.read database.AdminSource token (fun connection ->
                RegisterMaintenanceStore.read connection token)

        Expect.isTrue state.Active "The register stays paused"
    }

[<Tests>]
let tests =
    testList
        "administration people writes"
        [
            testCaseAsync
                "a direct administration change of a person is refused"
                (run directChangeRefused)
            testCaseAsync
                "owner recovery outside a pause records its own person"
                (run ownRecoveryAdmitted)
            testCaseAsync
                "an operator operation for one person does not admit a change to another"
                (run otherPersonRefused)
            testCaseAsync
                "a person changed during a pause stops the resume"
                (run pausedChangeStopsResume)
        ]
