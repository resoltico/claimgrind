module ClaimGrind.IntegrationTests.GrantPaginationTests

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

let private page =
    function
    | Outcome.Succeeded p -> p
    | _ -> failtest "Expected grant page"

let private seedCases fixture (admin: ServiceContext) target =
    task {
        for n in 1..52 do
            let reference = "GRANT-" + string n

            let! opened =
                (ApprovedService.executeSubmission
                    admin
                    (((request
                        (fixture)
                        ((300 + n))
                        (reference)
                        (0L)
                        "case.open"
                        (ClaimGrind.TestSupport.Submissions.fields (
                            RegistrationInput.values (registration)
                        )))))
                    (token))

            let opened = accepted opened |> caseReceipt

            let! added =
                grant
                    admin
                    (id fixture (400 + n))
                    target
                    {
                        Role = Role.CaseReader
                        Scope = GrantTarget.caseId opened.CaseId
                    }
                    true

            let receipt = accepted added
            acceptedPeople added

            if n = 1 then
                let! reviewed =
                    Service.grants
                        admin
                        {
                            ActorId = id fixture 200
                            AfterCursor = None
                            Limit = 50
                        }
                        token

                let first =
                    (page reviewed).Items
                    |> List.find (fun item ->
                        item.Scope = GrantScope.Case(opened.CaseId, opened.Reference))

                Expect.equal
                    first.GrantedAt
                    receipt.RecordedAt
                    "Grant date is the immutable granting event's date"

                Expect.equal
                    first.GrantedBy
                    receipt.RecordedBy
                    "The granting author is resolved from that event"


    }

let private eraseCase (database: PostgresFixture.Database) (admin: ServiceContext) =
    task {
        let! steward =
            grant
                admin
                (id database.Fixture 604)
                database.Fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople steward

        let erase =
            ClaimGrind.TestSupport.Submissions.createRaw
                "case.erase"
                (id database.Fixture 605)
                (ClaimGrind.Application.Contracts.OperationBinding.Case(
                    caseTarget database.Fixture "GRANT-1",
                    (1L),
                    (Some(
                        reviewedErasureToken
                            database.Fixture.Store
                            database.Fixture.Owner
                            (caseTarget database.Fixture "GRANT-1")
                    ))
                ))
                (Map.empty)

        let! erased = (ApprovedService.executeSubmission admin ((erase)) (token))

        accepted erased |> ignore
    }

let private prepare (database: PostgresFixture.Database) =
    task {
        let! admin = caseWorker database.Fixture

        let target =
            PrincipalKey.service "https://issuer.example/" "grant-target"
            |> Result.defaultWith (string >> failtest)

        let! registered =
            ((task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (database.Fixture.Store)
                        ((id database.Fixture 200))
                        (target)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            ClaimGrind.TestSupport.DomainInputs.actorProfile
                        ))

                return! ApprovedService.executeSubmission (admin) submission ((token))
            }))

        acceptedPeople registered

        do! seedCases database.Fixture admin target

        for n, role in [ 600, Role.CaseReader; 601, Role.CaseHandler; 602, Role.PaymentRecorder ] do
            let! added =
                grant
                    admin
                    (id database.Fixture n)
                    target
                    {
                        Role = role
                        Scope = GrantTarget.Installation
                    }
                    true

            acceptedPeople added


        let! actors =
            (Service.actors
                admin
                ({
                    Role = None
                    Text = None
                    AfterCursor = None
                    Limit = 50
                })
                (token))

        let actorId =
            (page actors).Items
            |> List.find (fun a -> a.Principal = target)
            |> _.Actor.ActorId

        let! disabled =
            ((task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (database.Fixture.Store)
                        ((id database.Fixture 603))
                        (target)
                        (None)
                        "people.disable"
                        (Map.empty)

                return! ApprovedService.executeSubmission (admin) submission ((token))
            }))

        acceptedPeople disabled

        do! eraseCase database admin
        return admin, actorId
    }

let private indexCompatible (database: PostgresFixture.Database) targetId =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        use! transaction = connection.BeginTransactionAsync()
        let! _ = DatabaseSession.execute connection "SET LOCAL enable_seqscan=off" [||] token

        let! rows =
            DatabaseSession.rows
                connection
                ("EXPLAIN " + TransactionPages.grantPageSql)
                [|
                    box (ActorId.value targetId)
                    box "CASE_READER"
                    box (id database.Fixture 1)
                    box 51
                |]
                token

        let plan = rows |> List.map (DatabaseSession.value<string> 0) |> String.concat "\n"

        Expect.stringContains
            plan
            "grants_unique"
            "Existing ordered unique index can serve the bounded keyset"

        Expect.stringContains plan "Limit" "LIMIT+1 is applied in the database"
        do! transaction.RollbackAsync()
    }

