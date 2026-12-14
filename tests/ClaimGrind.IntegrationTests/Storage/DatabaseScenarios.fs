module ClaimGrind.IntegrationTests.DatabaseScenarios

open ClaimGrind.CommandLine

open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

open System
open System.Security.Cryptography
open System.Threading
open Expecto
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.TestSupport.StoreFixtures


let internal token = CancellationToken.None

let internal run action =
    async {
        let! database = PostgresFixture.create () |> Async.AwaitTask

        try
            do! action database |> Async.AwaitTask
        finally
            database.Fixture.Dispose()
    }

let internal sql (database: PostgresFixture.Database) text =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! _ = DatabaseSession.execute connection text [||] token
        return ()
    }

/// Reset only a newly owned fixture before exercising a fresh installation.
let internal resetForInitialization (connection: Npgsql.NpgsqlConnection) =
    task {
        let! _ =
            DatabaseSession.execute
                connection
                "DROP SCHEMA claimgrind CASCADE; DROP EXTENSION pg_trgm"
                [||]
                token

        return ()
    }

let internal refused action message =
    task {
        let mutable refused = false

        try
            let! _ = action () in ()
        with _ ->
            refused <- true

        Expect.isTrue refused message
    }

let internal populated (database: PostgresFixture.Database) =
    task {
        let! actor = caseWorker database.Fixture

        let! outcome =
            (Service.executeSubmission
                actor
                (((request
                    (database.Fixture)
                    (10)
                    ("synthetic-a")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))))
                (token))

        let receipt = accepted outcome

        let! second =
            (Service.executeSubmission
                actor
                (((request
                    (database.Fixture)
                    (11)
                    ("synthetic-b")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))))
                (token))

        accepted second |> ignore

        return actor, receipt
    }

let internal verify (database: PostgresFixture.Database) =
    Verification.verify database.OwnerSource database.MasterKey None token

let internal erasureFixture (database: PostgresFixture.Database) =
    task {
        let! actor, _ = populated database

        let! granted =
            grant
                actor
                (id database.Fixture 12)
                database.Fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople granted
        return actor
    }

let internal erased fixture (actor: ServiceContext) =
    task {
        let request = request (fixture) (13) ("synthetic-a") (1L) "case.erase" (Map.empty)

        let! result = (Service.executeSubmission actor ((request)) (token))

        return accepted result
    }

let internal position =
    function
    | VerificationResult.Verified position -> position
    | VerificationResult.Diverged _ -> failtest "Expected consistent ledger"

let internal diverged code =
    function
    | VerificationResult.Diverged finding ->
        Expect.equal finding.Finding code "Exact verification divergence"
    | _ -> failtest "Expected typed divergence"

let internal exec (database: PostgresFixture.Database) arguments =
    task {
        let! result = database.Container.ExecAsync arguments

        Expect.equal
            result.ExitCode
            (Nullable 0L)
            ("Synthetic database backup/restore command succeeds: " + result.Stderr)
    }

let internal initialOwner (database: PostgresFixture.Database) : InitialOwner =
    {
        Principal = database.Fixture.Owner
        Profile = DomainInputs.ownerProfile
        Roles = []
    }

let internal concurrentInitialization (database: PostgresFixture.Database) =
    task {
        use! blocker = database.OwnerSource.OpenConnectionAsync()
        do! resetForInitialization blocker
        use! transaction = blocker.BeginTransactionAsync()

        let! _ =
            DatabaseSession.execute
                blocker
                "SELECT pg_advisory_xact_lock(4849322681855856466)"
                [||]
                token

        use setup =
            new Administration(
                PostgresFixture.ownerConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey
            )

        let attempts =
            [|
                for _ in 1..8 ->
                    task {
                        try
                            let! installation =
                                setup.Initialize("Etc/UTC", initialOwner database, token)

                            return Some installation.InstallationId
                        with :? InvalidOperationException ->
                            return None
                    }
            |]

        let mutable waiting = false
        let mutable namespacePresent = false

        try
            for _ in 1..100 do
                if not waiting then
                    let! rows =
                        DatabaseSession.rows
                            blocker
                            "SELECT count(*) FROM pg_locks WHERE locktype='advisory' AND NOT granted AND database=(SELECT oid FROM pg_database WHERE datname=current_database())"
                            [||]
                            token

                    waiting <- DatabaseSession.value<int64> 0 rows.Head = 8L

                    if not waiting then
                        do! System.Threading.Tasks.Task.Delay 50

            let! present = Baseline.exists blocker token
            namespacePresent <- present
        finally
            transaction.Rollback()

        let! attempts = System.Threading.Tasks.Task.WhenAll attempts
        let ids = attempts |> Array.choose (fun value -> value)

        Expect.equal
            ids.Length
            1
            "Only the first initializer installs; other nonempty attempts refuse"

        Expect.isTrue waiting "Every initializer waits before namespace discovery"
        Expect.isFalse namespacePresent "No installation work precedes the administration lock"
        Expect.equal (ids |> Array.distinct |> Array.length) 1 "One installed identity"

        let! installation, openedCipher =
            InstallationCheck.openRuntime database.RuntimeSource database.MasterKey token

        use _openedCipher = openedCipher

        Expect.equal
            installation.InstallationId
            ids[0]
            "The admitted tuple is the successful initializer's tuple"
    }

let internal initializationRollback (database: PostgresFixture.Database) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        do! resetForInitialization connection
        // Only fixture role changes use the bootstrap superuser.
        use! bootstrap = database.SuperuserSource.OpenConnectionAsync()

        let! _ =
            DatabaseSession.execute
                bootstrap
                "DROP OWNED BY claimgrind_runtime; DROP ROLE claimgrind_runtime"
                [||]
                token

        do!
            refused
                (fun () ->
                    SchemaAdministration.initialize
                        database.OwnerSource
                        database.MasterKey
                        "Etc/UTC"
                        (fun _ _ _ -> System.Threading.Tasks.Task.FromResult(()))
                        token)
                "Missing runtime role makes the baseline fail after DDL"

        let! present = Baseline.exists connection token
        Expect.isFalse present "Failed installation leaves no namespace or identity"

        let! moduleRows =
            DatabaseSession.rows
                connection
                "SELECT EXISTS(SELECT FROM pg_extension WHERE extname='pg_trgm')"
                [||]
                token

        Expect.isFalse
            (DatabaseSession.value<bool> 0 moduleRows.Head)
            "The extension created by the failed installation rolls back with its schema"

        let! _ =
            DatabaseSession.execute bootstrap "CREATE ROLE claimgrind_runtime LOGIN" [||] token

        let! _ =
            DatabaseSession.execute
                bootstrap
                "GRANT CONNECT ON DATABASE postgres TO claimgrind_runtime"
                [||]
                token

        let! _ =
            SchemaAdministration.initialize
                database.OwnerSource
                database.MasterKey
                "Etc/UTC"
                (fun _ _ _ -> System.Threading.Tasks.Task.FromResult(()))
                token

        let! _ = Baseline.require connection token
        return ()
    }
