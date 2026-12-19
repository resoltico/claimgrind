module ClaimGrind.TestSupport.PostgresFixture

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain

open System
open System.IO
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open Npgsql
open DotNet.Testcontainers.Builders
open DotNet.Testcontainers.Configurations
open Testcontainers.PostgreSql
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.TestSupport.StoreFixtures


type private SetupStage =
    | ContainerReadiness
    | DatabaseRoles
    | SchemaInitialization
    | RuntimeAdmission

let private failureCategory (error: exn) =
    match error with
    | :? PostgresException -> "POSTGRES"
    | :? NpgsqlException as failure ->
        match failure.InnerException with
        | :? TimeoutException -> "NPGSQL_TIMEOUT"
        | :? Net.Sockets.SocketException -> "NPGSQL_SOCKET"
        | _ -> "NPGSQL"
    | :? TimeoutException -> "TIMEOUT"
    | :? OperationCanceledException -> "CANCELLATION"
    | :? Net.Sockets.SocketException -> "SOCKET"
    | :? IO.IOException -> "IO"
    | :? ArgumentException -> "ARGUMENT"
    | _ -> "OTHER"

let private owner =
    PrincipalKey.human "https://issuer.example/" "synthetic-owner"
    |> Result.defaultWith (string >> invalidOp)

/// One synthetic ledger signing key for every fixture in the test process.
let internal ledgerKeyPem =
    use key =
        System.Security.Cryptography.ECDsa.Create(
            System.Security.Cryptography.ECCurve.NamedCurves.nistP256
        )

    key.ExportPkcs8PrivateKeyPem()

let internal ledgerKey = LedgerSigningKey.admit ledgerKeyPem |> Option.get

/// Writes a private PEM file holding the shared synthetic ledger key.
let internal writeLedgerKeyFile path =
    use file =
        new FileStream(
            path,
            FileStreamOptions(
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            )
        )

    file.Write(System.Text.Encoding.ASCII.GetBytes ledgerKeyPem)

/// One private file holding the shared synthetic ledger key, removed when the test process exits.
let internal ledgerKeyFile =
    lazy
        (let directory = Directory.CreateTempSubdirectory "claimgrind-ledger-key-"
         let path = Path.Combine(directory.FullName, "ledger.key")
         writeLedgerKeyFile path

         AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
             File.Delete path
             directory.Delete())

         path)

[<NoEquality; NoComparison>]
type internal Database =
    {
        Container: PostgreSqlContainer
        /// Administration's login: what product administration code connects as.
        AdminSource: NpgsqlDataSource
        /// An owner-level attacker: a superuser session acting as the NOLOGIN schema owner.
        OwnerSource: NpgsqlDataSource
        SuperuserSource: NpgsqlDataSource
        RuntimeSource: NpgsqlDataSource
        /// Continuous verification's SELECT-only login.
        AuditorSource: NpgsqlDataSource
        MasterKey: MasterKey
        LedgerKey: LedgerSigningKey
        Cipher: InstallationCipher
        DataKeyFile: string
        Fixture: Fixture
        Installation: Installation
    }

let internal reserveCipherFor (database: Database) operations token =
    task {
        let allowance = InstallationCipher.operationAllowance * int64 operations

        match!
            EncryptionBudget.reserve
                database.RuntimeSource
                database.Cipher.Generation
                allowance
                token
        with
        | Ok true -> return database.Cipher.ForEncryption allowance
        | result -> return failwithf "Fixture encryption reservation was refused: %A" result
    }

let internal reserveCipher database token = reserveCipherFor database 1 token

let internal createWitness () =
    let image, arguments = PostgresBaseline.configuration ()

    Testcontainers.PostgreSql
        .PostgreSqlBuilder(image)
        .WithEnvironment("POSTGRES_INITDB_ARGS", arguments)
        .WithTmpfsMount("/var/lib/postgresql")
        .WithCommand("-c", "fsync=on")
        .WithLabel("claimgrind.test", "independent-disclosure-witness")
        .Build()

let internal witnessSchema () =
    IO.File.ReadAllText(IO.Path.Combine(RepositoryRoot.find (), "db", "witness.sql"))

