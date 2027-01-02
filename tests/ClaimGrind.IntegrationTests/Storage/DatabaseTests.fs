module ClaimGrind.IntegrationTests.DatabaseTests

open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

open System
open System.Security.Cryptography
open System.Threading
open Expecto
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.DatabaseScenarios


let private expectProfileRefusal name (action: unit -> System.Threading.Tasks.Task<'a>) =
    task {
        let! fault =
            task {
                try
                    let! _ = action ()
                    return None
                with :? OperatorFaultException as error ->
                    return Some error.Fault
            }

        Expect.equal fault (Some OperatorFault.UnsupportedDatabase) name
    }

let private databaseProfile (database: PostgresFixture.Database) =
    task {
        use! runtimeConnection = database.RuntimeSource.OpenConnectionAsync(token)
        do! DatabaseProfile.require runtimeConnection token
        let! checkpoint = VerificationSupport.checkpoint database

        // The cluster operator provisions the deliberate locale mismatch.
        use! bootstrap = database.SuperuserSource.OpenConnectionAsync()

        let! _ =
            DatabaseSession.execute
                bootstrap
                "CREATE DATABASE claimgrind_libc OWNER claimgrind_owner TEMPLATE template0 LOCALE_PROVIDER libc LOCALE 'C'"
                [||]
                token

        let ownerSettings =
            Npgsql.NpgsqlConnectionStringBuilder(PostgresFixture.adminConnectionString database)

        ownerSettings.Database <- "claimgrind_libc"

        use administration =
            new Administration(
                ownerSettings.ConnectionString,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        let handle =
            MaintenanceHandle.create 1L (Guid.Parse "10000000-0000-4000-8000-000000000001")
            |> Option.get

        let owner = initialOwner database

        do!
            expectProfileRefusal "Initialize" (fun () ->
                administration.Initialize("Etc/UTC", owner, token))

        do!
            expectProfileRefusal "Initialize if missing" (fun () ->
                administration.InitializeIfMissing("Etc/UTC", owner, token))

        do! expectProfileRefusal "Status" (fun () -> administration.Status token)
        do! expectProfileRefusal "Checkpoint capture" (fun () -> administration.Head token)

        do!
            expectProfileRefusal "Verification" (fun () ->
                administration.Verify(None, None, System.DateTimeOffset.UtcNow, token))

        do!
            expectProfileRefusal "Rebuild" (fun () ->
                administration.Rebuild(checkpoint, handle, token))

        do!
            expectProfileRefusal "Restore admission" (fun () ->
                administration.AdmitRestoredInstallation(checkpoint, handle, token))

        do!
            expectProfileRefusal "Owner recovery" (fun () ->
                administration.RecoverOwner(
                    {
                        ActorId = None
                        Principal = owner.Principal
                        Name = None
                    },
                    token
                ))

        let runtimeSettings =
            Npgsql.NpgsqlConnectionStringBuilder(PostgresFixture.runtimeConnectionString database)

        runtimeSettings.Database <- ownerSettings.Database

        let! startup =
            Runtime.openConnection
                runtimeSettings.ConnectionString
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        match startup with
        | Error RuntimeOpenFault.UnsupportedDatabase -> ()
        | Error fault -> failtestf "Expected unsupported database at startup, got %A" fault
        | Ok runtime ->
            runtime.Dispose()
            failtest "The Web runtime admitted a libc database."

        use source = Npgsql.NpgsqlDataSource.Create(ownerSettings.ConnectionString)
        use! connection = source.OpenConnectionAsync(token)
        let! present = Baseline.exists connection token
        Expect.isFalse present "Refusals leave the second database uninitialized"
    }

let private administrationAdmission (database: PostgresFixture.Database) =
    task {
        let! _ = ClaimGrind.TestSupport.StoreFixtures.bootstrap database.Fixture

        use admin =
            new Administration(
                PostgresFixture.adminConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        let! status = admin.Status token

        Expect.equal
            status.InstallationId
            database.Installation.InstallationId
            "The administration login is admitted"

        let refused name (candidate: Administration) =
            task {
                let! observed =
                    task {
                        try
                            let! _ = candidate.Status token
                            return None
                        with :? OperatorFaultException as error ->
                            return Some error.Fault
                    }

                Expect.equal observed (Some OperatorFault.PermissionDenied) name
            }

        // Each unsafe change is injected independently by the synthetic cluster operator.
        use! bootstrap = database.SuperuserSource.OpenConnectionAsync()

        let operatorChange (apply: string) (undo: string) name =
            task {
                let! _ = DatabaseSession.execute bootstrap apply [||] token
                do! refused name admin
                let! _ = DatabaseSession.execute bootstrap undo [||] token
                return ()
            }

        for attribute in [ "SUPERUSER"; "CREATEROLE"; "CREATEDB"; "REPLICATION"; "BYPASSRLS" ] do
            do!
                operatorChange
                    $"ALTER ROLE claimgrind_admin {attribute}"
                    $"ALTER ROLE claimgrind_admin NO{attribute}"
                    $"The administration login with {attribute} is refused"

        do!
            operatorChange
                "GRANT claimgrind_owner TO claimgrind_admin"
                "REVOKE claimgrind_owner FROM claimgrind_admin"
                "An administration login that is a member of the owner is refused"

        do!
            operatorChange
                "ALTER DATABASE postgres OWNER TO claimgrind_admin"
                "ALTER DATABASE postgres OWNER TO claimgrind_owner"
                "An administration login that owns the database is refused"

        let impersonating role =
            Npgsql
                .NpgsqlConnectionStringBuilder(
                    database.Container.GetConnectionString(),
                    Options = $"-c role={role}"
                )
                .ConnectionString

        use impersonatingSource =
            Npgsql.NpgsqlDataSource.Create(impersonating "claimgrind_admin")

        use! impersonatingConnection = impersonatingSource.OpenConnectionAsync(token)

        let! identity =
            DatabaseSession.rows
                impersonatingConnection
                "SELECT session_user::text, current_user::text"
                [||]
                token

        let role = List.exactlyOne identity

        Expect.equal
            (DatabaseSession.value<string> 0 role)
            "postgres"
            "The authenticated role is still the superuser"

        Expect.equal
            (DatabaseSession.value<string> 1 role)
            "claimgrind_admin"
            "The startup option selected the administration role"

        for candidate in [ "claimgrind_admin"; "claimgrind_owner" ] do
            use impersonator =
                new Administration(
                    impersonating candidate,
                    BuildIdentity.current.Version,
                    database.MasterKey,
                    PostgresFixture.ledgerKey
                )

            do!
                refused
                    $"An authenticated superuser with its current role set to {candidate} is refused"
                    impersonator

        use runtime =
            new Administration(
                PostgresFixture.runtimeConnectionString database,
                BuildIdentity.current.Version,
                database.MasterKey,
                PostgresFixture.ledgerKey
            )

        do! refused "A role without the operator append is refused" runtime

        let! restored = admin.Status token

        Expect.equal
            restored.InstallationId
            status.InstallationId
            "Restoring the admitted attributes permits status"
    }

[<Tests>]
let tests =
    testList
        "PostgreSQL administration"
        [
            testCaseAsync
                "storage reads use a repeatable snapshot and PostgreSQL rejects writes"
                (run (fun database ->
                    task {
                        let! sqlState =
                            task {
                                try
                                    return!
                                        DatabaseSession.read
                                            database.OwnerSource
                                            token
                                            (fun connection ->
                                                task {
                                                    let! settings =
                                                        DatabaseSession.rows
                                                            connection
                                                            "SHOW transaction_isolation"
                                                            [||]
                                                            token

                                                    Expect.equal
                                                        (DatabaseSession.value<string>
                                                            0
                                                            settings.Head)
                                                        "repeatable read"
                                                        "Reads retain their snapshot isolation"

                                                    let! _ =
                                                        DatabaseSession.execute
                                                            connection
                                                            "UPDATE claimgrind.installation SET installation_format = installation_format WHERE false"
                                                            [||]
                                                            token

                                                    return None
                                                })
                                with :? PostgresException as error ->
                                    return Some error.SqlState
                            }

                        Expect.equal
                            sqlState
                            (Some PostgresErrorCodes.ReadOnlySqlTransaction)
                            "PostgreSQL enforces the read boundary"
                    }))
            testCaseAsync
                "administration admission refuses elevated, owning, impersonating and non-operator logins"
                (run administrationAdmission)
            testCaseAsync
                "owner and Web refuse a libc database before accessing installation state"
                (run databaseProfile)
            testCaseAsync "concurrent initializers install one tuple" (run concurrentInitialization)
            testCaseAsync
                "baseline DDL and identity roll back together"
                (run initializationRollback)
            testCaseAsync
                "initialize refuses existing or invalid installations"
                (run (fun database ->
                    task {
                        for zone in [ "Etc/UTC"; "Europe/Riga"; "invalid/zone" ] do
                            do!
                                refused
                                    (fun () ->
                                        SchemaAdministration.initialize
                                            database.OwnerSource
                                            database.MasterKey
                                            PostgresFixture.ledgerKey
                                            zone
                                            (fun _ _ _ ->
                                                System.Threading.Tasks.Task.FromResult(()))
                                            token)
                                    "A nonempty schema is never adopted or changed"
                    }))
            testCaseAsync
                "clean verification reports head and requires the expected position"
                (run (fun database ->
                    task {
                        let! _, receipt = populated database
                        let! head = verify database

                        Expect.equal
                            (position head).Sequence
                            (CaseFixtures.sequence 5L)
                            "Bootstrap, two grants and two case operations each advance once"

                        let! expected = VerificationSupport.checkpoint database

                        Expect.equal
                            expected.Position
                            (position head)
                            "Checkpoint captures the verified current head"

                        let older =
                            InstallationCheckpoint.create
                                expected.InstallationId
                                receipt.Position
                                expected.ExpiredBefore
                            |> Option.get

                        let! prefix =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                (Some older)
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        Expect.equal
                            prefix
                            (VerificationResult.Verified(expected.Position, []))
                            "A valid older checkpoint prefix remains admissible"

                        let! _ =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                (Some expected)
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        let! wrong =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                (Some(
                                    InstallationCheckpoint.create
                                        expected.InstallationId
                                        { expected.Position with
                                            EntryHash = EntryHash.zero
                                        }
                                        expected.ExpiredBefore
                                    |> Option.get
                                ))
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        diverged VerificationFinding.ExpectedPosition wrong

                        let! future =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                (Some(
                                    InstallationCheckpoint.create
                                        expected.InstallationId
                                        { expected.Position with
                                            Sequence = CaseFixtures.sequence 999L
                                        }
                                        expected.ExpiredBefore
                                    |> Option.get
                                ))
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        diverged VerificationFinding.ExpectedPosition future
                    }))
            for name, change in
                [
                    "absent schema", "DROP SCHEMA claimgrind CASCADE"
                    "foreign schema",
                    "DROP SCHEMA claimgrind CASCADE; CREATE SCHEMA claimgrind; GRANT USAGE ON SCHEMA claimgrind TO claimgrind_runtime"
                    "missing baseline identity", "DELETE FROM claimgrind.baseline_identity"
                    "unknown baseline identity",
                    "UPDATE claimgrind.baseline_identity SET identifier='unknown'"
                    "missing installation", "DELETE FROM claimgrind.installation"
                    "unresolvable zone",
                    "UPDATE claimgrind.installation SET business_time_zone='Invalid/Zone'"
                    "wrong head", "UPDATE claimgrind.ledger_head SET sequence=1"
                    "schema owner", "ALTER SCHEMA claimgrind OWNER TO claimgrind_runtime"
                    "superuser", "ALTER ROLE claimgrind_runtime SUPERUSER"
                ] do
                testCaseAsync
                    ($"runtime admission refuses {name}")
                    (run (fun database ->
                        task {
                            if name = "schema owner" || name = "superuser" then
                                // Exercise unsafe roles through explicit cluster-operator setup.
                                use! bootstrap = database.SuperuserSource.OpenConnectionAsync()
                                let! _ = DatabaseSession.execute bootstrap change [||] token
                                ()
                            else
                                do! sql database change

                            do!
                                refused
                                    (fun () ->
                                        InstallationCheck.openRuntime
                                            database.RuntimeSource
                                            database.MasterKey
                                            token)
                                    $"{name} rejected"
                        }))
            testCase
                "runtime admission refuses remote connections without verified, channel-bound TLS"
                (fun () ->
                    for mode in
                        [
                            Npgsql.SslMode.Disable
                            Npgsql.SslMode.Require
                            Npgsql.SslMode.VerifyCA
                            Npgsql.SslMode.Prefer
                        ] do
                        let settings = Npgsql.NpgsqlConnectionStringBuilder()
                        settings.Host <- "remote.example"
                        settings.SslMode <- mode

                        Expect.throws
                            (fun () -> InstallationCheck.transport settings)
                            "Unverified remote TLS rejected"

                    // Verified TLS without channel binding, or with it only preferred, is refused too.
                    for binding in [ "Disable"; "Prefer" ] do
                        for clause in [ ""; $";Channel Binding={binding}" ] do
                            let unbound =
                                Npgsql.NpgsqlConnectionStringBuilder(
                                    $"Host=remote.example;SSL Mode=VerifyFull{clause}"
                                )

                            Expect.throws
                                (fun () -> InstallationCheck.transport unbound)
                                $"Unbound remote login rejected ({clause})"

                    let verified =
                        Npgsql.NpgsqlConnectionStringBuilder(
                            "Host=remote.example;SSL Mode=VerifyFull;Channel Binding=Require"
                        )

                    InstallationCheck.transport verified)
            testCase
                "a refused TLS handshake is unsafe transport, a lost connection is unavailable"
                (fun () ->
                    for cause, expected in
                        [
                            System.Security.Authentication.AuthenticationException() :> exn,
                            OperatorFault.UnsafeTransport
                            System.IO.IOException() :> exn, OperatorFault.Unavailable
                            System.TimeoutException() :> exn, OperatorFault.Unavailable
                        ] do
                        Expect.equal
                            (Administration.ClassifyFailure(
                                false,
                                CommitWatch(),
                                Npgsql.NpgsqlException("synthetic", cause)
                            ))
                            (AdministrationFailure.Fault expected)
                            $"{cause.GetType().Name} while connecting")
            testCaseAsync
                "post-erasure expectation rejects an actual pre-erasure backup restore"
                (run (fun database ->
                    task {
                        let! actor = erasureFixture database

                        do!
                            exec
                                database
                                [|
                                    "pg_dump"
                                    "-U"
                                    "postgres"
                                    "-d"
                                    "postgres"
                                    "-n"
                                    "claimgrind"
                                    "-f"
                                    "/tmp/before-erasure.sql"
                                |]

                        let! receipt = erased database.Fixture actor

                        let! expected = VerificationSupport.checkpoint database

                        Expect.equal
                            expected.Position
                            receipt.Position
                            "Checkpoint preserves the accepted root proof"

                        let! _ =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                (Some expected)
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        do! sql database "DROP SCHEMA claimgrind CASCADE"

                        do!
                            exec
                                database
                                [|
                                    "psql"
                                    "-U"
                                    "postgres"
                                    "-d"
                                    "postgres"
                                    "-v"
                                    "ON_ERROR_STOP=1"
                                    "-f"
                                    "/tmp/before-erasure.sql"
                                |]

                        let! _ = verify database

                        let! restored =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                (Some expected)
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        diverged VerificationFinding.ExpectedPosition restored
                    }))
            testCase "baseline is embedded with its exact source digest" (fun () ->
                let root = ClaimGrind.TestSupport.RepositoryRoot.find ()
                let bytes = IO.File.ReadAllBytes(IO.Path.Combine(root, "db/baseline.sql"))
                Expect.equal Baseline.digest (SHA256.HashData bytes) "Exact source bytes")
            testCase "only canonical IANA zones pass initialization" (fun () ->
                for zone in [ "US/Eastern"; "Europe/Riga "; "UTC"; "Eastern Standard Time" ] do
                    Expect.throws
                        (fun () -> Baseline.resolveZone zone |> ignore)
                        "Canonical IANA zone required")
            testCaseAsync
                "public administration opens one source and refuses foreign schemas untouched"
                (run (fun database ->
                    task {
                        use administration =
                            new Administration(
                                PostgresFixture.adminConnectionString database,
                                BuildIdentity.current.Version,
                                database.MasterKey,
                                PostgresFixture.ledgerKey
                            )

                        do!
                            refused
                                (fun () ->
                                    administration.Initialize(
                                        "Etc/UTC",
                                        initialOwner database,
                                        token
                                    ))
                                "Public initialization refuses an existing schema"

                        let! empty =
                            administration.Verify(None, None, System.DateTimeOffset.UtcNow, token)

                        Expect.equal
                            (position empty).Sequence
                            (CaseFixtures.sequence (0L))
                            "Public verifier reports genesis"

                        do!
                            sql
                                database
                                "DROP SCHEMA claimgrind CASCADE; CREATE SCHEMA claimgrind; CREATE TABLE claimgrind.foreign_marker(value int); INSERT INTO claimgrind.foreign_marker VALUES (17)"

                        let! skipFault =
                            task {
                                try
                                    let! _ =
                                        administration.InitializeIfMissing(
                                            "Etc/UTC",
                                            initialOwner database,
                                            token
                                        )

                                    return None
                                with :? OperatorFaultException as error ->
                                    return Some error.Fault
                            }

                        Expect.equal
                            skipFault
                            (Some OperatorFault.SchemaMismatch)
                            "Skip-existing refuses a foreign schema"

                        do!
                            refused
                                (fun () ->
                                    administration.Verify(
                                        None,
                                        None,
                                        System.DateTimeOffset.UtcNow,
                                        token
                                    ))
                                "Verify refuses foreign schema"

                        use! connection = database.OwnerSource.OpenConnectionAsync()

                        let! rows =
                            DatabaseSession.rows
                                connection
                                "SELECT value FROM claimgrind.foreign_marker"
                                [||]
                                token

                        Expect.equal
                            (DatabaseSession.value<int> 0 rows.Head)
                            17
                            "Foreign state was not changed"
                    }))
            testCaseAsync
                "retained erased reference key remains bound to ledger subject identity"
                (run (fun database ->
                    task {
                        let! actor = erasureFixture database
                        let! receipt = erased database.Fixture actor

                        let! expected = VerificationSupport.checkpoint database

                        Expect.equal
                            expected.Position
                            receipt.Position
                            "Checkpoint preserves the accepted root proof"

                        let! _ =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                (Some expected)
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        do!
                            sql
                                database
                                "UPDATE claimgrind.cases SET case_reference='forged-reference' WHERE snapshot IS NULL"

                        let! changed =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                (Some expected)
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        diverged VerificationFinding.CaseProjection changed
                    }))
            for inheritance in [ true; false ] do
                testCaseAsync
                    ($"runtime cannot inherit or assume schema ownership: inherit={inheritance}")
                    (run (fun database ->
                        task {
                            // Simulate a cluster operator granting the runtime schema ownership.
                            use! bootstrap = database.SuperuserSource.OpenConnectionAsync()

                            let! _ =
                                DatabaseSession.execute
                                    bootstrap
                                    "CREATE ROLE schema_owner; ALTER SCHEMA claimgrind OWNER TO schema_owner"
                                    [||]
                                    token

                            let grant =
                                if inheritance then
                                    "GRANT schema_owner TO claimgrind_runtime WITH INHERIT TRUE, SET TRUE"
                                else
                                    "GRANT schema_owner TO claimgrind_runtime WITH INHERIT FALSE, SET TRUE"

                            let! _ = DatabaseSession.execute bootstrap grant [||] token
                            use! connection = database.RuntimeSource.OpenConnectionAsync()

                            let! rows =
                                DatabaseSession.rows
                                    connection
                                    "SELECT n.nspowner=r.oid,pg_has_role(r.oid,n.nspowner,'USAGE'),pg_has_role(r.oid,n.nspowner,'SET') FROM pg_roles r CROSS JOIN pg_namespace n WHERE r.rolname=current_user AND n.nspname='claimgrind'"
                                    [||]
                                    token

                            Expect.isFalse
                                (DatabaseSession.value<bool> 0 rows.Head)
                                "Direct ownership alone does not reveal this people"

                            Expect.equal
                                (DatabaseSession.value<bool> 1 rows.Head)
                                inheritance
                                "Effective inherited ownership is measured"

                            Expect.isTrue
                                (DatabaseSession.value<bool> 2 rows.Head)
                                "Session can assume the owner role"

                            do!
                                refused
                                    (fun () ->
                                        InstallationCheck.openRuntime
                                            database.RuntimeSource
                                            database.MasterKey
                                            token)
                                    "Owner people is refused"
                        }))
        ]
