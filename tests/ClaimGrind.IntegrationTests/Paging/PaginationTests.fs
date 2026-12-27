module ClaimGrind.IntegrationTests.PaginationTests

open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Threading
open System.Threading.Tasks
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
open ClaimGrind.IntegrationTests.VerificationSupport

let private query after limit : PageRequest = { AfterCursor = after; Limit = limit }

let private page (outcome: Outcome<CaseSummaryPage>) =
    match outcome with
    | Outcome.Succeeded value -> value
    | _ -> failtest "Expected authorized page"

let private setup (database: PostgresFixture.Database) =
    task {
        let! admin = caseWorker database.Fixture

        for n, reference in [ 10, "CASE-A"; 11, "CASE-B"; 12, "CASE-C" ] do
            let! result =
                (ApprovedService.executeSubmission
                    admin
                    (((request
                        (database.Fixture)
                        (n)
                        (reference)
                        (0L)
                        "case.open"
                        (ClaimGrind.TestSupport.Submissions.fields (
                            RegistrationInput.values (registration)
                        )))))
                    (token))

            accepted result |> ignore

        let principal =
            PrincipalKey.human "https://issuer.example/" "reader"
            |> Result.defaultWith (string >> failtest)

        let! registered =
            ((task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (database.Fixture.Store)
                        ((id database.Fixture 3))
                        (principal)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            ClaimGrind.TestSupport.DomainInputs.actorProfile
                        ))

                return! ApprovedService.executeSubmission (admin) submission ((token))
            }))

        acceptedPeople registered

        let! granted =
            grant
                admin
                (id database.Fixture 4)
                principal
                {
                    Role = Role.CaseReader
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople granted
        return admin, principal, core database.Fixture principal
    }

let private revocation (database: PostgresFixture.Database) =
    task {
        let! admin, principal, actor = setup database

        let! first =
            (Service.list
                actor
                ((ClaimGrind.TestSupport.Inputs.caseListPage (query None 1)))
                (token))

        let cursor = (page first).NextCursor
        Expect.isSome cursor "Real database issues a continuation"

        let! revoked =
            grant
                admin
                (id database.Fixture 5)
                principal
                {
                    Role = Role.CaseReader
                    Scope = GrantTarget.Installation
                }
                false

        acceptedPeople revoked

        let! next =
            (Service.list
                actor
                ((ClaimGrind.TestSupport.Inputs.caseListPage (query cursor 2)))
                (token))

        Expect.equal
            next
            (Outcome.Rejected(
                Refusal.Access(AccessRefusal.RequesterNotActive RequesterKind.NoRoles)
            ))
            "Current grants are rechecked at the real database boundary"
    }

type internal PausedPageStore
    (inner: IStore, entered: TaskCompletionSource, release: ManualResetEventSlim) =
    let pause () =
        entered.TrySetResult() |> ignore

        if not (release.Wait(TimeSpan.FromSeconds 3.0)) then
            failtest "Page release was not signalled"

    interface IStore with
        member _.RecordDisclosure(event, token) = inner.RecordDisclosure(event, token)

        member _.KeyAttachment attachment = inner.KeyAttachment attachment
        member _.Context query = inner.Context query
        member _.Write operation = inner.Write operation

        member _.Read operation =
            inner.Read
                { operation with
                    Work =
                        fun tx ->
                            pause ()
                            operation.Work tx
                }

let private freshAdvice (actor: ServiceContext) cursor current expected =
    task {
        Expect.isTrue
            ((page current).Offers
             |> List.exists (function
                 | InstallationOffer.Open _ -> true
                 | _ -> false))
            "Paused rows retain the same registrar snapshot advice"

        let! fresh =
            Service.list actor (ClaimGrind.TestSupport.Inputs.caseListPage (query None 1)) token

        Expect.isFalse
            ((page fresh).Offers
             |> List.exists (function
                 | InstallationOffer.Open _ -> true
                 | _ -> false))
            "Fresh reader page has no OPEN advice"

        let! stale =
            Service.list actor (ClaimGrind.TestSupport.Inputs.caseListPage (query cursor 50)) token

        Expect.equal
            stale
            (Outcome.Rejected Refusal.TraversalChanged)
            "The new case changes the authorized traversal for a fresh read"

        let freshCursor = (page fresh).NextCursor
        Expect.isSome freshCursor "Restarting returns a new continuation"

        let! next =
            Service.list
                actor
                (ClaimGrind.TestSupport.Inputs.caseListPage (query freshCursor 50))
                token

        Expect.equal
            ((page fresh).Items @ (page next).Items |> List.map _.CaseId |> List.sort)
            expected
            "The restarted traversal includes the newly accepted case"

        Expect.isFalse
            ((page next).Offers
             |> List.exists (function
                 | InstallationOffer.Open _ -> true
                 | _ -> false))
            "Restarted continuation uses current people and does not restore registrar advice"
    }

let private snapshot (database: PostgresFixture.Database) =
    task {
        let! admin, principal, actor = setup database

        let! promoted =
            grant
                admin
                (id database.Fixture 30)
                principal
                {
                    Role = Role.CaseRegistrar
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople promoted

        let! first =
            (Service.list
                actor
                ((ClaimGrind.TestSupport.Inputs.caseListPage (query None 1)))
                (token))

        let cursor = (page first).NextCursor
        Expect.isSome cursor "The paused request will use a real continuation"

        let entered =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        use release = new ManualResetEventSlim(false)
        let store = PausedPageStore(database.Fixture.Store, entered, release)

        let facade =
            Service.create
                ignore
                BuildIdentity.current.Version
                database.Fixture.InstallationId
                (store :> IStore)
                database.Fixture.Calendar

                principal

        let reading =
            Task.Run<Outcome<CaseSummaryPage>>(
                Func<Task<Outcome<CaseSummaryPage>>>(fun () ->
                    (Service.list
                        facade
                        ((ClaimGrind.TestSupport.Inputs.caseListPage (query cursor 50)))
                        (token)))
            )

        try
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.0)

            let! revoked =
                grant
                    admin
                    (id database.Fixture 5)
                    principal
                    {
                        Role = Role.CaseRegistrar
                        Scope = GrantTarget.Installation
                    }
                    false

            acceptedPeople revoked

            let! later =
                (ApprovedService.executeSubmission
                    admin
                    (((request
                        (database.Fixture)
                        (13)
                        ("CASE-AFTER")
                        (0L)
                        "case.open"
                        (ClaimGrind.TestSupport.Submissions.fields (
                            RegistrationInput.values (registration)
                        )))))
                    (token))

            accepted later |> ignore
        finally
            release.Set()

        let! current = reading

        Expect.equal
            ((page first).Items @ (page current).Items |> List.map _.CaseId |> List.sort)
            ([ 10; 11; 12 ]
             |> List.map (id database.Fixture >> CaseFixtures.caseId)
             |> List.sort)
            "Authorization and data share the earlier read snapshot"

        do!
            freshAdvice
                actor
                cursor
                current
                ([ 10; 11; 12; 13 ]
                 |> List.map (id database.Fixture >> CaseFixtures.caseId)
                 |> List.sort)
    }

[<Tests>]
let tests =
    testList
        "database cursor people"
        [
            testCaseAsync
                "a real grant revocation refuses continuation on the next page"
                (run revocation)
            testCaseAsync
                "cursor validation and page fetch share one snapshot across accepted concurrent changes"
                (run snapshot)
        ]