let internal setupWitnessFrom schema (container: PostgreSqlContainer) token =
    task {
        do! container.StartAsync token
        let ownerPassword = Guid.NewGuid().ToString("N")
        let runtimePassword = Guid.NewGuid().ToString("N")
        let original = container.GetConnectionString()
        use source = NpgsqlDataSource.Create original
        use! connection = source.OpenConnectionAsync token

        let! _ =
            DatabaseSession.execute
                connection
                $"""CREATE ROLE claimgrind_witness_owner LOGIN PASSWORD '{ownerPassword}';
                    CREATE ROLE claimgrind_witness_runtime LOGIN NOINHERIT PASSWORD '{runtimePassword}';
                    GRANT EXECUTE ON FUNCTION pg_catalog.pg_control_system()
                        TO claimgrind_witness_owner, claimgrind_witness_runtime;
                    ALTER DATABASE postgres OWNER TO claimgrind_witness_owner;
                    REVOKE ALL ON DATABASE postgres FROM PUBLIC;
                    GRANT CONNECT ON DATABASE postgres TO claimgrind_witness_runtime;
                    SET ROLE claimgrind_witness_owner;"""
                [||]
                token

        let! _ = DatabaseSession.execute connection schema [||] token

        let connectionString role password =
            NpgsqlConnectionStringBuilder(original, Username = role, Password = password)
                .ConnectionString

        return
            connectionString "claimgrind_witness_runtime" runtimePassword,
            connectionString "claimgrind_witness_owner" ownerPassword
    }

let internal setupWitness container token =
    setupWitnessFrom (witnessSchema ()) container token

/// The witness schema with its date bound lifted, for tests that simulate business days the
/// witness's real clock cannot follow. WitnessAnchorTests checks the bound with the real schema.
let internal witnessSchemaForSimulatedDays () =
    let schema = witnessSchema ()

    let bound =
        """SELECT isfinite($1) AND $1 BETWEEN (clock_timestamp() AT TIME ZONE 'UTC')::date-1
                                  AND (clock_timestamp() AT TIME ZONE 'UTC')::date+1"""

    if not (schema.Contains bound) then
        invalidOp "The witness date bound changed; update the simulated-day witness schema."

    schema.Replace(bound, "SELECT isfinite($1)")

let internal setupWitnessForSimulatedDays container token =
    setupWitnessFrom (witnessSchemaForSimulatedDays ()) container token

let private withKeyBytes action =
    let bytes = RandomNumberGenerator.GetBytes MasterKey.Size

    try
        action bytes
    finally
        CryptographicOperations.ZeroMemory bytes

let internal newMasterKey () =
    withKeyBytes (MasterKey.admit >> Option.get)