let private changedTarget fixture (admin: ServiceContext) targetId cursor =
    task {
        let target =
            PrincipalKey.service "https://issuer.example/" "grant-target"
            |> Result.defaultWith (string >> failtest)

        let! removed =
            grant
                admin
                (id fixture 610)
                target
                {
                    Role = Role.PaymentRecorder
                    Scope = GrantTarget.Installation
                }
                false

        acceptedPeople removed

        let! current =
            (Service.grants
                admin
                ({
                    ActorId = targetId
                    AfterCursor = cursor
                    Limit = 50
                })
                (token))

        let current = page current

        Expect.isFalse
            (current.Items |> List.exists (fun g -> g.Role = Role.PaymentRecorder))
            "Later page sees current target grants rather than frozen multi-request state"
    }

let private callerRevocation (database: PostgresFixture.Database) =
    task {
        let! admin, targetId = prepare database

        let target =
            PrincipalKey.service "https://issuer.example/" "reviewer"
            |> Result.defaultWith (string >> failtest)

        let! registered =
            ((task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (database.Fixture.Store)
                        ((id database.Fixture 620))
                        (target)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            ClaimGrind.TestSupport.DomainInputs.actorProfile
                        ))

                return! ApprovedService.executeSubmission (admin) submission ((token))
            }))

        acceptedPeople registered

        let! authorized =
            grant
                admin
                (id database.Fixture 621)
                target
                {
                    Role = Role.Auditor
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople authorized
        let actor = core database.Fixture target

        let query =
            {
                ActorId = (ActorId.value (targetId))
                AfterCursor = None
                Limit = 1
            }

        let! first = (Service.grants actor (query) (token))
        let cursor = (page first).NextCursor

        let! revoked =
            grant
                admin
                (id database.Fixture 622)
                target
                {
                    Role = Role.Auditor
                    Scope = GrantTarget.Installation
                }
                false

        acceptedPeople revoked

        let! denied = (Service.grants actor ({ query with AfterCursor = cursor }) (token))

        Expect.equal
            denied
            (Outcome.Rejected(
                Refusal.Access(AccessRefusal.RequesterNotActive RequesterKind.NoRoles)
            ))
            "Current caller people precedes token acceptance"
    }

let private cursorIsolation fixture (admin: ServiceContext) (query: GrantsRequest) cursor =
    task {
        let! crossTarget =
            (Service.grants
                admin
                ({ query with
                    ActorId = id fixture 1
                    AfterCursor = cursor
                })
                (token))

        Expect.equal crossTarget (Outcome.Rejected Refusal.InvalidCursor) "Target is bound"

        let! crossEndpoint =
            (Service.actors
                admin
                ({
                    Role = None
                    Text = None
                    AfterCursor = cursor
                    Limit = 50
                })
                (token))

        Expect.equal crossEndpoint (Outcome.Rejected Refusal.InvalidCursor) "Endpoint is bound"

        let! missing =
            (Service.grants admin ({ query with ActorId = id fixture 999 }) (token))

        Expect.equal
            missing
            (Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable))
            "Absent target refuses generically"

    }

let private traversal (database: PostgresFixture.Database) =
    task {
        let! admin, targetId = prepare database

        let query =
            {
                ActorId = (ActorId.value (targetId))
                AfterCursor = None
                Limit = 50
            }

        do! indexCompatible database targetId
        let! first = (Service.grants admin (query) (token))
        let first = page first
        Expect.equal first.Items.Length 50 "Target grants do not expand actor rows"

        Expect.equal
            first.Actor.Actor.ActorId
            targetId
            "The related header retains the resolved actor identity"

        Expect.equal
            first.Actor.Principal
            (PrincipalKey.service "https://issuer.example/" "grant-target"
             |> Result.defaultWith (string >> failtest))
            "The same snapshot supplies the stored principal for profile edits"

        Expect.isNone first.Actor.Contact "A target without an authored contact reports absence"


        Expect.isFalse
            (first.Actor.Actor.Availability = ActorAvailability.Available)
            "Disabled target header is reviewable"

        let! last =
            (Service.grants
                admin
                ({ query with
                    AfterCursor = first.NextCursor
                })
                (token))

        let last = page last
        let all = first.Items @ last.Items
        Expect.equal all.Length 55 "All case and installation grants traverse"
        Expect.equal (Set.ofList all).Count 55 "No duplicated or omitted grant"

        let erasedId = CaseFixtures.caseId (id database.Fixture 301)

        let! erased = Service.get admin { Target = CaseSelector.Id erasedId } token

        let reference =
            match erased with
            | Outcome.Succeeded view -> view.Snapshot.Reference
            | _ -> failtest "Erased scope remains readable by the administrator"

        Expect.isTrue
            (all
             |> List.exists (fun row ->
                 row.Role = Role.CaseReader && row.Scope = GrantScope.Case(erasedId, reference)))
            "Erased scope reference remains reviewable"

        Expect.isNone last.NextCursor "End follows last included grant"

        do! cursorIsolation database.Fixture admin query first.NextCursor
        do! changedTarget database.Fixture admin (ActorId.value (targetId)) first.NextCursor
        let! _ = verified database
        return ()
    }

