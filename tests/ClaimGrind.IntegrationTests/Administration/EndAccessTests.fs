/// The host command that ends the access a person has obtained so far, and nothing else about them.
module ClaimGrind.IntegrationTests.EndAccessTests

open System
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.RecordFormat
open ClaimGrind.Wire
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport
open ClaimGrind.IntegrationTests.VerificationScenarioInputs

let private identity create subject =
    create "https://issuer.example/" subject
    |> Result.defaultWith (string >> invalidOp)

let private human = identity PrincipalKey.human

let private administration (database: PostgresFixture.Database) =
    new Administration(
        PostgresFixture.adminConnectionString database,
        BuildIdentity.current.Version,
        database.MasterKey,
        PostgresFixture.ledgerKey
    )

let private person (database: PostgresFixture.Database) principal =
    task {
        let! found =
            database.Fixture.Store.Read
                {
                    Work = fun tx -> PersonAcquisition.principal tx principal
                    Requester = ignore
                    CancellationToken = token
                }

        return
            found
            |> Result.defaultWith (fun failure -> failtestf "The person is read, got %A" failure)
            |> Option.get
    }

let private submit database owner number principal taskName values =
    task {
        let fixture = (database: PostgresFixture.Database).Fixture

        let! submission =
            personSubmission fixture.Store (id fixture number) principal None taskName values

        let! reply = ApprovedService.executeSubmission owner submission token
        acceptedPeople reply
    }

let private requester (database: PostgresFixture.Database) principal credential =
    task {
        let! context =
            Service.context
                (core database.Fixture principal |> Service.withCredential credential)
                ()
                token

        return
            match context with
            | Outcome.Succeeded value -> value.Requester
            | other -> failtestf "The context is read, got %A" other
    }

let private bearer principal issued =
    if PrincipalKey.isHuman principal then
        VerifiedCredential.HumanBearer
            {
                IssuedAt = issued
                AuthenticatedAt = issued
            }
    else
        VerifiedCredential.MachineBearer issued

// Proof counts only when it is newer than the account by more than the clock allowance.
let private freshProof () =
    task {
        do! Task.Delay(TimeSpan.FromSeconds 3., token)
        return DateTimeOffset.UtcNow
    }

let private isActive =
    function
    | RequesterState.Active _ -> true
    | _ -> false

let private browserSession (database: PostgresFixture.Database) principal =
    task {
        let store =
            SessionStore(database.RuntimeSource, database.Installation) :> ISessionStore

        let! flow = store.StartFlow token
        let! now = freshProof ()
        let mutable evidence = None

        let! _ =
            store.Create(
                principal,
                Some(
                    SessionResults.completed (
                        flow,
                        PersonSignIn.Proven
                            {
                                IssuedAt = now
                                AuthenticatedAt = now
                            }
                    )
                ),
                (fun _ admission ->
                    match admission with
                    | BrowserAdmission.Proven credential -> evidence <- Some credential
                    | BrowserAdmission.Unproven -> failtest "The sign-in is proven"

                    [| 1uy |]),
                None,
                TimeSpan.FromMinutes 30.,
                TimeSpan.FromHours 8.,
                token
            )
            |> SessionResults.value

        return VerifiedCredential.Browser(Option.get evidence)
    }

let private endsEveryKindOfAccess (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = bootstrap fixture
        let reader = human "end-access-reader"
        let disabled = human "end-access-disabled"
        let machine = identity PrincipalKey.service "end-access-service"

        for index, principal in List.indexed [ reader; disabled; machine ] do
            let! _ = register fixture owner (100 + index) principal

            let! granted =
                grant
                    owner
                    (id fixture (110 + index))
                    principal
                    {
                        Role = Role.CaseReader
                        Scope = GrantTarget.Installation
                    }
                    true

            acceptedPeople granted

        let! session = browserSession database reader
        do! submit database owner 120 disabled "people.disable" Map.empty

        // The last Owner cannot be disabled, so nothing else could end their access.
        for principal in [ reader; disabled; machine; fixture.Owner ] do
            let! before = person database principal
            let! issued = freshProof ()
            let! admitted = requester database principal (bearer principal issued)
            Expect.equal (isActive admitted) before.Actor.Enabled "An enabled person has access"

            use administration = administration database
            let! ended = administration.EndAccess(AccessSelector.Person before.Id, token)
            Expect.equal ended.ActorId before.Id "The answer names the person"

            let! after = person database principal
            Expect.equal after.Actor before.Actor "Identity, profile and enabled state stay"
            Expect.equal after.Grants before.Grants "Roles stay"

            let! refused = requester database principal (bearer principal issued)
            Expect.isFalse (isActive refused) "Access obtained before it has ended"

            let! issued = freshProof ()
            let! again = requester database principal (bearer principal issued)

            Expect.equal
                (isActive again)
                before.Actor.Enabled
                "A new sign-in works for an enabled person, and only for them"

            if principal = reader then
                let! browser = requester database principal session
                Expect.isFalse (isActive browser) "The browser session has ended too"

        let! _ = verified database
        ()
    }

