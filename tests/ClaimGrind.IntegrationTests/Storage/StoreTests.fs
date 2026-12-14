module ClaimGrind.IntegrationTests.StoreTests

open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System.Threading
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.TestSupport.StoreFixtures

let private serviceCases fixture (admin: ServiceContext) principal =
    task {
        let! registered =
            ((task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 400))
                        (principal)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            ClaimGrind.TestSupport.DomainInputs.actorProfile
                        ))

                return! Service.executeSubmission (admin) submission ((CancellationToken.None))
            }))

        acceptedPeople registered

        for number in 1..2 do
            let reference = $"SERVICE-{number}"

            let! opened =
                (Service.executeSubmission
                    admin
                    (((request
                        (fixture)
                        ((410 + number))
                        (reference)
                        (0L)
                        "case.open"
                        (ClaimGrind.TestSupport.Submissions.fields (
                            RegistrationInput.values (registration)
                        )))))
                    (CancellationToken.None))

            accepted opened |> ignore

            let! assigned =
                grant
                    admin
                    (id fixture (420 + number))
                    principal
                    {
                        Role = Role.CaseReader
                        Scope = (caseGrant fixture reference)
                    }
                    true

            acceptedPeople assigned
    }

let private serviceScopeCorruption installationRead =
    async {
        let! database = PostgresFixture.create () |> Async.AwaitTask

        try
            let principal =
                PrincipalKey.service "https://issuer.example/" "scoped-service"
                |> Result.defaultWith (string >> failtest)

            let! admin = caseWorker database.Fixture |> Async.AwaitTask
            do! serviceCases database.Fixture admin principal |> Async.AwaitTask

            if installationRead then
                let! granted =
                    grant
                        admin
                        (id database.Fixture 430)
                        principal
                        {
                            Role = Role.CaseReader
                            Scope = GrantTarget.Installation
                        }
                        true
                    |> Async.AwaitTask

                acceptedPeople granted


            use! connection =
                database.OwnerSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask

            let! _ =
                DatabaseSession.execute
                    connection
                    "INSERT INTO claimgrind.grants(actor_id,role,case_id,granted_sequence,granted_effect_index) SELECT $1,$2,case_id,1,0 FROM claimgrind.cases WHERE case_reference=$3"
                    [|
                        box (id database.Fixture 400)
                        box (Role.token Role.DataSteward)
                        box (issuedCaseReference database.Fixture "SERVICE-1")
                    |]
                    CancellationToken.None
                |> Async.AwaitTask

            let service =
                Service.create
                    BuildIdentity.current.Version
                    database.Fixture.InstallationId
                    database.Fixture.Store
                    database.Fixture.Calendar
                    principal

            let! hidden =
                (Service.get
                    service
                    ({
                        Target = caseTarget database.Fixture "SERVICE-1"
                    })
                    (CancellationToken.None))
                |> Async.AwaitTask

            Expect.equal
                hidden
                (Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable))
                "Loaded human-only corruption refuses the scoped view"

            let! visible =
                (Service.list
                    service
                    ((ClaimGrind.TestSupport.Inputs.caseListPage (
                        { AfterCursor = None; Limit = 50 }
                    )))
                    (CancellationToken.None))
                |> Async.AwaitTask

            match visible with
            | Outcome.Succeeded page ->
                Expect.equal
                    (page.Items
                     |> List.map (fun (summary: CaseSummary) ->
                         caseAlias database.Fixture summary.CaseId))
                    [ "SERVICE-2" ]
                    "List authorization cannot disclose through a corrupt human-only row"
            | _ -> failtest "Valid independent case must remain readable"
        finally
            database.Fixture.Dispose()
    }

[<Tests>]
let tests =
    testList
        "PostgreSQL scoped storage"
        [
            ClaimGrind.TestSupport.StoreContractTests.tests PostgresFixture.fixture
            testCaseAsync
                "installation-wide service reads exclude human-only corruption in that scope"
                (serviceScopeCorruption true)
            testCaseAsync
                "assigned service reads exclude human-only corruption in that scope"
                (serviceScopeCorruption false)
        ]