let private boundaries (database: PostgresFixture.Database) =
    task {
        let! admin, targetId = prepare database
        let mutable cursor = None
        let mutable all = []
        let mutable complete = false

        while not complete do
            let! result =
                (Service.grants
                    admin
                    ({
                        ActorId = (ActorId.value (targetId))
                        AfterCursor = cursor
                        Limit = 1
                    })
                    (token))

            let current = page result
            all <- all @ current.Items
            cursor <- current.NextCursor
            complete <- cursor.IsNone

        Expect.equal all.Length 55 "All role/null/case keyset boundaries traverse with LIMIT+1"
        let reader = all |> List.filter (fun g -> g.Role = Role.CaseReader)

        Expect.equal
            (List.last reader).Scope
            GrantScope.Installation
            "NULL installation comes last within role"

        Expect.equal (Set.ofList all).Count 55 "No duplicate across nullable position boundaries"
    }

let private changeTarget fixture (admin: ServiceContext) =
    task {
        let target =
            PrincipalKey.service "https://issuer.example/" "grant-target"
            |> Result.defaultWith (string >> failtest)

        let! enabled =
            ((task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 630))
                        (target)
                        (None)
                        "people.enable"
                        (Map.empty)

                return! ApprovedService.executeSubmission (admin) submission ((token))
            }))

        acceptedPeople enabled

        let! removed =
            grant
                admin
                (id fixture 631)
                target
                {
                    Role = Role.CaseHandler
                    Scope = GrantTarget.Installation
                }
                false

        acceptedPeople removed
    }

let private concurrentSnapshot (database: PostgresFixture.Database) =
    task {
        let! admin, targetId = prepare database

        let entered =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        use release = new ManualResetEventSlim(false)

        let store =
            PaginationTests.PausedPageStore(database.Fixture.Store, entered, release)

        let actor =
            Service.create
                ignore
                BuildIdentity.current.Version
                database.Fixture.InstallationId
                (store :> IStore)
                database.Fixture.Calendar

                database.Fixture.Owner

        let query =
            {
                ActorId = (ActorId.value (targetId))
                AfterCursor = None
                Limit = 50
            }

        let reading =
            Task.Run<Outcome<PeopleGrantPage>>(
                Func<Task<Outcome<PeopleGrantPage>>>(fun () ->
                    (Service.grants actor (query) (token)))
            )

        try
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.0)

            do! changeTarget database.Fixture admin
        finally
            release.Set()

        let! prior = reading
        let prior = page prior

        Expect.isFalse
            (prior.Actor.Actor.Availability = ActorAvailability.Available)
            "Target header comes from pre-change snapshot"

        Expect.contains
            (prior.Items
             |> List.map (fun row -> ({ Role = row.Role; Scope = row.Scope }: ScopedGrant)))
            {
                Role = Role.CaseHandler
                Scope = GrantScope.Installation
            }
            "Rows share the target-header snapshot"

        let! fresh = (Service.grants admin (query) (token))
        let fresh = page fresh

        Expect.isTrue
            (fresh.Actor.Actor.Availability = ActorAvailability.Available)
            "Fresh page observes enabled target"

        Expect.isFalse
            (fresh.Items |> List.exists (fun g -> g.Role = Role.CaseHandler))
            "Fresh page observes removed grant"
    }

[<Tests>]
let tests =
    testList
        "bounded grant review"
        [
            testCaseAsync
                "target header authorization and bounded rows share a paused RR snapshot"
                (run concurrentSnapshot)
            testCaseAsync "revoked caller cannot continue target review" (run callerRevocation)
            testCaseAsync
                "real target traversal exceeds fifty and retains erased and disabled scopes"
                (run traversal)
            testCaseAsync
                "role and nullable case positions traverse without omission"
                (run boundaries)
        ]
