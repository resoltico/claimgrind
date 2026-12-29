/// A person is folded only from changes whose author could make them at that point of the ledger.
/// The author's authority then decides, not the authority they hold today.
module ClaimGrind.IntegrationTests.PersonExecutorTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport
open ClaimGrind.IntegrationTests.VerificationScenarioInputs

let private installation role =
    {
        Role = role
        Scope = GrantTarget.Installation
    }

let private person (database: PostgresFixture.Database) number =
    CaseFixtures.actorId (id database.Fixture number)

/// Registers a person under the operation of this number, which is also their identity.
let private registered (database: PostgresFixture.Database) owner number subject =
    task {
        let principal = target subject
        do! register database.Fixture owner number principal
        return principal
    }

let private granted (database: PostgresFixture.Database) actor number principal role active =
    task {
        let! outcome =
            grant actor (id database.Fixture number) principal (installation role) active

        acceptedPeople outcome
        return (accepted outcome).Position.Sequence
    }

let private changed (database: PostgresFixture.Database) actor number principal taskName =
    task {
        let! submission =
            personSubmission
                database.Fixture.Store
                (id database.Fixture number)
                principal
                None
                taskName
                Map.empty

        let! outcome = ApprovedService.executeSubmission actor submission token
        acceptedPeople outcome
    }

/// Forgets these people, so that the next read folds them from their first change.
let private forget (database: PostgresFixture.Database) numbers =
    for number in numbers do
        PersonAcquisition.folds.Forget(
            struct (database.Installation.InstallationId, ActorId.value (person database number))
        )

let private context (database: PostgresFixture.Database) principal =
    Service.context (core database.Fixture principal) () token

let private admitted database principal message =
    task {
        match! context database principal with
        | Outcome.Succeeded _ -> ()
        | other -> failtestf "%s: %A" message other
    }

let private refused database principal message =
    task {
        match! context database principal with
        | Outcome.Failed CoreFault.StoreIntegrityError -> ()
        | other -> failtestf "%s: expected an integrity failure, got %A" message other
    }

/// Another Owner grants the reader's role and then loses their own, or is disabled.
let private authorLosesAuthority lose (database: PostgresFixture.Database) =
    task {
        let! owner = caseWorker database.Fixture
        let! second = registered database owner 20 "second-owner"
        let! _ = granted database owner 21 second Role.Owner true
        let! reader = registered database owner 22 "reader"

        let! _ =
            granted database (core database.Fixture second) 23 reader Role.CaseReader true

        do! lose database owner second

        forget database [ 20; 22 ]
        do! admitted database reader "Every person is folded from the first change"
        forget database [ 22 ]
        do! admitted database reader "The author's kept fold is later than the change"

        let! _ = verified database
        ()
    }

let private losesRole database owner second =
    task {
        let! _ = granted database owner 24 second Role.Owner false
        ()
    }

let private isDisabled database owner second =
    changed database owner 24 second "people.disable"

let private neverHadAuthority (database: PostgresFixture.Database) =
    task {
        let! owner = caseWorker database.Fixture
        let! _ = registered database owner 20 "bystander"
        let! reader = registered database owner 22 "reader"
        let! position = granted database owner 23 reader Role.CaseReader true
        do! admitted database reader "The genuine grant is read"

        do! rewrite database position (executor (person database 20))
        do! refused database reader "A person without authority cannot grant"
    }

let private authorityCameLater (database: PostgresFixture.Database) =
    task {
        let! owner = caseWorker database.Fixture
        let! second = registered database owner 20 "second-owner"
        let! reader = registered database owner 22 "reader"
        let! position = granted database owner 23 reader Role.CaseReader true
        let! _ = granted database owner 24 second Role.Owner true

        do! rewrite database position (executor (person database 20))
        do! refused database reader "An Owner cannot grant before becoming one"
    }

let private authorityHadEnded lose (database: PostgresFixture.Database) =
    task {
        let! owner = caseWorker database.Fixture
        let! second = registered database owner 20 "second-owner"
        let! _ = granted database owner 21 second Role.Owner true
        let! reader = registered database owner 22 "reader"
        do! lose database owner second
        let! position = granted database owner 25 reader Role.CaseReader true

        do! rewrite database position (executor (person database 20))
        do! refused database reader "A former Owner cannot grant"
    }

/// The reader's own grant is genuine; the grant that made its author an Owner is not.
let private authorWasNotGranted (database: PostgresFixture.Database) =
    task {
        let! owner = caseWorker database.Fixture
        let! second = registered database owner 20 "second-owner"
        let! _ = registered database owner 26 "bystander"
        let! position = granted database owner 21 second Role.Owner true
        let! reader = registered database owner 22 "reader"

        let! _ =
            granted database (core database.Fixture second) 23 reader Role.CaseReader true

        do! rewrite database position (executor (person database 26))
        do! refused database reader "Authority nobody could give passes to no one"
    }

[<Tests>]
let tests =
    testList
        "executor authority of accepted person changes"
        [
            testCaseAsync
                "a change stays valid after its author loses the role"
                (run (authorLosesAuthority losesRole))
            testCaseAsync
                "a change stays valid after its author is disabled"
                (run (authorLosesAuthority isDisabled))
            testCaseAsync
                "a change by a person who never had authority is refused"
                (run neverHadAuthority)
            testCaseAsync
                "a change made before its author had authority is refused"
                (run authorityCameLater)
            testCaseAsync
                "a change made after its author lost the role is refused"
                (run (authorityHadEnded losesRole))
            testCaseAsync
                "a change made after its author was disabled is refused"
                (run (authorityHadEnded isDisabled))
            testCaseAsync
                "a change by an author whose own grant is refused is refused"
                (run authorWasNotGranted)
        ]
