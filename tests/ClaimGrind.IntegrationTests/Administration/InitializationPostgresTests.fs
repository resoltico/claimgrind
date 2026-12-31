module ClaimGrind.IntegrationTests.InitializationPostgresTests

open System
open Expecto
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Wire
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open System.Threading

let private token = CancellationToken.None

let private withDatabase
    (create: unit -> System.Threading.Tasks.Task<PostgresFixture.Database>)
    action
    =
    async {
        let! database = create () |> Async.AwaitTask

        try
            do! action database |> Async.AwaitTask
        finally
            database.Fixture.Dispose()
    }

let private run = withDatabase PostgresFixture.create

let private sql (database: PostgresFixture.Database) statement parameters =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! _ = DatabaseSession.execute connection statement parameters token
        return ()
    }

/// Only this newly owned fixture is reset, before testing fresh installation.
let private reset (database: PostgresFixture.Database) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        do! DatabaseScenarios.resetForInitialization connection
    }

let private owner (database: PostgresFixture.Database) : InitialOwner =
    {
        Principal = database.Fixture.Owner
        Profile = DomainInputs.ownerProfile
        Roles = [ Role.CaseHandler; Role.PaymentRecorder; Role.DataSteward; Role.Auditor ]
    }

let private initialization (database: PostgresFixture.Database) =
    task {
        do! reset database

        use administration =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        let! installation = administration.Initialize("Etc/UTC", owner database, token)
        let! status = administration.Status token
        Expect.equal status.InstallationId installation.InstallationId "One committed installation"

        Expect.equal
            status.Position.Sequence
            Sequence.first
            "Identity, profile, and four additional grants are one complete operation"

        Expect.equal status.Actors 1L "The owner is present with its schema"
        let initial = status.InitialOwner |> Option.get
        let! bootstrap = administration.Head token

        Expect.equal
            initial.DisplayName
            (DisplayName.Named(DomainInputs.name DomainInputs.ownerProfile.DisplayName))
            "Status identifies the authored owner"

        let settings =
            Npgsql.NpgsqlConnectionStringBuilder(PostgresFixture.adminConnectionString database)

        settings.Username <- "claimgrind_runtime"
        settings.Password <- "synthetic-only"

        let! runtime =
            Runtime.openConnection
                settings.ConnectionString
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        use runtime = runtime |> Result.defaultWith (string >> failtest)

        let service =
            Service.create
                ignore
                BuildIdentity.current.Version
                installation.InstallationId
                (Runtime.store runtime)
                database.Fixture.Calendar
                database.Fixture.Owner

        let! context = Service.context service () token

        match context with
        | Outcome.Succeeded {
                                Requester = RequesterState.Active context
                            } ->
            Expect.equal
                (context.Roles |> List.map _.Role |> Set.ofList)
                (Set.ofList
                    [
                        Role.Owner
                        Role.CaseHandler
                        Role.PaymentRecorder
                        Role.DataSteward
                        Role.Auditor
                    ])
                "All requested roles are immediately usable"
        | other -> failtestf "Active owner required: %A" other

        let! opened =
            ApprovedService.executeSubmission
                service
                (ClaimGrind.TestSupport.Submissions.createRaw
                    "case.open"
                    (Guid.CreateVersion7())
                    (ClaimGrind.Application.Contracts.OperationBinding.CaseNew(0L))
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (DomainInputs.registration)
                    )))
                token

        Expect.isTrue
            (match opened.Outcome with
             | ExecuteResult.Accepted _ -> true
             | _ -> false)
            "No self-grant step is needed before opening a case"

        let! verified =
            administration.Verify(None, None, System.DateTimeOffset.UtcNow, token)

        Expect.isTrue
            (match verified with
             | VerificationResult.Verified _ -> true
             | _ -> false)
            "Bootstrap extra-role effects replay"

        let! erase =
            personSubmission
                service.Store
                (Guid.CreateVersion7())
                database.Fixture.Owner
                None
                "people.eraseProfile"
                Map.empty

        let! erased = ApprovedService.executeSubmission service erase token
        acceptedPeople erased

        let! reopened =
            Runtime.openConnection
                settings.ConnectionString
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        use _restarted = reopened |> Result.defaultWith (string >> failtest)

        let! checkedHistory =
            administration.Verify(Some bootstrap, None, System.DateTimeOffset.UtcNow, token)

        match checkedHistory with
        | VerificationResult.Verified _ -> ()
        | other -> failtestf "Trusted public bootstrap after profile erasure must verify: %A" other

        let mutable refused = false

        try
            let! _ = administration.Initialize("Etc/UTC", owner database, token)
            ()
        with :? InvalidOperationException ->
            refused <- true

        Expect.isTrue refused "Nonempty installation refuses a repeat"

    }

let private rollback (database: PostgresFixture.Database) =
    task {
        do! reset database

        // A superuser trigger injects a late failure into ordinary owner initialization.
        use! faultInjector = database.SuperuserSource.OpenConnectionAsync()

        let! _ =
            DatabaseSession.execute
                faultInjector
                "CREATE FUNCTION public.reject_initial_grant() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.role='PAYMENT_RECORDER' THEN RAISE EXCEPTION 'synthetic bootstrap failure'; END IF; RETURN NEW; END $$; CREATE TRIGGER reject_initial_grant BEFORE INSERT ON claimgrind.grants FOR EACH ROW EXECUTE FUNCTION public.reject_initial_grant()"
                [||]
                token

        use administration =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        let mutable failure = None

        try
            let! _ = administration.Initialize("Etc/UTC", owner database, token)
            ()
        with :? Npgsql.PostgresException as error ->
            failure <- Some(error.SqlState, error.MessageText)

        Expect.equal
            failure
            (Some("P0001", "synthetic bootstrap failure"))
            "The injected late grant failure was reached"

        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! present = DatabaseScenarios.installed connection

        Expect.isFalse
            present
            "Installation, owner identity, profile, grant sources and ledger roll back together"
    }

