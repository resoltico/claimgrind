module ClaimGrind.IntegrationTests.ReceiptContextTests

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
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.ApplicationFixtures

let private commitSnapshot (_: ClaimGrind.TestSupport.PostgresFixture.Database) (fixture: Fixture) =
    task {
        let! admin = caseWorker fixture

        let principal =
            PrincipalKey.human "https://issuer.example/" "registrar"
            |> Result.defaultWith (string >> failtest)

        let! registered =
            ((task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 3))
                        (principal)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            ClaimGrind.TestSupport.DomainInputs.actorProfile
                        ))

                return!
                    ApprovedService.executeSubmission (admin) submission ((CancellationToken.None))
            }))

        acceptedPeople registered

        let! granted =
            grant
                admin
                (id fixture 4)
                principal
                {
                    Role = Role.CaseRegistrar
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople granted

        let afterWrite () =
            task {
                let amendment =
                    request
                        (fixture)
                        (11)
                        ("PROBE-1")
                        (1L)
                        "case.amendRegistration"
                        (ClaimGrind.TestSupport.Submissions.updates (
                            RegistrationUpdateInput.values (
                                (DomainInputs.registrationUpdate (
                                    ClaimGrind.TestSupport.DomainInputs.registrationWith
                                        [ BusinessField.PolicyNumber, ("Later Party") ]
                                        (registration)
                                ))
                            )
                        ))

                let! amended =
                    (ApprovedService.executeSubmission admin ((amendment)) (CancellationToken.None))

                accepted amended |> ignore

                let! revoked =
                    grant
                        admin
                        (id fixture 5)
                        principal
                        {
                            Role = Role.CaseRegistrar
                            Scope = GrantTarget.Installation
                        }
                        false

                acceptedPeople revoked
            }

        let store = AfterCaseWriteStore(fixture.Store, afterWrite)

        let actor =
            Service.create
                ignore
                BuildIdentity.current.Version
                fixture.InstallationId
                (store :> IStore)
                fixture.Calendar
                principal

        let! result =
            (ApprovedService.executeSubmission
                actor
                (((openRequest fixture 10 "PROBE-1")))
                (CancellationToken.None))

        let receipt = accepted result
        Expect.equal store.ReadCalls 1 "Receipt uses a separate fresh observation after settlement"

        Expect.equal
            receipt.OperationId
            (CaseFixtures.operationId (id fixture 10))
            "Original settlement identity"

        Expect.equal
            (caseReceipt receipt).Revision
            Revision.first
            "No later business operation replaces the acceptance"

        Expect.equal
            (caseReceipt receipt).Snapshot
            SnapshotDisclosure.Withheld
            "Revocation before the receipt cut withholds original facts"

        Expect.equal
            (receipt.RecordedBy |> AuthorityRef.actor |> Option.get).ActorId
            ((CaseFixtures.actorId (id fixture 3)))
            "Original executor"

        let! denied =
            (Service.get
                (core fixture principal)
                ({
                    Target = caseTarget fixture "PROBE-1"
                })
                (CancellationToken.None))

        Expect.equal
            denied
            (Outcome.Rejected(
                Refusal.Access(AccessRefusal.RequesterNotActive RequesterKind.NoRoles)
            ))
            "Later reads use revoked people"
    }

[<Tests>]
let tests =
    testList
        "committed receipt context"
        [
            testCaseAsync
                "receipts preserve settlement and recheck current disclosure after commit"
                (run commitSnapshot)
        ]