let internal writeDataKeyFile path =
    withKeyBytes (fun bytes ->
        use file =
            new FileStream(
                path,
                FileStreamOptions(
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    UnixCreateMode = (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                )
            )

        file.Write bytes
        MasterKey.admit bytes |> Option.get)

let internal writeKeyFile path =
    use _key = writeDataKeyFile path
    ()

let private ownerRole = "claimgrind_owner"
let private adminRole = "claimgrind_admin"
let private adminPassword = "synthetic-admin-only"
let private runtimeRole = "claimgrind_runtime"
let private runtimePassword = "synthetic-only"
let private auditorRole = "claimgrind_auditor"
let private auditorPassword = "synthetic-auditor-only"

let private adminSettings (container: PostgreSqlContainer) =
    NpgsqlConnectionStringBuilder(
        container.GetConnectionString(),
        Username = adminRole,
        Password = adminPassword
    )

/// The schema owner cannot log in; owner-level tampering uses a superuser session in its role.
let internal ownerTamperConnection (container: PostgreSqlContainer) =
    NpgsqlConnectionStringBuilder(container.GetConnectionString(), Options = $"-c role={ownerRole}")
        .ConnectionString

let private runtimeSettings (container: PostgreSqlContainer) =
    NpgsqlConnectionStringBuilder(
        container.GetConnectionString(),
        Username = runtimeRole,
        Password = runtimePassword
    )

let private auditorSettings (container: PostgreSqlContainer) =
    NpgsqlConnectionStringBuilder(
        container.GetConnectionString(),
        Username = auditorRole,
        Password = auditorPassword
    )

let internal auditorConnection (container: PostgreSqlContainer) =
    (auditorSettings container).ConnectionString

let internal adminConnection (container: PostgreSqlContainer) =
    (adminSettings container).ConnectionString

let internal adminConnectionString (database: Database) = adminConnection database.Container

let internal runtimeConnection (container: PostgreSqlContainer) =
    (runtimeSettings container).ConnectionString

let internal runtimeConnectionString (database: Database) = runtimeConnection database.Container

let internal createRoles (superuser: NpgsqlDataSource) token =
    task {
        use! connection = superuser.OpenConnectionAsync(token)
        use identifiers = new NpgsqlCommandBuilder()
        let database = identifiers.QuoteIdentifier(connection.Database)

        let! _ =
            DatabaseSession.execute
                connection
                $"""
                CREATE ROLE {ownerRole} NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
                CREATE ROLE {adminRole} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD '{adminPassword}';
                CREATE ROLE {runtimeRole} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD '{runtimePassword}';
                CREATE ROLE {auditorRole} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD '{auditorPassword}';
                ALTER DATABASE {database} OWNER TO {ownerRole};
                REVOKE ALL ON DATABASE {database} FROM PUBLIC;
                GRANT CONNECT ON DATABASE {database} TO {runtimeRole}, {auditorRole};
                GRANT CONNECT, TEMPORARY ON DATABASE {database} TO {adminRole};
                REVOKE CREATE ON SCHEMA public FROM PUBLIC;
                GRANT EXECUTE ON FUNCTION pg_catalog.pg_control_system() TO {runtimeRole},{adminRole};
                """
                [||]
                token

        let provider =
            File.ReadAllText(Path.Combine(RepositoryRoot.find (), "db", "restore-provider.sql"))

        let! _ = DatabaseSession.execute connection provider [||] token
        return ()
    }

/// The provisioner's schema step, as deployment/postgres-roles.sh performs it: a superuser
/// session applies the exact baseline as the NOLOGIN owner and records its digest, in the
/// caller's transaction.
let internal applyBaselineAs (owner: string) connection token =
    task {
        let! _ = DatabaseSession.execute connection $"SET LOCAL ROLE {owner}" [||] token
        let! _ = DatabaseSession.execute connection Baseline.script [||] token

        let! _ =
            DatabaseSession.execute
                connection
                "INSERT INTO claimgrind.baseline_identity(identifier,script_sha256) VALUES ($1,$2)"
                [| box Baseline.identifier; box Baseline.digest |]
                token

        return ()
    }

let internal applyBaseline connection token =
    applyBaselineAs ownerRole connection token

let internal provisionSchema (superuser: NpgsqlDataSource) token =
    DatabaseSession.transaction
        superuser
        System.Data.IsolationLevel.ReadCommitted
        token
        (fun connection transaction ->
            task {
                do! applyBaseline connection token
                do! DatabaseSession.commit transaction token
            })

let private dataRoot = "/var/lib/postgresql"
let private seedMount = "/claimgrind-postgres-seed"

let private builder () =
    let image, initdbArguments = PostgresBaseline.configuration ()

    (new PostgreSqlBuilder(image))
        .WithEnvironment("POSTGRES_INITDB_ARGS", initdbArguments)
        .WithLabel("claimgrind.test", "ledger-store")
        .WithLabel("claimgrind.test-run", Guid.NewGuid().ToString("D"))
        .WithWaitStrategy(ClaimGrind.TestSupport.PostgresReadiness.strategy ())

let private fixtureContainer (configure: PostgreSqlBuilder -> PostgreSqlBuilder) =
    builder().WithTmpfsMount(dataRoot) |> configure |> _.Build()

let internal empty () = fixtureContainer (fun value -> value)

let private durable (builder: PostgreSqlBuilder) =
    builder.WithCommand("-c", "fsync=on", "-c", "synchronous_commit=on")

let internal emptyDurable () = fixtureContainer durable

let private createSeed () =
    task {
        let volume =
            VolumeBuilder()
                .WithName("claimgrind-postgres-seed-" + Guid.NewGuid().ToString("N"))
                .WithCleanUp(true)
                .Build()

        try
            do! volume.CreateAsync()
            use seed = builder().WithVolumeMount(volume.Name, dataRoot).Build()
            do! seed.StartAsync()
            do! seed.StopAsync()
            let! exitCode = seed.GetExitCodeAsync()

            if exitCode <> 0L then
                invalidOp "The fixture PostgreSQL seed did not shut down cleanly."

            return volume
        with error ->
            // The same Testcontainers session reaps the seed volume when the suite exits.
            // Remove it immediately if seeding fails.
            FixtureDisposal.afterFailure
                error
                [ fun () -> volume.DisposeAsync().AsTask().GetAwaiter().GetResult() ]

            return raise error
    }

let private seed = lazy (createSeed ())

let private seededFixture configure =
    task {
        let! volume = seed.Value

        return
            fixtureContainer (fun builder ->
                builder
                    .WithVolumeMount(volume.Name, seedMount, AccessMode.ReadOnly)
                    .WithEntrypoint(
                        "/bin/sh",
                        "-ec",
                        """
                        root=$1
                        seed=$2
                        shift 2
                        case "${PGDATA:?}" in
                            "$root"/*) source="$seed/${PGDATA#"$root"/}" ;;
                            *) echo 'Unexpected fixture PostgreSQL data directory.' >&2; exit 1 ;;
                        esac
                        test -s "$source/PG_VERSION"
                        test ! -e "$source/postmaster.pid"
                        mkdir -p "$PGDATA"
                        cp -a "$source/." "$PGDATA/"
                        exec /usr/local/bin/docker-entrypoint.sh "$@"
                        """,
                        "claimgrind-seed-copy",
                        dataRoot,
                        seedMount
                    )
                |> configure)
    }

let private disposalSteps (container: PostgreSqlContainer) (sources: NpgsqlDataSource list) =
    [
        for source in sources do
            (fun () -> source.Dispose())

        (fun () -> container.DisposeAsync().AsTask().GetAwaiter().GetResult())
    ]

[<NoEquality; NoComparison>]
type private AdmittedConnections =
    {
        Owner: NpgsqlDataSource
        Admin: NpgsqlDataSource
        Superuser: NpgsqlDataSource
        Runtime: NpgsqlDataSource
        Auditor: NpgsqlDataSource
    }

let private admittedDatabase
    (container: PostgreSqlContainer)
    sources
    (connections: AdmittedConnections)
    (installation: Installation)
    owner
    cipher
    masterKey
    keyFile
    keyDisposal
    =
    let ownerSource = connections.Owner
    let runtime = connections.Runtime

    let dispose () =
        disposalSteps container sources @ keyDisposal
        |> ClaimGrind.TestSupport.FixtureDisposal.finish

    let fixture =
        {
            Store =
                LedgerStore(runtime, installation, cipher, ledgerKey, Transactions.timeouts)
                :> IStore
            OperatorStore =
                LedgerStore(
                    connections.Admin,
                    installation,
                    cipher,
                    ledgerKey,
                    Transactions.timeouts
                )
                :> IStore
            OperationIds = OperationIds.Scope()
            InstallationId = installation.InstallationId
            Owner = owner
            Calendar =
                ClaimGrind.Application.Storage.BusinessCalendar.resolve
                    installation.BusinessTimeZone
            Dispose = dispose
        }

    {
        Container = container
        AdminSource = connections.Admin
        OwnerSource = ownerSource
        SuperuserSource = connections.Superuser
        RuntimeSource = runtime
        AuditorSource = connections.Auditor
        MasterKey = masterKey
        LedgerKey = ledgerKey
        Cipher = cipher
        DataKeyFile = keyFile
        Fixture = fixture
        Installation = installation
    }

let private createInZone seeded configure owner timeZone poolCapacity bootstrapOwner =
    task {
        let! container =
            if seeded && TestcontainersSettings.ResourceReaperEnabled then
                seededFixture configure
            else
                Task.FromResult(fixtureContainer configure)

        let mutable sources: NpgsqlDataSource list = []
        let mutable keyDisposal: (unit -> unit) list = []
        let mutable stage = SetupStage.ContainerReadiness
        let mutable ownedId = "CREATED_EVENT_NOT_OBSERVED"
        container.Created.AddHandler(EventHandler(fun _ _ -> ownedId <- container.Id))

        try
            do! container.StartAsync()
            stage <- SetupStage.DatabaseRoles
            let superuser = NpgsqlDataSource.Create(container.GetConnectionString())
            sources <- [ superuser ]
            do! createRoles superuser CancellationToken.None
            do! provisionSchema superuser CancellationToken.None

            let ownerSource = NpgsqlDataSource.Create(ownerTamperConnection container)
            sources <- ownerSource :: sources
            let adminSource = NpgsqlDataSource.Create(adminConnection container)
            sources <- adminSource :: sources

            stage <- SetupStage.SchemaInitialization

            let owned = Directory.CreateTempSubdirectory "claimgrind-data-key-"
            let keyFile = Path.Combine(owned.FullName, "data.key")

            keyDisposal <- [ (fun () -> File.Delete keyFile); (fun () -> owned.Delete()) ]

            let masterKey = writeDataKeyFile keyFile
            keyDisposal <- (fun () -> (masterKey :> IDisposable).Dispose()) :: keyDisposal

            let! installationId =
                task {
                    if not bootstrapOwner then
                        return!
                            SchemaAdministration.initialize
                                adminSource
                                masterKey
                                ledgerKey
                                timeZone
                                (fun _ _ _ -> Task.FromResult(()))
                                CancellationToken.None
                    else
                        use setup =
                            new Administration(
                                adminConnection container,
                                "test",
                                masterKey,
                                ledgerKey
                            )

                        let initial =
                            {
                                Principal = owner
                                Profile = DomainInputs.ownerProfile
                                Roles = ClaimGrind.Domain.Tasks.Registry.initialOwnerRoles
                            }

                        let! installation =
                            setup.Initialize(timeZone, initial, CancellationToken.None)

                        return installation.InstallationId
                }

            stage <- SetupStage.RuntimeAdmission
            let settings = runtimeSettings container
            poolCapacity |> Option.iter (fun capacity -> settings.MaxPoolSize <- capacity)
            let runtime = NpgsqlDataSource.Create(settings.ConnectionString)
            sources <- runtime :: sources
            let auditor = NpgsqlDataSource.Create((auditorSettings container).ConnectionString)
            sources <- auditor :: sources

            let! admitted, cipher =
                if bootstrapOwner then
                    InstallationCheck.openRuntime runtime masterKey CancellationToken.None
                else
                    // Schema-only tests provision the first owner themselves. They exercise storage
                    // directly, because real runtime admission requires sequence-one evidence.
                    DatabaseSession.read runtime CancellationToken.None (fun connection ->
                        task {
                            let! installation = Baseline.require connection CancellationToken.None

                            let! cipher =
                                Baseline.loadCipher
                                    connection
                                    installation.InstallationId
                                    masterKey
                                    CancellationToken.None

                            return installation, cipher
                        })

            keyDisposal <- (fun () -> (cipher :> IDisposable).Dispose()) :: keyDisposal

            if admitted.InstallationId <> installationId then
                invalidOp "InstallationCheck changed identity."

            return
                admittedDatabase
                    container
                    sources
                    {
                        Owner = ownerSource
                        Admin = adminSource
                        Superuser = superuser
                        Runtime = runtime
                        Auditor = auditor
                    }
                    admitted
                    owner
                    cipher
                    masterKey
                    keyFile
                    keyDisposal
        with error ->
            // A broken diagnostic sink must not bypass owned cleanup or replace setup failure.
            try
                printfn
                    "Owned PostgreSQL setup failed: container=%s stage=%A category=%s"
                    ownedId
                    stage
                    (failureCategory error)
            with
            | :? IO.IOException
            | :? ObjectDisposedException -> ()

            disposalSteps container sources @ keyDisposal
            |> ClaimGrind.TestSupport.FixtureDisposal.afterFailure error

            return Unchecked.defaultof<Database>
    }

let private defaults builder = builder

let internal createFor principal =
    createInZone true defaults principal "Etc/UTC" None false

let internal createWithZone timeZone =
    createInZone true defaults owner timeZone None false

let internal createForPool principal capacity =
    createInZone true defaults principal "Etc/UTC" (Some capacity) false

let internal create () = createFor owner

let internal createDurableWithZone timeZone =
    createInZone false durable owner timeZone None false

let internal createDurable () = createDurableWithZone "Etc/UTC"

let internal createDurableWithOwner () =
    createInZone false durable owner "Etc/UTC" None true

let internal createWithOwner () =
    createInZone true defaults owner "Etc/UTC" None true

let internal createForWithStatementCounts principal =
    let configure (builder: PostgreSqlBuilder) =
        builder.WithCommand("-c", "shared_preload_libraries=pg_stat_statements")

    createInZone false configure principal "Etc/UTC" None false

let internal createWithStatementCounts () = createForWithStatementCounts owner

/// The two additional ports belong to independent, promoted physical restores inside the
/// owned fixture. The primary archives to an atomic, test-only sibling of its data directory.
let internal createArchived () =
    let configure (builder: PostgreSqlBuilder) =
        builder
            .WithPortBinding(5433, true)
            .WithPortBinding(5434, true)
            .WithPortBinding(5435, true)
            .WithPortBinding(5436, true)
            .WithCommand(
                "-c",
                "wal_level=replica",
                "-c",
                "fsync=on",
                "-c",
                "full_page_writes=on",
                "-c",
                "synchronous_commit=on",
                "-c",
                "archive_mode=on",
                "-c",
                "archive_command=mkdir -p /var/lib/postgresql/attachment-wal && cp %p /var/lib/postgresql/attachment-wal/%f.tmp && mv /var/lib/postgresql/attachment-wal/%f.tmp /var/lib/postgresql/attachment-wal/%f"
            )

    createInZone false configure owner "Etc/UTC" None false

let internal fixture () =
    task { let! database = create () in return database.Fixture }