let private schemaOnlyRefused (database: PostgresFixture.Database) =
    task {
        let! runtime =
            Runtime.openConnection
                (PostgresFixture.runtimeConnectionString database)
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        match runtime with
        | Error fault ->
            Expect.equal fault RuntimeOpenFault.InstallationInvalid "Schema alone cannot be served"
        | Ok runtime ->
            runtime.Dispose()
            failtest "A first owner is required for runtime admission"

        use administration =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        let! refusal =
            task {
                try
                    let! _ = administration.InitializeIfMissing("Etc/UTC", owner database, token)

                    return None
                with error ->
                    return Some(Administration.ClassifyFailure(false, CommitWatch(), error))
            }

        Expect.equal
            refusal
            (Some(AdministrationFailure.Fault OperatorFault.InstallationInvalid))
            "Skip cannot adopt a schema-only fixture"
    }

/// The register is initialized in one commit and the witness enrolled in a second.
let private cancelledBeforeEnrollment (database: PostgresFixture.Database) =
    task {
        do! reset database
        use witness = PostgresFixture.createWitness ()
        let! _, witnessAdmin = PostgresFixture.setupWitness witness token
        use inspector = NpgsqlDataSource.Create(witness.Container.GetConnectionString())
        use! holder = inspector.OpenConnectionAsync()
        use! holding = holder.BeginTransactionAsync()

        let! _ =
            DatabaseSession.execute
                holder
                "LOCK TABLE claimgrind_witness.installations IN ACCESS EXCLUSIVE MODE"
                [||]
                token

        use administration =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        let! outcome =
            BetweenCommits.cancel inspector "%claimgrind_witness%" (fun token ->
                task {
                    let! installation = administration.Initialize("Etc/UTC", owner database, token)
                    do! administration.EnrollWitness(witnessAdmin, installation, token)
                })

        do! holding.RollbackAsync()

        Expect.equal
            outcome
            (Some AdministrationFailure.OutcomeUnknown)
            "The register was initialized, so the cancellation is not reported as without effect"

        let! status = administration.Status token
        Expect.isSome status.InitialOwner "The first commit is in the register"
    }

/// The witness takes the enrollment and then stops answering.
let private witnessLostAfterEnrollment (database: PostgresFixture.Database) =
    task {
        do! reset database
        use witness = PostgresFixture.createWitness ()
        let! _, witnessAdmin = PostgresFixture.setupWitness witness token
        use superuser = NpgsqlDataSource.Create(witness.Container.GetConnectionString())
        use! connection = superuser.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT pg_get_functiondef(p.oid) FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname='claimgrind_witness' AND p.proname='is_active'"
                [||]
                token

        let definition = DatabaseSession.value<string> 0 (List.exactlyOne rows)
        let body = definition.IndexOf("AS $function$", StringComparison.Ordinal)
        Expect.isGreaterThan body 0 "The definition has a body"

        let stalled =
            Text.RegularExpressions.Regex.Replace(
                definition.Substring(0, body),
                @"LANGUAGE \w+",
                "LANGUAGE plpgsql"
            )
            + "AS $function$ BEGIN PERFORM pg_sleep(30); RETURN true; END $function$"

        let! _ = DatabaseSession.execute connection stalled [||] token

        use administration =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        let commits = CommitWatch()

        let! outcome =
            commits.Observe(fun () ->
                task {
                    try
                        let! installation =
                            administration.Initialize("Etc/UTC", owner database, token)

                        do! administration.EnrollWitness(witnessAdmin, installation, token)
                        return None
                    with error ->
                        return Some(Administration.ClassifyFailure(false, commits, error))
                })

        Expect.equal
            outcome
            (Some AdministrationFailure.OutcomeUnknown)
            "A silent witness is no invalid connection file"
    }

/// This fixture runs without fsync.
let private unwitnessable (database: PostgresFixture.Database) =
    task {
        do! reset database
        use witness = PostgresFixture.createWitness ()
        let! _, witnessAdmin = PostgresFixture.setupWitness witness token

        use administration =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        let! refusal =
            task {
                try
                    do! administration.CheckWitness(witnessAdmin, token)
                    return None
                with error ->
                    return Some(Administration.ClassifyFailure(false, CommitWatch(), error))
            }

        Expect.equal
            refusal
            (Some(AdministrationFailure.Fault OperatorFault.UnsupportedDatabase))
            "The check that precedes initialization names the database"
    }

[<Tests>]
let tests =
    testList
        "atomic owner initialization"
        [
            testCaseAsync
                "owner roles are usable at the first runtime connection"
                (run initialization)
            testCaseAsync "late owner grant failure leaves no partial schema" (run rollback)
            testCaseAsync "schema alone cannot be served or skipped" (run schemaOnlyRefused)
            testCaseAsync
                "a cancellation before the witness is enrolled does not deny the initialization"
                (withDatabase PostgresFixture.createDurable cancelledBeforeEnrollment)
            testCaseAsync
                "a witness that falls silent after enrollment leaves the outcome unknown"
                (withDatabase PostgresFixture.createDurable witnessLostAfterEnrollment)
            testCaseAsync
                "a register that cannot be witnessed is refused before it is initialized"
                (run unwitnessable)
        ]