let private selectsWhoeverHasTheIdentity (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = bootstrap fixture
        let former = human "end-access-former"
        let current = human "end-access-current"
        let! _ = register fixture owner 100 former

        do!
            submit
                database
                owner
                101
                former
                "people.changeSignInIdentity"
                (Submissions.principal current
                 |> Map.remove (Submissions.input InputTarget.PrincipalKind))

        let! target = person database current

        let! _ =
            MaintenanceChanges.change
                database.AdminSource
                database.MasterKey
                (MaintenanceChange.Acquire(0L, Guid.Parse "10000000-0000-4000-8000-000000000098"))
                token

        use administration = administration database

        let! ended = administration.EndAccess(AccessSelector.SignInIdentity current, token)
        Expect.equal ended.ActorId target.Id "Found by the identity, also during maintenance"

        let! before = administration.Head token
        let unknown = Guid.Parse "10000000-0000-4000-8000-000000000404" |> ActorId.create

        for selector in
            [
                AccessSelector.SignInIdentity former
                AccessSelector.SignInIdentity(human "end-access-nobody")
                AccessSelector.Person(Option.get unknown)
            ] do
            let! fault =
                task {
                    try
                        let! ended = administration.EndAccess(selector, token)
                        return failtestf "Nobody is selected, got %A" ended
                    with :? OperatorFaultException as error ->
                        return error.Fault
                }

            Expect.equal fault OperatorFault.PersonNotFound "A former identity selects nobody"

        let! after = administration.Head token
        Expect.equal after before "A refused command records nothing"
        let! _ = verified database
        ()
    }

/// The reservation is wasted at worst, so an interrupted one has changed nothing.
let private interruptedReservation (database: PostgresFixture.Database) =
    task {
        let! owner = bootstrap database.Fixture
        ignore owner
        use administration = administration database
        use! holder = database.SuperuserSource.OpenConnectionAsync()
        use! holding = holder.BeginTransactionAsync()

        let! _ =
            DatabaseSession.execute
                holder
                "SELECT FROM claimgrind.encryption_generations FOR UPDATE"
                [||]
                token

        let! outcome =
            BetweenCommits.cancel database.SuperuserSource "%reserve_encryptions%" (fun token ->
                administration.EndAccess(
                    AccessSelector.SignInIdentity database.Fixture.Owner,
                    token
                ))

        do! holding.RollbackAsync()

        Expect.equal
            outcome
            (Some(AdministrationFailure.Fault OperatorFault.Cancelled))
            "A cancelled reservation does not accuse the data key"
    }

let private exhaustedBudget (database: PostgresFixture.Database) =
    task {
        let! owner = bootstrap database.Fixture
        ignore owner
        use administration = administration database
        use! superuser = database.SuperuserSource.OpenConnectionAsync()

        let! _ =
            DatabaseSession.execute
                superuser
                "UPDATE claimgrind.encryption_generations SET reserved=16777216 WHERE active"
                [||]
                token

        let! fault =
            task {
                try
                    let! _ =
                        administration.EndAccess(
                            AccessSelector.SignInIdentity database.Fixture.Owner,
                            token
                        )

                    return None
                with :? OperatorFaultException as error ->
                    return Some error.Fault
            }

        Expect.equal
            fault
            (Some OperatorFault.EncryptionBudgetExhausted)
            "The owner learns that the generation must be rotated"
    }

[<Tests>]
let tests =
    testList
        "end access from the host"
        [
            testCaseAsync
                "earlier access ends for a reader, a disabled person, a service and the only Owner, and nothing else changes"
                (run endsEveryKindOfAccess)
            testCaseAsync
                "an identity selects the person who has it now"
                (run selectsWhoeverHasTheIdentity)
            testCaseAsync
                "a cancellation while encryptions are reserved is a cancellation"
                (run interruptedReservation)
            testCaseAsync "a full encryption generation is named" (run exhaustedBudget)
        ]
