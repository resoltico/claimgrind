module ClaimGrind.IntegrationTests.AttachmentPhysicalRecoveryTests

open System
open System.Diagnostics
open System.Threading.Tasks
open Expecto
open ClaimGrind.Server.Composition
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

module Attachments = AttachmentPostgresTests

let private storageDirectory = "/var/lib/postgresql"

let private runPostgres (database: PostgresFixture.Database) (arguments: string list) =
    task {
        let! result =
            database.Container.ExecAsync(
                List.toArray ("runuser" :: "-u" :: "postgres" :: "--" :: arguments),
                token
            )

        if result.ExitCode <> Nullable 0L then
            failtestf
                "Physical recovery fixture command %s failed (%O): %s"
                arguments.Head
                result.ExitCode
                result.Stderr
    }

let private takeBase database =
    runPostgres
        database
        [
            "pg_basebackup"
            "-h"
            "/var/run/postgresql"
            "-U"
            "postgres"
            "-D"
            storageDirectory + "/attachment-base"
            "-X"
            "stream"
            "--checkpoint=fast"
        ]

let private archivePoint (database: PostgresFixture.Database) label =
    task {
        // WAL archive orchestration belongs to the cluster operator in this fixture.
        use! sql = database.SuperuserSource.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                sql
                "SELECT pg_walfile_name(pg_create_restore_point($1))"
                [| box label |]
                token

        let wal = List.exactlyOne rows |> DatabaseSession.value<string> 0
        let! _ = DatabaseSession.rows sql "SELECT pg_switch_wal()" [||] token

        do!
            runPostgres
                database
                [
                    "sh"
                    "-ceu"
                    """
                for seconds in $(seq 1 45); do
                  if test -f "/var/lib/postgresql/attachment-wal/$1"; then exit 0; fi
                  sleep 1
                done
                exit 1
                """
                    "--"
                    wal
                ]
    }

let private promote database point port =
    runPostgres
        database
        [
            "sh"
            "-ceu"
            """
        data="/var/lib/postgresql/attachment-restore-$2"
        cp -a /var/lib/postgresql/attachment-base "$data"
        touch "$data/recovery.signal"
        printf '%s\n' \
          "port = $2" \
          "listen_addresses = '*'" \
          "hot_standby = on" \
          "archive_mode = off" \
          "restore_command = 'cp /var/lib/postgresql/attachment-wal/%f %p'" \
          "recovery_target_name = '$1'" \
          "recovery_target_action = 'promote'" >> "$data/postgresql.auto.conf"
        pg_ctl -w -t 45 -D "$data" -l "$data/recovery.log" start
        for seconds in $(seq 1 45); do
          if [ "$(psql -X -At -p "$2" -d postgres -c 'SELECT NOT pg_is_in_recovery()' 2>/dev/null || true)" = t ]; then
            exit 0
          fi
          sleep 1
        done
        tail -n 30 "$data/recovery.log" >&2
        exit 1
        """
            "--"
            point
            string port
        ]

let private endpoint (database: PostgresFixture.Database) (port: int) (connectionString: string) =
    NpgsqlConnectionStringBuilder(
        connectionString,
        Port = int (database.Container.GetMappedPublicPort port)
    )
        .ConnectionString

let private restoreCases (database: PostgresFixture.Database) port expected newer =
    task {
        use administrative =
            NpgsqlDataSource.Create(
                endpoint database port (PostgresFixture.adminConnectionString database)
            )

        use runtime =
            NpgsqlDataSource.Create(
                endpoint database port (PostgresFixture.runtimeConnectionString database)
            )

        let modeId = Guid.Parse "10000000-0000-4000-8000-000000000177"

        let! maintenance =
            MaintenanceChanges.change
                administrative
                database.MasterKey
                (MaintenanceChange.Acquire(0L, modeId))
                token

        Expect.isTrue
            maintenance.State.Active
            "Recovered clusters stay in maintenance during admission"

        let handle = MaintenanceHandle.create 1L modeId |> Option.get

        match newer with
        | Some later ->
            let! refused =
                RestoreAdmission.admit administrative database.MasterKey later handle token

            match refused with
            | Error failure ->
                Expect.equal
                    failure.Finding
                    VerificationFinding.ExpectedPosition
                    "The earlier physical restore cannot cross the later trusted checkpoint"
            | Ok _ ->
                failtest "The earlier restore admitted a checkpoint containing a later erasure"
        | None -> ()

        let! admitted =
            RestoreAdmission.admit administrative database.MasterKey expected handle token

        Expect.isOk
            admitted
            "The isolated promoted cluster admits its independent matching checkpoint"

        let! verified =
            Verification.verify
                administrative
                database.MasterKey
                (Some expected)
                None
                System.DateTimeOffset.UtcNow
                token

        Expect.equal
            (position verified)
            expected.Position
            "Recovered history and authoritative bytes verify against the external checkpoint"

        let fixture =
            { database.Fixture with
                Store =
                    LedgerStore(
                        runtime,
                        database.Installation,
                        database.Cipher,
                        PostgresFixture.ledgerKey,
                        Transactions.timeouts
                    )
                    :> IStore
            }

        let actor = core fixture fixture.Owner
        let! original = Attachments.status actor (id fixture 21)
        let reattached = Attachments.attachmentGuid fixture 23
        let! current = Attachments.download actor reattached

        match newer with
        | Some _ ->
            Expect.equal
                original
                AttachmentDisclosure.Withheld
                "The withdrawn ID stays withheld after WAL recovery"

            match current with
            | Outcome.Succeeded content ->
                Expect.sequenceEqual
                    ((VerifiedAttachment.bytes content.Bytes).ToArray())
                    Attachments.bytes
                    "The reattached file still has the exact committed bytes"
            | other -> failtestf "Expected restored attachment bytes: %A" other
        | None ->
            Expect.equal
                original
                AttachmentDisclosure.Erased
                "The later restore keeps structural acceptance with erased disclosure"

            match current with
            | Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable) -> ()
            | other -> failtestf "The later restore discloses an erased attachment: %A" other

            use! sql = administrative.OpenConnectionAsync()

            let! rows =
                DatabaseSession.rows
                    sql
                    """
                    SELECT (SELECT count(*) FROM claimgrind.attachment_blobs WHERE payload IS NOT NULL OR digest IS NOT NULL OR length IS NOT NULL),
                           (SELECT count(*) FROM claimgrind.attachment_references WHERE blob_id IS NOT NULL),
                           (SELECT count(*) FROM claimgrind.case_attachments)
                    """
                    [||]
                    token

            let row = List.exactlyOne rows

            for index in [ 0; 1; 2 ] do
                Expect.equal
                    (DatabaseSession.value<int64> index row)
                    0L
                    "The later physical recovery has no live attachment descriptor, payload or projection"
    }

let private qualify database =
    task {
        do! takeBase database
        let! actor = Attachments.setup database
        let fixture = database.Fixture
        let original = Attachments.attachmentGuid fixture 21

        let! added =
            Attachments.upload
                actor
                (Attachments.add fixture 21 "pre-erasure.txt")
                Attachments.bytes

        accepted added |> ignore

        let! withdrawn =
            ApprovedService.executeSubmission actor (Attachments.withdraw fixture 22 original) token

        accepted withdrawn |> ignore

        let! reattached =
            Attachments.upload actor (Attachments.add fixture 23 "reattached.txt") Attachments.bytes

        accepted reattached |> ignore

        let! before = checkpoint database
        do! archivePoint database "attachment_before_erasure"

        let! erased =
            ApprovedService.executeSubmission actor (Attachments.erase fixture 24) token

        accepted erased |> ignore

        let! after = checkpoint database
        do! archivePoint database "attachment_after_erasure"

        do! promote database "attachment_before_erasure" 5433
        do! promote database "attachment_after_erasure" 5434

        // A failed restore check prints the exception, the recovered servers' own logs and the
        // container's out-of-memory kill count, which counts a killed backend as well as pid 1.
        let restore port expected newer =
            task {
                try
                    do! restoreCases database port expected newer
                with error ->
                    eprintfn "Physical recovery restore on port %d failed: %O" port error

                    // The logs only help explain the failure, so failing to read them never replaces it.
                    try
                        let! logs =
                            database.Container.ExecAsync(
                                [|
                                    "sh"
                                    "-c"
                                    "for d in /var/lib/postgresql/attachment-restore-*; do echo \"== $d\"; tail -n 40 \"$d/recovery.log\"; done; echo \"== cgroup memory.events\"; cat /sys/fs/cgroup/memory.events 2>&1"
                                |],
                                token
                            )

                        eprintfn "%s" logs.Stdout
                    with unread ->
                        eprintfn "The recovery logs could not be read: %s" unread.Message

                    return raise error
            }

        do! restore 5433 before (Some after)
        do! restore 5434 after None
    }

[<Tests>]
let tests =
    testCaseAsync
        "PostgreSQL attachment physical base backup and WAL recovery before and after erasure"
        (async {
            let! database = PostgresFixture.createArchived () |> Async.AwaitTask

            try
                do! qualify database |> Async.AwaitTask
            finally
                database.Fixture.Dispose()
        })

let private history (database: PostgresFixture.Database) port (primary: WitnessPrimary) =
    task {
        let filename = primary.Timeline + ".history"

        let! result =
            database.Container.ExecAsync(
                [|
                    "runuser"
                    "-u"
                    "postgres"
                    "--"
                    "cat"
                    $"/var/lib/postgresql/attachment-restore-{port}/pg_wal/{filename}"
                |],
                token
            )

        Expect.equal result.ExitCode (Nullable 0L) "Read the actual promotion history"
        return Some(filename, result.Stdout)
    }

let private loseCommit label (connectionString: string) number operation =
    task {
        let settings = NpgsqlConnectionStringBuilder connectionString

        use proxy =
            new CommitProxy.Proxy(
                nonNull settings.Host,
                settings.Port,
                CommitProxy.Drop.AfterCommit,
                commitNumber = number,
                allowReconnect = true
            )

        settings.Host <- "127.0.0.1"
        settings.Port <- proxy.Port
        settings.SslMode <- SslMode.Disable
        settings.GssEncryptionMode <- GssEncryptionMode.Disable
        use source = NpgsqlDataSource.Create(settings.ConnectionString)
        let mutable unknown = false

        try
            let! _ = operation source
            ()
        with :? AdministrationOutcomeUnknownException ->
            unknown <- true

        Expect.isTrue proxy.Intercepted.IsCompleted ("Dropped a real acknowledgement for " + label)
        Expect.isTrue unknown ("Reported an uncertain outcome for " + label)
    }

let private terminateAtCommit
    label
    (connectionString: string)
    number
    (start: string -> ProcessStartInfo)
    =
    task {
        let settings = NpgsqlConnectionStringBuilder connectionString

        use proxy =
            new CommitProxy.Proxy(
                nonNull settings.Host,
                settings.Port,
                CommitProxy.Drop.HoldAfterCommit,
                commitNumber = number,
                allowReconnect = true
            )

        settings.Host <- "127.0.0.1"
        settings.Port <- proxy.Port
        settings.SslMode <- SslMode.Disable
        settings.GssEncryptionMode <- GssEncryptionMode.Disable
        let config = start settings.ConnectionString
        use child = Process.Start config |> nonNull
        let output = child.StandardOutput.ReadToEndAsync()
        let errors = child.StandardError.ReadToEndAsync()

        try
            let exited = child.WaitForExitAsync()

            let! completed =
                Task.WhenAny(proxy.Intercepted, exited).WaitAsync(TimeSpan.FromSeconds 30.)

            if not (Object.ReferenceEquals(completed, proxy.Intercepted)) then
                let! stdout = output
                let! stderr = errors

                failtestf
                    "%s exited before its committed reply could be held (%d): %s %s"
                    label
                    child.ExitCode
                    stdout
                    stderr

            Expect.isFalse child.HasExited ("The real owner process is still waiting for " + label)
            child.Kill(true)
            do! exited.WaitAsync(TimeSpan.FromSeconds 10.)
            Expect.notEqual child.ExitCode 0 ("Forced process exit at " + label)
        finally
            if not child.HasExited then
                child.Kill(true)
    }

let private ownerSql (witnessDatabase: Testcontainers.PostgreSql.PostgreSqlContainer) statement =
    witnessDatabase.ExecAsync(
        [|
            "psql"
            "-XwqAt"
            "-U"
            "postgres"
            "-d"
            "postgres"
            "-v"
            "ON_ERROR_STOP=1"
            "-c"
            "SET ROLE claimgrind_witness_owner; SET synchronous_commit=local; " + statement
        |],
        token
    )

let private witnessSuperuserSql
    (witnessDatabase: Testcontainers.PostgreSql.PostgreSqlContainer)
    statement
    =
    task {
        use source = NpgsqlDataSource.Create(witnessDatabase.GetConnectionString())
        use! connection = source.OpenConnectionAsync token
        return! DatabaseSession.execute connection statement [||] token
    }

let private recordGap witnessDatabase (installation: Guid) (transition: Guid) reason =
    ownerSql
        witnessDatabase
        $"SELECT claimgrind_witness.record_gap('{installation:D}','{transition:D}','{reason}');"

let private supersedeTarget
    witnessDatabase
    (installation: Guid)
    (expected: Guid)
    (replacement: Guid)
    =
    ownerSql
        witnessDatabase
        $"SELECT claimgrind_witness.supersede_lost_target('{installation:D}','{expected:D}','{replacement:D}');"

let private probeGapAndProcessKills
    (database: PostgresFixture.Database)
    (witnessDatabase: Testcontainers.PostgreSql.PostgreSqlContainer)
    (witness: RecoveryWitness)
    witnessOwner
    witnessConnection
    (witnessRuntimeConnection: string)
    (trusted: InstallationCheckpoint)
    (previous: WitnessPrimary)
    (early: NpgsqlDataSource)
    (late: NpgsqlDataSource)
    (lastAuthorizedDay: DateOnly)
    handle
    =
    task {
        let directory = PrivateTestPaths.newPrivateDirectory "claimgrind-restore-process-"
        let mutable passed = false

        try
            let transition = Guid.NewGuid()
            let installation = trusted.InstallationId

            let main port =
                endpoint database port (PostgresFixture.adminConnectionString database)

            let privateText = AdministrationProcess.privateText directory
            let approvedCutoff = trusted.ExpiredBefore.Value.AddMinutes(1.)

            let withCutoff position cutoff =
                InstallationCheckpoint.create installation position (Some cutoff) |> Option.get

            let strongerCheckpoint = withCutoff trusted.Position approvedCutoff

            let checkpoint =
                privateText
                    "checkpoint.json"
                    (Text.Encoding.UTF8.GetString(
                        ClaimGrind.RecordFormat.CheckpointRecord.encode strongerCheckpoint
                    ))

            let witnessFile = privateText "witness.connection" witnessConnection
            let registerFile = privateText "register.connection" (main 5433)

            let configuration =
                typeof<ClaimGrind.Server.Administration.DatabaseSuccess>
                    .Assembly.GetCustomAttributes(
                        typeof<Reflection.AssemblyConfigurationAttribute>,
                        false
                    )
                |> Array.exactlyOne
                |> unbox<Reflection.AssemblyConfigurationAttribute>
                |> _.Configuration

            let! binary =
                AdministrationProcess.publishConfiguration
                    configuration
                    (IO.Path.Combine(directory, "published"))

            // Separate native process for the documented SQL fence. The connection
            // and all operation inputs use private files or the owned process environment.
            let script =
                [
                    sprintf "#r @\"%s\"" typeof<NpgsqlConnection>.Assembly.Location
                    sprintf
                        "#r @\"%s\""
                        typeof<Microsoft.Extensions.Logging.ILogger>.Assembly.Location
                    "open System"
                    "open System.IO"
                    "open Npgsql"
                    "let fence () ="
                    "    use connection = new NpgsqlConnection(File.ReadAllText(Environment.GetEnvironmentVariable \"CLAIMGRIND_TEST_CONNECTION\"))"
                    "    connection.Open()"
                    "    use transaction = connection.BeginTransaction()"
                    "    use command = new NpgsqlCommand(\"SELECT claimgrind_witness.fence($1,$2,$3)\", connection, transaction)"
                    "    for name in [ \"CLAIMGRIND_TEST_INSTALLATION\"; \"CLAIMGRIND_TEST_GENERATION\"; \"CLAIMGRIND_TEST_TRANSITION\" ] do"
                    "        command.Parameters.Add(NpgsqlParameter(Value = Guid.Parse(Environment.GetEnvironmentVariable name))) |> ignore"
                    "    if not (unbox<bool>(command.ExecuteScalar())) then failwith \"Fence refused\""
                    "    transaction.Commit()"
                    "fence ()"
                ]
                |> String.concat "\n"
                |> privateText "fence.fsx"

            do!
                terminateAtCommit "external fence" witnessConnection 1 (fun proxied ->
                    let config =
                        AdministrationProcess.start [ "fsi"; "--nologo"; "--exec"; script ]

                    config.Environment["CLAIMGRIND_TEST_CONNECTION"] <-
                        privateText "proxy-witness.connection" proxied

                    config.Environment["CLAIMGRIND_TEST_INSTALLATION"] <-
                        installation.ToString("D")

                    config.Environment["CLAIMGRIND_TEST_GENERATION"] <-
                        previous.Generation.ToString("D")

                    config.Environment["CLAIMGRIND_TEST_TRANSITION"] <- transition.ToString("D")
                    config)

            let! fenced =
                WitnessRestore.fence witnessOwner previous.SystemId installation transition token

            Expect.isSome fenced "A fresh connection finds the original fence after process kill"

            let! malformed = recordGap witnessDatabase installation transition "NOT_A_GAP_REASON"

            Expect.notEqual
                malformed.ExitCode
                (Nullable 0L)
                "The owner command refuses an unknown gap reason"

            Expect.stringContains
                malformed.Stderr
                "violates check constraint"
                "The bounded reason check rejects the decision"

            let mutable beforeGapRefused = false

            try
                let! _ =
                    RestoreAdmission.admitWitnessed
                        early
                        database.MasterKey
                        trusted
                        handle
                        witnessOwner
                        transition
                        None
                        token

                ()
            with :? OperatorFaultException as error when
                error.Fault = OperatorFault.StaleRecoveryPreparation ->
                beforeGapRefused <- true

            Expect.isTrue
                beforeGapRefused
                "An earlier target cannot reopen before the explicit gap record"

            let! gap = recordGap witnessDatabase installation transition "WAL_UNAVAILABLE"

            Expect.equal
                gap.ExitCode
                (Nullable 0L)
                "The documented witness-owner command records a typed gap"

            Expect.equal (gap.Stdout.Trim()) "t" "The fence acknowledges the decision"

            let! replacement =
                recordGap witnessDatabase installation transition "DISCONTINUOUS_HISTORY"

            Expect.equal
                (replacement.Stdout.Trim())
                "f"
                "A different reason cannot replace this transition's decision"

            let details: MaintenanceHandle = handle

            let generation =
                details.Generation.ToString(Globalization.CultureInfo.InvariantCulture)

            let pauseId = details.PauseId.ToString("D")

            let arguments =
                [
                    "admit-restored-installation"
                    "--checkpoint"
                    checkpoint
                    "--pause-generation"
                    generation
                    "--pause-id"
                    pauseId
                ]

            let start register witness arguments =
                let config = AdministrationProcess.start (binary :: arguments)
                config.Environment["CLAIMGRIND_ADMIN_CONNECTION_FILE"] <- register
                config.Environment["CLAIMGRIND_DATA_KEY_FILE"] <- database.DataKeyFile
                config.Environment["CLAIMGRIND_WITNESS_ADMIN_CONNECTION_FILE"] <- witness
                config.Environment["CLAIMGRIND_RESTORE_TRANSITION"] <- transition.ToString("D")
                config

            let proxyRegister label arguments =
                terminateAtCommit label (main 5433) 1 (fun proxied ->
                    start (privateText "proxy-register.connection" proxied) witnessFile arguments)

            let proxyWitness label commit arguments =
                terminateAtCommit label witnessConnection commit (fun proxied ->
                    start registerFile (privateText "proxy-witness.connection" proxied) arguments)

            do! proxyRegister "restore target identity reservation" arguments
            do! proxyWitness "witness decision seal" 1 arguments

            let! sealedFence =
                WitnessRestore.fence witnessOwner previous.SystemId installation transition token

            Expect.isSome
                sealedFence.Value.SealedEvidence
                "The decision survives an owner process kill before local preparation"

            let! repeatGap = recordGap witnessDatabase installation transition "WAL_UNAVAILABLE"

            Expect.equal
                (repeatGap.Stdout.Trim())
                "t"
                "An exact observation of the recorded reason still works after sealing"

            do! proxyRegister "local preparation" arguments

            let! prepared =
                DatabaseSession.read early token (fun connection ->
                    WitnessPrimary.read connection token)

            Expect.equal prepared.Generation transition "A fresh read finds the prepared transition"
            let! active = witness.IsActive(prepared, token)
            Expect.isFalse active "Killed local preparation alone cannot admit the target"

            do! proxyWitness "witness binding" 1 arguments

            let! bound =
                WitnessRestore.fence witnessOwner prepared.SystemId installation transition token

            Expect.isSome
                bound.Value.Preparation
                "A fresh connection finds the exact witness binding"

            let! active = witness.IsActive(prepared, token)
            Expect.isFalse active "Killed binding alone cannot admit the target"

            do! proxyWitness "witness activation" 2 arguments
            let! active = witness.IsActive(prepared, token)

            Expect.isTrue
                active
                "A fresh connection observes the committed activation after process kill"

            // The accepted loss stays visible: every passing verification against the witness
            // reports the gap activation as a notice.
            let! verified =
                Verification.verify
                    early
                    database.MasterKey
                    None
                    (Some witness.Source)
                    DateTimeOffset.UtcNow
                    token

            match verified with
            | VerificationResult.Verified(_, [ VerificationNotice.HistoryGapAccepted gap ]) ->
                Expect.equal gap.Activation transition "The notice names the gap activation"

                Expect.equal
                    gap.Reason
                    RestoreGapReason.WalUnavailable
                    "The notice names the reason"

                // The restored trail keeps the replaced generation checked up to its head; only
                // positions past it are waived.
                let! restoredHead =
                    DatabaseSession.read early token (fun connection ->
                        DisclosureStorage.head connection token)

                use inspector = NpgsqlDataSource.Create(witnessDatabase.GetConnectionString())

                let! counts =
                    DatabaseSession.read inspector token (fun connection ->
                        DatabaseSession.rows
                            connection
                            """SELECT count(*) FILTER (WHERE d.id<=$3),count(*) FILTER (WHERE d.id>$3)
                               FROM claimgrind_witness.disclosures d
                               JOIN claimgrind_witness.activations a
                                 ON a.installation=d.installation AND d.trail_generation=a.prior_trail_generation
                               WHERE a.installation=$1 AND a.generation=$2"""
                            [| box installation; box transition; box restoredHead.Id |]
                            token)

                Expect.isGreaterThan
                    (DatabaseSession.value<int64> 0 counts.Head)
                    0L
                    "The restored trail holds positions the witness acknowledged"

                Expect.equal
                    gap.WaivedDisclosures
                    (DatabaseSession.value<int64> 1 counts.Head)
                    "The notice counts the positions past the restored trail"
            | other -> failtestf "A gap restore verifies with its notice: %A" other

            let! earlyAttempts =
                DatabaseSession.read early token (fun connection ->
                    DatabaseSession.rows
                        connection
                        "SELECT count(*) FROM claimgrind.digest_runs"
                        [||]
                        token)

            Expect.equal
                (DatabaseSession.value<int64> 0 earlyAttempts.Head)
                0L
                "The WAL gap excludes the old register's digest attempts"

            for date in [ lastAuthorizedDay.AddDays(-1); lastAuthorizedDay ] do
                let! dispatchOpen = witness.DispatchOpen(prepared, date, token)

                Expect.isFalse
                    dispatchOpen
                    "The independent suppression fence covers an old reached occurrence after a WAL gap"

            let! nextOpen = witness.DispatchOpen(prepared, lastAuthorizedDay.AddDays 1, token)

            Expect.isTrue
                nextOpen
                "The first occurrence beyond the witnessed authorization day is available"

            let! exit, body, _ =
                AdministrationProcess.execute (start registerFile witnessFile arguments)

            Expect.equal
                exit
                0
                "The original approval retries successfully from a fresh operator process"

            use result = Text.Json.JsonDocument.Parse body

            Expect.equal
                (result.RootElement.GetProperty("kind").GetString())
                "RESTORED_INSTALLATION_ADMITTED"
                "The exact original restore is returned"

            let reopening = [ "maintenance"; "resume"; generation; pauseId ]
            do! proxyWitness "reopen suppression" 1 reopening

            let! paused =
                DatabaseSession.read early token (fun connection ->
                    RegisterMaintenanceStore.read connection token)

            Expect.isTrue
                paused.Active
                "Process death after witness suppression leaves maintenance active"

            do! proxyRegister "local reopen" reopening

            let! resumed =
                DatabaseSession.read early token (fun connection ->
                    RegisterMaintenanceStore.read connection token)

            Expect.isFalse
                resumed.Active
                "The committed local reopen is observed from a fresh connection"

            use earlyRuntime =
                NpgsqlDataSource.Create(
                    endpoint database 5433 (PostgresFixture.runtimeConnectionString database)
                )

            use! cipher =
                DatabaseSession.read early token (fun connection ->
                    Baseline.loadCipher connection installation database.MasterKey token)

            let stage =
                LedgerStore(
                    earlyRuntime,
                    database.Installation,
                    cipher,
                    PostgresFixture.ledgerKey,
                    Transactions.timeouts,
                    witness = (witness, prepared)
                )
                :> IStore

            let earlyFixture = { database.Fixture with Store = stage }

            let! content =
                Attachments.download
                    (core earlyFixture earlyFixture.Owner)
                    (Attachments.attachmentGuid earlyFixture 21)

            match content with
            | Outcome.Succeeded _ -> ()
            | other ->
                failtestf
                    "A protected read after explicit gap admission must obtain a new witness acknowledgement: %A"
                    other

            // A writer started on the gap-restored register reports the accepted gap once at its
            // startup check and once at each full verification.
            let observed = Collections.Concurrent.ConcurrentQueue<SecurityObservation>()

            use _subscription =
                ClaimGrind.Application.Runtime.subscribeSecurityEvents (fun value ->
                    if
                        value.Event = SecurityEvent.HistoryGapAccepted
                        && value.Details
                           |> List.exists (function
                               | SecurityEventDetail.AcceptedGap gap -> gap.Activation = transition
                               | SecurityEventDetail.AnchorCorrection _
                               | SecurityEventDetail.WitnessOutage _
                               | SecurityEventDetail.IdentityTrust _
                               | SecurityEventDetail.Person _
                               | SecurityEventDetail.Approval _
                               | SecurityEventDetail.EndedByProvider _
                               | SecurityEventDetail.SignOutRefused _ -> false)
                    then
                        observed.Enqueue value)

            let! opened =
                ClaimGrind.Server.Composition.Runtime.openWitnessedConnection
                    (endpoint database 5433 (PostgresFixture.runtimeConnectionString database))
                    witnessRuntimeConnection
                    database.MasterKey
                    PostgresFixture.ledgerKey
                    token

            use writer =
                match opened with
                | Ok writer -> writer
                | Error fault ->
                    failwithf "The writer did not open on the restored register: %A" fault

            let! opened =
                ClaimGrind.Server.Composition.Runtime.openAuditor
                    writer
                    (endpoint database 5433 (PostgresFixture.auditorConnection database.Container))
                    token

            use auditor =
                match opened with
                | Ok auditor -> auditor
                | Error fault ->
                    failwithf "The auditor did not open on the restored register: %A" fault

            let reported () =
                observed.ToArray()
                |> Array.map (fun value ->
                    value.Count,
                    value.Details
                    |> List.map (function
                        | SecurityEventDetail.AcceptedGap gap -> gap.Activation, gap.Reason
                        | SecurityEventDetail.AnchorCorrection _
                        | SecurityEventDetail.WitnessOutage _
                        | SecurityEventDetail.IdentityTrust _
                        | SecurityEventDetail.Person _
                        | SecurityEventDetail.Approval _
                        | SecurityEventDetail.EndedByProvider _
                        | SecurityEventDetail.SignOutRefused _ ->
                            failtest "The event names accepted gaps only"))

            let! started = auditor.Startup DateTimeOffset.UtcNow token

            Expect.equal
                started
                AuditOutcome.Passed
                "The startup check passes on the gap-restored register"

            Expect.equal
                (reported ())
                [| 1, [ transition, RestoreGapReason.WalUnavailable ] |]
                "The startup check reports the accepted gap exactly once"

            let! authority = auditor.Check AuditCheck.Authority DateTimeOffset.UtcNow token
            Expect.equal authority AuditOutcome.Passed "A scheduled authority check passes"

            Expect.equal
                (reported ()).Length
                1
                "A scheduled authority check does not report the gap"

            let! full = auditor.Check AuditCheck.Full DateTimeOffset.UtcNow token

            Expect.equal
                full
                AuditOutcome.Passed
                "The full verification passes on the gap-restored register"

            Expect.equal
                (reported ())
                [|
                    1, [ transition, RestoreGapReason.WalUnavailable ]
                    1, [ transition, RestoreGapReason.WalUnavailable ]
                |]
                "The full verification reports the accepted gap exactly once more"

            let secondTransition = Guid.NewGuid()

            let! fenced =
                ownerSql
                    witnessDatabase
                    $"SELECT claimgrind_witness.fence('{installation:D}','{transition:D}','{secondTransition:D}');"

            Expect.equal
                (fenced.Stdout.Trim())
                "t"
                "The next restore fences the previously admitted target"

            let! secondGap =
                recordGap witnessDatabase installation secondTransition "DISCONTINUOUS_HISTORY"

            Expect.equal
                (secondGap.Stdout.Trim())
                "t"
                "The second typed reason records an independent later decision"

            let replacementPause = Guid.NewGuid()

            let! pause =
                MaintenanceChanges.change
                    late
                    database.MasterKey
                    (MaintenanceChange.Acquire(2L, replacementPause))
                    token

            let secondHandle = pause.State.Handle.Value

            let admitSecond approved independent =
                RestoreAdmission.admitWitnessed
                    late
                    database.MasterKey
                    approved
                    secondHandle
                    independent
                    secondTransition
                    None
                    token

            let rejectStaging work message =
                task {
                    try
                        let! _ = work
                        failtest message
                    with :? OperatorFaultException as error when
                        error.Fault = OperatorFault.StaleRecoveryPreparation ->
                        ()
                }

            do!
                rejectStaging
                    (admitSecond trusted witnessOwner)
                    "A valid gap cannot waive the older cutoff"

            let! unsealed =
                WitnessRestore.fence
                    witnessOwner
                    prepared.SystemId
                    installation
                    secondTransition
                    token

            Expect.equal
                unsealed.Value.RequiredCheckpoint.ExpiredBefore
                (Some approvedCutoff)
                "The new fence retains the active cutoff"

            Expect.isNone
                unsealed.Value.SealedEvidence
                "The weaker target is refused before sealing"

            do!
                loseCommit
                    "second gap restore activation"
                    witnessConnection
                    3
                    (admitSecond strongerCheckpoint)

            let! exact = admitSecond strongerCheckpoint witnessOwner
            let subsequent = exact |> Result.defaultWith (sprintf "%A" >> failtest)

            Expect.equal
                subsequent.Checkpoint.ExpiredBefore
                (Some approvedCutoff)
                "An equal cutoff can activate and retry exactly"

            Expect.isGreaterThan
                subsequent.Checkpoint.Position.Sequence
                strongerCheckpoint.Position.Sequence
                "The witness now admits a later verified ledger head"

            let! retained =
                ownerSql
                    witnessDatabase
                    $"SELECT gap_reason FROM claimgrind_witness.transitions WHERE installation='{installation:D}' AND gap_reason IS NOT NULL ORDER BY gap_recorded_at;"

            Expect.equal
                (retained.Stdout.Trim().Split('\n') |> Array.toList)
                [ "WAL_UNAVAILABLE"; "DISCONTINUOUS_HISTORY" ]
                "Both explicit gap decisions remain visible after another restore"

            let! activeTarget =
                DatabaseSession.read late token (fun connection ->
                    WitnessPrimary.read connection token)

            let! reopened =
                RestoreAdmission.resume late database.MasterKey witnessOwner secondHandle token

            use lateRuntime =
                NpgsqlDataSource.Create(
                    endpoint database 5434 (PostgresFixture.runtimeConnectionString database)
                )

            use! lateCipher =
                DatabaseSession.read late token (fun connection ->
                    Baseline.loadCipher connection installation database.MasterKey token)

            let restored =
                LedgerStore(
                    lateRuntime,
                    database.Installation,
                    lateCipher,
                    PostgresFixture.ledgerKey,
                    Transactions.timeouts,
                    witness = (witness, activeTarget)
                )
                :> IStore

            let restoredFixture =
                { database.Fixture with
                    Store = restored
                }

            let issued = trusted.ExpiredBefore.Value.AddMilliseconds 1.
            let lookup = { OperationId = OperationIds.at issued }

            let! observed =
                Service.operationGet (core restoredFixture restoredFixture.Owner) lookup token

            Expect.isTrue
                (DateTimeOffset.UtcNow < issued.AddMinutes 10.)
                "Time alone cannot settle this operation"

            Expect.equal
                observed.Outcome
                (Outcome.Succeeded OperationLookupResult.NotAccepted)
                "The active successor preserves expired-operation finality"

            let fenceWith generation proposed =
                task {
                    let! reply =
                        ownerSql
                            witnessDatabase
                            $"SELECT claimgrind_witness.fence('{installation:D}','{generation:D}','{proposed:D}');"

                    Expect.equal
                        reply.ExitCode
                        (Nullable 0L)
                        "The owner fence command returns a decision"

                    return reply.Stdout.Trim()
                }

            let! retired = fenceWith secondTransition transition

            Expect.equal
                retired
                "f"
                "An earlier terminal transition cannot fence the active installation"

            let! originallyActive = witness.IsActive(activeTarget, token)

            Expect.isTrue
                originallyActive
                "The rejected retired ID leaves the active generation available"

            let fresh = Guid.NewGuid()
            let! freshAccepted = fenceWith secondTransition fresh

            Expect.equal
                freshAccepted
                "t"
                "A fresh transition still fences the current installation"

            let! samePending = fenceWith secondTransition fresh
            Expect.equal samePending "t" "An exact pending fence retry remains idempotent"
            let! staleGeneration = fenceWith transition fresh
            Expect.equal staleGeneration "f" "A stale generation cannot claim the live fence"
            let! conflicting = fenceWith secondTransition (Guid.NewGuid())
            Expect.equal conflicting "f" "A different proposal cannot replace the pending fence"

            let! thirdGap = recordGap witnessDatabase installation fresh "DISCONTINUOUS_HISTORY"
            Expect.equal (thirdGap.Stdout.Trim()) "t" "The next fence has a valid disclosure gap"

            let! oldPause =
                MaintenanceChanges.change
                    early
                    database.MasterKey
                    (MaintenanceChange.Acquire(2L, Guid.NewGuid()))
                    token

            let newerCutoff = approvedCutoff.AddMinutes 1.

            let admitFresh target pause approved =
                RestoreAdmission.admitWitnessed
                    target
                    database.MasterKey
                    approved
                    pause
                    witnessOwner
                    fresh
                    None
                    token

            do!
                rejectStaging
                    (admitFresh
                        early
                        oldPause.State.Handle.Value
                        (withCutoff trusted.Position newerCutoff))
                    "A valid gap and newer cutoff cannot waive a missing previously admitted ledger prefix"

            let! nextPause =
                MaintenanceChanges.change
                    late
                    database.MasterKey
                    (MaintenanceChange.Acquire(reopened.State.Generation, Guid.NewGuid()))
                    token

            let newer = withCutoff subsequent.Checkpoint.Position newerCutoff
            let! next = admitFresh late nextPause.State.Handle.Value newer
            let next = next |> Result.defaultWith (sprintf "%A" >> failtest)

            Expect.equal
                next.Checkpoint
                newer
                "A new ordinary restore can advance the cutoff with the retained prefix"

            let! audit =
                ownerSql
                    witnessDatabase
                    $"SELECT expiry_floor_ticks FROM claimgrind_witness.preparations WHERE installation='{installation:D}' AND transition IN ('{transition:D}','{secondTransition:D}','{fresh:D}') ORDER BY prepared_at;"

            Expect.equal
                (audit.Stdout.Trim().Split('\n') |> Array.map Int64.Parse |> Array.toList)
                [ approvedCutoff.UtcTicks; approvedCutoff.UtcTicks; newerCutoff.UtcTicks ]
                "Earlier admitted cutoffs remain independently auditable"

            passed <- true
        finally
            if passed then
                IO.Directory.Delete(directory, true)
            else
                Console.Error.WriteLine("Synthetic owner-process fixture retained: " + directory)
    }

let private qualifyWitnessedRestore
    (database: PostgresFixture.Database)
    (witness: PostgresFixture.WitnessContainer)
    =
    task {
        // The recovered digest is authorized on a simulated business day two days ahead.
        let! runtimeConnection, witnessConnection =
            PostgresFixture.setupWitnessForSimulatedDays witness token

        let witnessDatabase = witness.Container

        use witnessOwner = NpgsqlDataSource.Create witnessConnection

        use witnessInspector =
            NpgsqlDataSource.Create(PostgresFixture.witnessOwnerSession witness)

        let installation = database.Installation
        let! initial = bootstrap database.Fixture

        let! enrolled =
            WitnessEnrollment.enroll
                database.OwnerSource
                witnessOwner
                PostgresFixture.ledgerKey
                installation.InstallationId
                token

        use witness =
            new RecoveryWitness(
                NpgsqlDataSource.Create runtimeConnection,
                installation.InstallationId,
                PostgresFixture.ledgerKey
            )

        let storage =
            LedgerStore(
                database.RuntimeSource,
                installation,
                database.Cipher,
                PostgresFixture.ledgerKey,
                Transactions.timeouts,
                caseReferenceEntropy = (fun () -> Array.zeroCreate CaseReference.EntropyBytes),
                witness = (witness, enrolled)
            )
            :> IStore

        let actor = { initial with Store = storage }
        do! grantCaseWork database.Fixture actor
        do! addPopulatedCase database actor
        do! Attachments.grantAttachmentRoles database.Fixture actor

        let! _ =
            Attachments.upload
                actor
                (Attachments.add database.Fixture 21 "witness.txt")
                Attachments.bytes

        let fixture = database.Fixture

        let values =
            Submissions.profile DomainInputs.ownerProfile
            |> Map.add
                (Submissions.input InputTarget.ProfileDigestEmail)
                (SubmissionValue.Text "recipient@allowed.example.test")

        let! profile =
            personSubmission
                fixture.Store
                (id fixture 810)
                fixture.Owner
                None
                "people.setProfile"
                values

        let! profiled = ApprovedService.executeSubmission actor profile token
        acceptedPeople profiled

        let target = CaseSelector.Reference populatedReference

        let assigned =
            Submissions.createRaw
                "work.update"
                (id fixture 811)
                (OperationBinding.Work(target, 0L))
                (Submissions.work
                    {
                        Responsible = WorkValue.Set((id fixture 1).ToString("D"))
                        Summary = WorkValue.Keep
                    })

        let! work = ApprovedService.executeSubmission actor assigned token
        accepted work |> ignore

        let dispatchDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays 2.)

        let reminderValues =
            Submissions.reminderPlan
                "Synthetic recovery reminder"
                (dispatchDate.ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture))
            |> Map.add
                (Submissions.input InputTarget.ReminderPlanKind)
                (SubmissionValue.Text "DEADLINE")

        let reminder =
            Submissions.createRaw
                "reminder.create"
                (id fixture 812)
                (OperationBinding.Reminder(target, None))
                reminderValues

        let! reminded = ApprovedService.executeSubmission actor reminder token
        accepted reminded |> ignore

        use mailpit =
            new MailpitFixture.Mailpit(
                ClaimGrind.Server.DigestSmtpTls.StartTls,
                Some "@allowed[.]example[.]test$"
            )

        do! mailpit.Start token
        use relay = new Net.Http.HttpClient(BaseAddress = mailpit.Api)

        let sent () =
            task {
                use! response = relay.GetAsync("info", token)
                let! info = response.Content.ReadAsStringAsync token

                if not response.IsSuccessStatusCode then
                    failtestf
                        "The relay API at %O answered %d with headers %O"
                        relay.BaseAddress
                        (int response.StatusCode)
                        response.Headers

                use parsed = Text.Json.JsonDocument.Parse info

                return
                    parsed.RootElement
                        .GetProperty("RuntimeStats")
                        .GetProperty("SMTPAccepted")
                        .GetInt64()
            }

        let runDigest source host date hour =
            task {
                let configuration: ClaimGrind.Server.DigestConfiguration =
                    {
                        Smtp = mailpit.Smtp
                        Time = TimeOnly(7, 0)
                        Language = "en"
                    }

                do!
                    VerificationSupport.setDigestClock
                        source
                        (DateTimeOffset(date, TimeOnly(hour, 0), TimeSpan.Zero))

                do!
                    ClaimGrind.Server.DigestService.runDue
                        IO.TextWriter.Null
                        (Uri("https://claims.example.test"))
                        host
                        configuration
                        token
            }

        let! weakerCheckpoint = checkpoint database
        // Storage refuses a frontier past its present; later approvals add up to two minutes.
        let approvedCutoff = DateTimeOffset.UtcNow.AddMinutes(-3.)

        let unsettled =
            {
                OperationId = OperationIds.at (approvedCutoff.AddMinutes(-1.))
            }

        let trusted =
            InstallationCheckpoint.create
                weakerCheckpoint.InstallationId
                weakerCheckpoint.Position
                (Some approvedCutoff)
            |> Option.get

        let alias =
            NpgsqlConnectionStringBuilder(
                database.Container.GetConnectionString(),
                Host = "localhost"
            )

        use sameCluster = NpgsqlDataSource.Create alias.ConnectionString

        let! distinct =
            DatabaseSession.read sameCluster token (fun connection ->
                WitnessCluster.isIndependent enrolled.SystemId connection token)

        Expect.isFalse
            distinct
            "A different endpoint spelling still identifies the same provider cluster"

        use! blocking = witnessInspector.OpenConnectionAsync token
        use! lockTransaction = blocking.BeginTransactionAsync token

        let! _ =
            DatabaseSession.execute
                blocking
                "LOCK TABLE claimgrind_witness.installations IN ACCESS EXCLUSIVE MODE"
                [||]
                token

        let settings = PostgresFixture.runtimeConnectionString database

        let! opened =
            ClaimGrind.Server.Composition.Runtime.openWitnessedConnection
                settings
                runtimeConnection
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        use host = opened |> Result.defaultWith (string >> failtest)
        let elapsed = Diagnostics.Stopwatch.StartNew()

        let! waiting =
            host.WithActor(
                database.Fixture.Owner,
                ignore,
                token,
                fun services ->
                    Service.operationGet
                        services
                        {
                            OperationId = OperationIds.at (DateTimeOffset.UtcNow.AddMinutes(-11.))
                        }
                        token
            )

        Expect.equal
            (Result.map ignore waiting)
            (Error ActorAdmissionFailure.WitnessUnavailable)
            "A stalled witness cannot produce a conclusive absence"

        Expect.isLessThan
            elapsed.Elapsed
            (TimeSpan.FromSeconds 3.)
            "Witness phases have a short deadline"

        let! ready = host.Ready token
        Expect.isTrue ready "Local readiness remains independent of witness table locks"
        do! lockTransaction.RollbackAsync token

        let! beforeExpiry =
            host.WithActor(
                database.Fixture.Owner,
                ignore,
                token,
                fun services -> Service.operationGet services unsettled token
            )

        match beforeExpiry |> Result.toOption |> Option.map _.Outcome with
        | Some(Outcome.Succeeded(OperationLookupResult.Pending _)) -> ()
        | other -> failtestf "The operation starts pending on the original branch: %A" other

        do! takeBase database
        do! archivePoint database "before_witnessed_disclosure"

        let store =
            LedgerStore(
                database.RuntimeSource,
                installation,
                database.Cipher,
                PostgresFixture.ledgerKey,
                Transactions.timeouts,
                witness = (witness, enrolled)
            )
            :> IStore

        let fixture = { database.Fixture with Store = store }

        let! active = witness.IsActive(enrolled, token)
        Expect.isTrue active "The fixture enrolled its durable independent witness"

        let! disclosed =
            Attachments.download
                (core fixture fixture.Owner)
                (Attachments.attachmentGuid fixture 21)

        match disclosed with
        | Outcome.Succeeded _ -> ()
        | other ->
            failtestf
                "Protected content must wait for the real independent acknowledgement: %A"
                other

        let! afterDisclosure = checkpoint database

        Expect.equal
            afterDisclosure.Position
            trusted.Position
            "Disclosure did not extend the business ledger"

        do! runDigest database.OwnerSource host dispatchDate 6
        let! originalSends = sent ()

        Expect.equal
            originalSends
            1L
            "The admitted original primary actually passed one digest to the isolated relay"

        let! witnessedDates =
            DatabaseSession.read witnessInspector token (fun connection ->
                DatabaseSession.rows
                    connection
                    "SELECT latest_occurrence,latest_dispatch FROM claimgrind_witness.installations WHERE installation=$1"
                    [| box installation.InstallationId |]
                    token)

        Expect.equal
            (DatabaseSession.value<DateOnly> 0 witnessedDates.Head,
             DatabaseSession.value<DateOnly> 1 witnessedDates.Head)
            (dispatchDate.AddDays(-1), dispatchDate)
            "A catch-up advances the occurrence and actual authorization dates independently"

        // Digest dispatch now commits its own protected observation before sending.
        do! archivePoint database "after_witnessed_disclosure"

        let transition = Guid.NewGuid()

        let fence source =
            DatabaseSession.transaction
                source
                Data.IsolationLevel.ReadCommitted
                token
                (fun connection tx ->
                    task {
                        let! rows =
                            DatabaseSession.rows
                                connection
                                "SELECT claimgrind_witness.fence($1,$2,$3)"
                                [|
                                    box installation.InstallationId
                                    box enrolled.Generation
                                    box transition
                                |]
                                token

                        Expect.isTrue
                            (DatabaseSession.value<bool> 0 rows.Head)
                            "The witness accepts the original fence"

                        do! DatabaseSession.commit tx token
                    })

        do! loseCommit "external fence" witnessConnection 1 fence
        do! fence witnessOwner

        let! stale =
            witness.Acknowledge(enrolled, { Id = 1L; Hash = Array.zeroCreate 32 }, token)

        Expect.equal
            stale
            WitnessAdmission.Inactive
            "The old primary cannot acknowledge a disclosure after the fence"

        do! promote database "before_witnessed_disclosure" 5433
        do! promote database "after_witnessed_disclosure" 5434

        let pause = Guid.NewGuid()
        let handle = MaintenanceHandle.create 1L pause |> Option.get

        let prepare port =
            task {
                let source =
                    NpgsqlDataSource.Create(
                        endpoint database port (PostgresFixture.adminConnectionString database)
                    )

                let! _ =
                    MaintenanceChanges.change
                        source
                        database.MasterKey
                        (MaintenanceChange.Acquire(0L, pause))
                        token

                let! primary =
                    DatabaseSession.read source token (fun connection ->
                        WitnessPrimary.read connection token)

                let! history = history database port primary
                return source, history
            }

        let! early, earlyHistory = prepare 5433
        use early = early
        let mutable refused = false

        try
            let! _ =
                RestoreAdmission.admitWitnessed
                    early
                    database.MasterKey
                    trusted
                    handle
                    witnessOwner
                    transition
                    earlyHistory
                    token

            ()
        with :? OperatorFaultException as error when
            error.Fault = OperatorFault.StaleRecoveryPreparation ->
            refused <- true

        Expect.isTrue
            refused
            "The same ledger on an earlier fork cannot prove acknowledged disclosure coverage"

        let! late, lateHistory = prepare 5434
        use late = late

        // The digest test clock is DDL, so it is installed by an owner-level session.
        use lateOwner =
            NpgsqlDataSource.Create(
                endpoint database 5434 (PostgresFixture.ownerTamperConnection database.Container)
            )

        let replaceLostTarget port bindExternally expected =
            task {
                do! promote database "after_witnessed_disclosure" port
                let! candidate, candidateHistory = prepare port
                use candidate = candidate

                let admit primary independent =
                    RestoreAdmission.admitWitnessed
                        primary
                        database.MasterKey
                        trusted
                        handle
                        independent
                        expected
                        candidateHistory
                        token

                let targetConnection =
                    endpoint database port (PostgresFixture.adminConnectionString database)

                do!
                    loseCommit
                        "lost target's identity reservation"
                        targetConnection
                        1
                        (fun source -> admit source witnessOwner)

                do!
                    loseCommit "lost target's local preparation" targetConnection 1 (fun source ->
                        admit source witnessOwner)

                if bindExternally then
                    do!
                        loseCommit
                            "lost target's witness binding"
                            witnessConnection
                            1
                            (admit candidate)

                let! prepared =
                    DatabaseSession.read candidate token (fun connection ->
                        WitnessPrimary.read connection token)

                Expect.equal
                    prepared.Generation
                    expected
                    "The lost target really committed local preparation"

                let! before =
                    WitnessRestore.fence
                        witnessOwner
                        enrolled.SystemId
                        trusted.InstallationId
                        expected
                        token

                Expect.equal
                    before.Value.Preparation.IsSome
                    bindExternally
                    "The lost target is at the intended boundary"

                let! candidateActive = witness.IsActive(prepared, token)
                Expect.isFalse candidateActive "A prepared candidate remains unavailable"

                try
                    let! _ =
                        RestoreAdmission.admitWitnessed
                            late
                            database.MasterKey
                            trusted
                            handle
                            witnessOwner
                            expected
                            lateHistory
                            token

                    failtest
                        "An ordinary retry must refuse another target even when its WAL covers the original fork"
                with :? OperatorFaultException as error when
                    error.Fault = OperatorFault.StaleRecoveryPreparation ->
                    ()

                do!
                    runPostgres
                        database
                        [
                            "pg_ctl"
                            "-w"
                            "-D"
                            $"{storageDirectory}/attachment-restore-{port}"
                            "stop"
                            "-m"
                            "fast"
                        ]

                let replacement = Guid.NewGuid()

                do!
                    loseCommit "owner supersession" witnessConnection 1 (fun source ->
                        DatabaseSession.transaction
                            source
                            Data.IsolationLevel.ReadCommitted
                            token
                            (fun connection transaction ->
                                task {
                                    let! reply =
                                        DatabaseSession.rows
                                            connection
                                            "SELECT claimgrind_witness.supersede_lost_target($1,$2,$3)"
                                            [|
                                                box trusted.InstallationId
                                                box expected
                                                box replacement
                                            |]
                                            token

                                    Expect.isTrue
                                        (DatabaseSession.value<bool> 0 reply.Head)
                                        "The owner supersedes the lost target"

                                    do! DatabaseSession.commit transaction token
                                }))

                let! result =
                    supersedeTarget witnessDatabase trusted.InstallationId expected replacement

                Expect.equal result.ExitCode (Nullable 0L) "The documented owner command ran"

                Expect.equal
                    (result.Stdout.Trim())
                    "t"
                    "The owner can supersede an unreachable prepared target"

                let! old =
                    WitnessRestore.fence
                        witnessOwner
                        enrolled.SystemId
                        trusted.InstallationId
                        expected
                        token

                Expect.isNone old "A stale admission cannot use the superseded transition"

                let! successor =
                    WitnessRestore.fence
                        witnessOwner
                        enrolled.SystemId
                        trusted.InstallationId
                        replacement
                        token

                Expect.equal
                    successor
                    (before
                     |> Option.map (fun prior ->
                         { prior with
                             SealedEvidence = None
                             SealedApproval = None
                             Preparation = None
                         }))
                    "Only the attempt changed. The original WAL requirement and dispatch floors remain."

                let! audit =
                    ownerSql
                        witnessDatabase
                        $"""SELECT count(*) FROM claimgrind_witness.transitions successor
                            JOIN claimgrind_witness.transitions lost
                              ON lost.installation=successor.installation AND lost.transition=successor.supersedes
                            WHERE successor.installation='{trusted.InstallationId:D}'
                              AND successor.transition='{replacement:D}' AND lost.transition='{expected:D}'
                              AND successor.superseded_at IS NOT NULL
                              AND lost.sealed_target='{prepared.PrimaryId:D}' AND octet_length(lost.sealed_approval)=32;"""

                Expect.equal
                    (audit.Stdout.Trim())
                    "1"
                    "The witness permanently records which attempt was superseded"

                let! blocked =
                    host.WithActor(
                        fixture.Owner,
                        ignore,
                        token,
                        fun _ -> failtest "Fenced actor work must never enter the callback"
                    )

                Expect.equal
                    (Result.map ignore blocked)
                    (Error ActorAdmissionFailure.WitnessInactive)
                    "The original host admits no actor during supersession"

                do! runDigest database.OwnerSource host (dispatchDate.AddDays 1) 12
                let! fencedSends = sent ()
                Expect.equal fencedSends 1L "The fenced host makes no additional relay attempt"
                return replacement
            }

        let! secondAttempt = replaceLostTarget 5435 false transition
        let! transition = replaceLostTarget 5436 true secondAttempt

        let! retainedBinding =
            ownerSql
                witnessDatabase
                $"SELECT count(*) FROM claimgrind_witness.preparations WHERE installation='{trusted.InstallationId:D}' AND transition='{secondAttempt:D}';"

        Expect.equal
            (retainedBinding.Stdout.Trim())
            "1"
            "Supersession preserves the lost target's binding"

        try
            let! _ =
                RestoreAdmission.admitWitnessed
                    early
                    database.MasterKey
                    trusted
                    handle
                    witnessOwner
                    transition
                    earlyHistory
                    token

            failtest "The successor must still cover the original disclosure"
        with :? OperatorFaultException as error when
            error.Fault = OperatorFault.StaleRecoveryPreparation ->
            ()

        let mutable wrongHistoryRefused = false

        try
            let! _ =
                RestoreAdmission.admitWitnessed
                    late
                    database.MasterKey
                    trusted
                    handle
                    witnessOwner
                    transition
                    earlyHistory
                    token

            ()
        with :? OperatorFaultException as error when
            error.Fault = OperatorFault.StaleRecoveryPreparation ->
            wrongHistoryRefused <- true

        Expect.isTrue
            wrongHistoryRefused
            "A sibling target's history is refused even when its filename and timeline number match"

        Expect.isNone
            weakerCheckpoint.ExpiredBefore
            "The older checkpoint lacks the approved expiry cutoff"

        try
            let! _ =
                RestoreAdmission.admitWitnessed
                    late
                    database.MasterKey
                    weakerCheckpoint
                    handle
                    witnessOwner
                    transition
                    lateHistory
                    token

            failtest "The adequate successor cannot restore a weaker checkpoint"
        with :? OperatorFaultException as error when
            error.Fault = OperatorFault.StaleRecoveryPreparation ->
            ()

        let! unsealed =
            WitnessRestore.fence
                witnessOwner
                enrolled.SystemId
                trusted.InstallationId
                transition
                token

        Expect.isNone
            unsealed.Value.SealedEvidence
            "Refusing the weaker checkpoint leaves the successor unsealed"

        let admit primary independent =
            RestoreAdmission.admitWitnessed
                primary
                database.MasterKey
                trusted
                handle
                independent
                transition
                lateHistory
                token

        let primaryConnection =
            endpoint database 5434 (PostgresFixture.adminConnectionString database)

        let refuseLateGap stage =
            task {
                let! before =
                    WitnessRestore.fence
                        witnessOwner
                        enrolled.SystemId
                        trusted.InstallationId
                        transition
                        token

                let! rejected =
                    recordGap witnessDatabase trusted.InstallationId transition "WAL_UNAVAILABLE"

                Expect.equal rejected.ExitCode (Nullable 0L) "The owner gap command exits normally"

                Expect.equal
                    (rejected.Stdout.Trim())
                    "f"
                    ($"{stage}: a newly proposed gap is refused")

                let! after =
                    WitnessRestore.fence
                        witnessOwner
                        enrolled.SystemId
                        trusted.InstallationId
                        transition
                        token

                Expect.equal
                    after
                    before
                    ($"{stage}: the original sealed decision and target binding remain unchanged")
            }

        do! loseCommit "witness decision seal" witnessConnection 1 (admit late)

        let! beforePreparation =
            DatabaseSession.read late token (fun connection -> WitnessPrimary.read connection token)

        Expect.notEqual
            beforePreparation.Generation
            transition
            "A lost seal acknowledgement occurs before local preparation"

        let changedCutoff =
            InstallationCheckpoint.create
                trusted.InstallationId
                trusted.Position
                (Some(DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero)))
            |> Option.get

        try
            let! _ =
                RestoreAdmission.admitWitnessed
                    late
                    database.MasterKey
                    changedCutoff
                    handle
                    witnessOwner
                    transition
                    lateHistory
                    token

            failtest "A changed checkpoint must be refused immediately after the seal"
        with :? OperatorFaultException as error when
            error.Fault = OperatorFault.StaleRecoveryPreparation ->
            ()

        do! refuseLateGap "After seal and before local preparation"

        do!
            loseCommit "local preparation" primaryConnection 1 (fun source ->
                admit source witnessOwner)

        let! localPrepared =
            DatabaseSession.read late token (fun connection -> WitnessPrimary.read connection token)

        Expect.equal
            localPrepared.Generation
            transition
            "Retry can read back the exact durable local preparation"

        let! beforeBinding = witness.IsActive(localPrepared, token)
        Expect.isFalse beforeBinding "Local preparation alone cannot admit the target"

        let differentHash = EntryHash.ofBytes (Array.create 32 0x6duy) |> Option.get

        let differentSequence =
            Sequence.create (Sequence.value trusted.Position.Sequence + 1L) |> Option.get

        let distinctApprovals =
            [
                "installation",
                InstallationCheckpoint.create
                    (Guid.NewGuid())
                    trusted.Position
                    trusted.ExpiredBefore
                "hash",
                InstallationCheckpoint.create
                    trusted.InstallationId
                    (LedgerPosition.create trusted.Position.Sequence differentHash)
                    trusted.ExpiredBefore
                "position",
                InstallationCheckpoint.create
                    trusted.InstallationId
                    (LedgerPosition.create differentSequence trusted.Position.EntryHash)
                    trusted.ExpiredBefore
                "advanced cutoff",
                InstallationCheckpoint.create
                    trusted.InstallationId
                    trusted.Position
                    (Some(DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero)))
            ]

        let rejectChanged stage =
            task {
                let! before =
                    WitnessRestore.fence
                        witnessOwner
                        enrolled.SystemId
                        trusted.InstallationId
                        transition
                        token

                let! localBefore =
                    DatabaseSession.read late token (fun connection ->
                        WitnessPrimary.read connection token)

                for field, different in distinctApprovals do
                    let mutable refused = false

                    try
                        let! _ =
                            RestoreAdmission.admitWitnessed
                                late
                                database.MasterKey
                                different.Value
                                handle
                                witnessOwner
                                transition
                                lateHistory
                                token

                        ()
                    with :? OperatorFaultException as error when
                        error.Fault = OperatorFault.StaleRecoveryPreparation ->
                        refused <- true

                    Expect.isTrue refused ($"{stage}: a different {field} visibly refuses.")

                let mutable archiveRefused = false

                try
                    let! _ =
                        RestoreAdmission.admitWitnessed
                            late
                            database.MasterKey
                            trusted
                            handle
                            witnessOwner
                            transition
                            None
                            token

                    ()
                with :? OperatorFaultException as error when
                    error.Fault = OperatorFault.StaleRecoveryPreparation ->
                    archiveRefused <- true

                Expect.isTrue
                    archiveRefused
                    ($"{stage}: omitting the prepared archive evidence visibly refuses.")

                let! after =
                    WitnessRestore.fence
                        witnessOwner
                        enrolled.SystemId
                        trusted.InstallationId
                        transition
                        token

                let! localAfter =
                    DatabaseSession.read late token (fun connection ->
                        WitnessPrimary.read connection token)

                Expect.equal
                    after
                    before
                    ($"{stage}: refused retries cannot bind, activate or replace the witness preparation.")

                Expect.equal
                    localAfter.Generation
                    localBefore.Generation
                    ($"{stage}: the local generation is preserved.")

                Expect.equal
                    localAfter.PrimaryId
                    localBefore.PrimaryId
                    ($"{stage}: the local target is preserved.")
            }

        do! rejectChanged "After local preparation"
        do! refuseLateGap "After local preparation"
        do! loseCommit "external target binding" witnessConnection 1 (admit late)
        do! refuseLateGap "After witness binding"
        let! beforeActivation = witness.IsActive(localPrepared, token)
        Expect.isFalse beforeActivation "Binding a prepared target cannot enable service"

        // The target is bound in one commit and activated in the next.
        use witnessInspector =
            NpgsqlDataSource.Create(witnessDatabase.GetConnectionString())

        let! _ =
            witnessSuperuserSql
                witnessDatabase
                """CREATE FUNCTION public.hold_activation() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN PERFORM pg_sleep(30); RETURN NEW; END; $$;
                   CREATE TRIGGER hold_activation BEFORE INSERT ON claimgrind_witness.activations
                    FOR EACH ROW EXECUTE FUNCTION public.hold_activation();"""

        let! interrupted =
            BetweenCommits.cancel witnessInspector "%claimgrind_witness.activate(%" (fun token ->
                RestoreAdmission.admitWitnessed
                    late
                    database.MasterKey
                    trusted
                    handle
                    witnessOwner
                    transition
                    lateHistory
                    token)

        let! _ =
            witnessSuperuserSql
                witnessDatabase
                "DROP TRIGGER hold_activation ON claimgrind_witness.activations; DROP FUNCTION public.hold_activation();"

        Expect.equal
            interrupted
            (Some AdministrationFailure.OutcomeUnknown)
            "The target was bound, so the cancelled admission is not reported as without effect"

        let! afterInterruption = witness.IsActive(localPrepared, token)
        Expect.isFalse afterInterruption "The interrupted activation did not land"

        do! loseCommit "external activation" witnessConnection 2 (admit late)
        let! afterActivation = witness.IsActive(localPrepared, token)

        Expect.isTrue
            afterActivation
            "Exact external activation is independently visible after acknowledgement loss"

        do! rejectChanged "After external activation"

        let! admitted =
            RestoreAdmission.admitWitnessed
                late
                database.MasterKey
                trusted
                handle
                witnessOwner
                transition
                lateHistory
                token

        let restored = admitted |> Result.defaultWith (sprintf "%A" >> failtest)

        Expect.equal
            restored.Checkpoint.ExpiredBefore
            (Some approvedCutoff)
            "The inherited cutoff survives activation"

        let! prepared =
            DatabaseSession.read late token (fun connection -> WitnessPrimary.read connection token)

        Expect.equal
            prepared.Generation
            transition
            "Local generation matches the external transition"

        let! current = witness.IsActive(prepared, token)
        Expect.isTrue current "External activation admits this local primary identity"

        let restoredEndpoint =
            endpoint database 5434 (PostgresFixture.runtimeConnectionString database)

        let! restoredHost =
            ClaimGrind.Server.Composition.Runtime.openWitnessedConnection
                restoredEndpoint
                runtimeConnection
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        use restoredHost = restoredHost |> Result.defaultWith (string >> failtest)
        do! runDigest lateOwner restoredHost dispatchDate 12
        let! whilePaused = sent ()
        Expect.equal whilePaused 1L "A verification host in maintenance makes no relay attempt"

        let staleDay = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1.))
        let mutable rolledOver = false

        try
            let! _ =
                MaintenanceChanges.changeForReopen
                    late
                    database.MasterKey
                    handle
                    (prepared.Generation, prepared.PrimaryId, staleDay)
                    token

            ()
        with :? OperatorFaultException as error when
            error.Fault = OperatorFault.StaleRecoveryPreparation ->
            rolledOver <- true

        Expect.isTrue
            rolledOver
            "The actual head rejects a suppression observation from an earlier business date"

        let resume primary independent =
            RestoreAdmission.resume primary database.MasterKey independent handle token

        do! loseCommit "reopen suppression floor" witnessConnection 1 (resume late)

        // The floor is widened on the witness, then maintenance ends in the register.
        use lateInspector =
            NpgsqlDataSource.Create(
                endpoint database 5434 (database.Container.GetConnectionString())
            )

        use holder = lateOwner.CreateConnection()
        do! holder.OpenAsync()
        use! holding = holder.BeginTransactionAsync()
        let! _ = Transactions.head holder token

        let! interrupted =
            BetweenCommits.cancel lateInspector "%claimgrind.lock_ledger_head()%" (fun token ->
                RestoreAdmission.resume late database.MasterKey witnessOwner handle token)

        do! holding.RollbackAsync()

        Expect.equal
            interrupted
            (Some AdministrationFailure.OutcomeUnknown)
            "The floor was widened, so the cancelled resume is not reported as without effect"

        let! stillPaused =
            DatabaseSession.read late token (fun connection ->
                RegisterMaintenanceStore.read connection token)

        Expect.isTrue
            stillPaused.Active
            "Unknown witness suppression acknowledgement leaves local maintenance active"

        do!
            loseCommit "local maintenance release" primaryConnection 1 (fun source ->
                resume source witnessOwner)

        let! reopened =
            DatabaseSession.read late token (fun connection ->
                RegisterMaintenanceStore.read connection token)

        Expect.isFalse
            reopened.Active
            "The original release can be observed after its acknowledgement is lost"

        let! expired =
            restoredHost.WithActor(
                fixture.Owner,
                ignore,
                token,
                fun services -> Service.operationGet services unsettled token
            )

        Expect.isTrue
            (DateTimeOffset.UtcNow < approvedCutoff.AddMinutes 9.)
            "The lookup is still before ordinary time-based expiry"

        Expect.equal
            (expired |> Result.toOption |> Option.map _.Outcome)
            (Some(Outcome.Succeeded OperationLookupResult.NotAccepted))
            "The inherited frontier makes the formerly pending operation's absence final"

        do! runDigest lateOwner restoredHost (dispatchDate.AddDays(-1)) 12
        do! runDigest lateOwner restoredHost dispatchDate 12
        let! suppressed = sent ()

        Expect.equal
            suppressed
            1L
            "The recovered host suppresses the old dispatch day and a backward clock"

        do! runDigest lateOwner restoredHost (dispatchDate.AddDays 1) 6
        do! runDigest lateOwner restoredHost (dispatchDate.AddDays 1) 12
        do! runDigest lateOwner restoredHost (dispatchDate.AddDays 1) 12
        let! later = sent ()

        Expect.equal
            later
            2L
            "The next business date allows one actual SMTP dispatch despite repeat polling"

        let! events =
            DatabaseSession.read late token (fun connection ->
                DatabaseSession.rows
                    connection
                    "SELECT count(*) FROM claimgrind.disclosure_trail"
                    [||]
                    token)

        Expect.isGreaterThan
            (DatabaseSession.value<int64> 0 events.Head)
            0L
            "Acknowledged disclosure survived actual WAL replay"

        let extensionDraft =
            Submissions.createRaw
                "reminder.create"
                (OperationIds.fresh ())
                (OperationBinding.Reminder(target, None))
                (Submissions.reminderPlan
                    "Retained ledger prefix"
                    (dispatchDate
                        .AddDays(1)
                        .ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture))
                 |> Map.add
                     (Submissions.input InputTarget.ReminderPlanKind)
                     (SubmissionValue.Text "DEADLINE"))

        let! extension =
            restoredHost.WithActor(
                fixture.Owner,
                ignore,
                token,
                fun services -> ApprovedService.executeSubmission services extensionDraft token
            )

        extension
        |> Result.defaultWith (fun _ -> failtest "The active target must admit the extension")
        |> accepted
        |> ignore

        do!
            probeGapAndProcessKills
                database
                witnessDatabase
                witness
                witnessOwner
                witnessConnection
                runtimeConnection
                trusted
                prepared
                early
                late
                (dispatchDate.AddDays 1)
                handle
    }

let private booleanQuery connection sql parameters =
    task {
        let! rows = DatabaseSession.rows connection sql parameters token
        return DatabaseSession.value<bool> 0 (List.exactlyOne rows)
    }

/// Whether the contender was seen waiting on a lock. The observer needs a superuser session: any
/// other role sees another login's waits as absent. Callers settle the contender before they assert
/// on the answer, so a failure never disposes a connection with a command in flight.
let private waitedOnLock observer (contender: NpgsqlConnection) =
    task {
        let deadline = Stopwatch.StartNew()
        let mutable waiting = false

        while not waiting && deadline.Elapsed < TimeSpan.FromSeconds 5. do
            let! observed =
                booleanQuery
                    observer
                    "SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid=$1 AND wait_event_type='Lock')"
                    [| box contender.ProcessID |]

            waiting <- observed

            if not waiting then
                do! Task.Delay(10, token)

        return waiting
    }

let private decisionRace (source: NpgsqlDataSource) (inspector: NpgsqlDataSource) gapFirst =
    task {
        use! first = source.OpenConnectionAsync token
        use! second = source.OpenConnectionAsync token
        use! observer = inspector.OpenConnectionAsync token

        let installation, generation, target, transition =
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        let! _ =
            DatabaseSession.execute
                first
                """INSERT INTO claimgrind_witness.installations(
                       installation,generation,primary_id,system_id,timeline,disclosure_lsn,admitted_sequence,admitted_hash,trail_months,
                       ledger_public_key,acknowledgement_key)
                   VALUES($1,$2,$3,19,'00000001','0/100',1,decode(repeat('00',32),'hex'),24,
                       decode(repeat('00',91),'hex'),decode(repeat('00',32),'hex'))"""
                [| box installation; box generation; box target |]
                token

        let call = booleanQuery

        let! fenced =
            call
                first
                "SELECT claimgrind_witness.fence($1,$2,$3)"
                [| box installation; box generation; box transition |]

        Expect.isTrue fenced "The owner reserves a fresh transition"

        let digest connection =
            task {
                let! rows =
                    DatabaseSession.rows
                        connection
                        "SELECT claimgrind_witness.fence_digest($1,$2)"
                        [| box installation; box transition |]
                        token

                return DatabaseSession.value<byte array> 0 (List.exactlyOne rows)
            }

        let! expected = digest first

        let proposedTarget = Guid.NewGuid()

        let seal connection evidence fork =
            call
                connection
                "SELECT claimgrind_witness.seal_fence($1,$2,$3,19,'00000002','0/200',$4::pg_lsn,$5,$3,$3)"
                [|
                    box installation
                    box transition
                    box evidence
                    box fork
                    box proposedTarget
                |]

        let gap connection =
            call
                connection
                "SELECT claimgrind_witness.record_gap($1,$2,'WAL_UNAVAILABLE')"
                [| box installation; box transition |]

        let! unsealedBinding =
            call
                first
                "SELECT claimgrind_witness.prepare_target($1,$2,$3,19,'00000002',$4,$5,1,decode(repeat('00',32),'hex'),NULL,'2030-01-01'::timestamptz)"
                [|
                    box installation
                    box transition
                    box proposedTarget
                    box expected
                    box expected
                |]

        Expect.isFalse unsealedBinding "A draft digest cannot bind a target"
        let! insufficient = seal first expected "0/50"
        Expect.isFalse insufficient "An uncovered fork cannot close the owner's gap decision"

        use! transaction = first.BeginTransactionAsync token
        let! winner = if gapFirst then gap first else seal first expected "0/110"
        Expect.isTrue winner "Hold the first successful mutation uncommitted"

        let contender =
            if gapFirst then
                seal second expected "0/110"
            else
                gap second

        let! waited = waitedOnLock observer second
        do! transaction.CommitAsync token
        let! accepted = contender
        Expect.isTrue waited "The second owner command really waits on PostgreSQL"
        Expect.isFalse accepted "The waiting command cannot replace the committed decision"

        let! observed = digest observer

        if gapFirst then
            Expect.notEqual observed expected "The committed gap changed the draft digest"
            let! retried = seal observer observed "0/50"

            Expect.isTrue
                retried
                "A fresh prepare can seal the recorded gap after the stale attempt"
        else
            Expect.equal observed expected "The seal keeps the original decision usable"
            let! retried = seal observer observed "0/110"
            Expect.isTrue retried "The exact seal can be retried"
    }

let private supersessionRace
    (source: NpgsqlDataSource)
    (inspector: NpgsqlDataSource)
    replacementFirst
    =
    task {
        use! first = source.OpenConnectionAsync token
        use! second = source.OpenConnectionAsync token
        use! observer = inspector.OpenConnectionAsync token

        let installation, generation, primary =
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        let attempt, replacement, target = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let preparation = Array.create 32 0x19uy

        let! _ =
            DatabaseSession.execute
                first
                """INSERT INTO claimgrind_witness.installations(
                       installation,generation,primary_id,system_id,timeline,disclosure_lsn,latest_occurrence,latest_dispatch,suppress_through,
                       admitted_sequence,admitted_hash,expiry_floor_ticks,trail_months,ledger_public_key,acknowledgement_key)
                   VALUES($1,$2,$3,19,'00000001','0/100','2029-12-31','2030-01-01','2030-01-02',2,decode(repeat('00',32),'hex'),1000,24,
                       decode(repeat('00',91),'hex'),decode(repeat('00',32),'hex'))"""
                [| box installation; box generation; box primary |]
                token

        let call = booleanQuery

        let! runtimeCanSupersede =
            call
                first
                "SELECT has_function_privilege('claimgrind_witness_runtime','claimgrind_witness.supersede_lost_target(uuid,uuid,uuid)','EXECUTE')"
                [||]

        Expect.isFalse runtimeCanSupersede "The runtime role cannot supersede a restore"

        let! fenced =
            call
                first
                "SELECT claimgrind_witness.fence($1,$2,$3)"
                [| box installation; box generation; box attempt |]

        Expect.isTrue fenced "The witness fences the original primary"

        let supersede connection expected successor =
            call
                connection
                "SELECT claimgrind_witness.supersede_lost_target($1,$2,$3)"
                [| box installation; box expected; box successor |]

        let! unsealed = supersede first attempt replacement
        Expect.isFalse unsealed "There is no lost prepared target before sealing"

        let! gap =
            call
                first
                "SELECT claimgrind_witness.record_gap($1,$2,'WAL_UNAVAILABLE')"
                [| box installation; box attempt |]

        Expect.isTrue gap "The fixture records an explicit gap on the original attempt"

        let seal connection transition primaryId checkpointDigest =
            call
                connection
                """SELECT claimgrind_witness.seal_fence($1,$2,claimgrind_witness.fence_digest($1,$2),
                           19,'00000002','0/200',NULL,$3,$4,$5)"""
                [|
                    box installation
                    box transition
                    box primaryId
                    box preparation
                    box checkpointDigest
                |]

        let bindCheckpoint connection transition primaryId sequence hash expiry =
            call
                connection
                """SELECT claimgrind_witness.prepare_target($1,$2,$3,19,'00000002',
                           claimgrind_witness.fence_digest($1,$2),$4,$5,$6,$7,'2030-01-01'::timestamptz)"""
                [|
                    box installation
                    box transition
                    box primaryId
                    box preparation
                    box sequence
                    box hash
                    DatabaseSession.parameter expiry
                |]

        let prefixHash = Array.zeroCreate<byte> 32

        let bind connection transition primaryId =
            bindCheckpoint connection transition primaryId 2L prefixHash (Some 1000L)

        let activate connection transition primaryId =
            call
                connection
                "SELECT claimgrind_witness.activate($1,$2,19,'00000002','0/200',NULL,'2030-01-02',$3,$4,0)"
                [| box installation; box transition; box primaryId; box preparation |]

        let! sealedAttempt = seal first attempt target preparation
        Expect.isTrue sealedAttempt "The original gap allows a seal"
        let! oldExpiry = bindCheckpoint first attempt target 2L prefixHash (Some 999L)
        Expect.isFalse oldExpiry "A gap cannot bind a lower cutoff"
        let! missingExpiry = bindCheckpoint first attempt target 2L prefixHash None
        Expect.isFalse missingExpiry "A gap cannot bind an absent cutoff"
        let! shorterPrefix = bindCheckpoint first attempt target 1L prefixHash (Some 1000L)
        Expect.isFalse shorterPrefix "A gap cannot bind a shorter ledger"
        let! wrongHash = bindCheckpoint first attempt target 2L preparation (Some 1000L)
        Expect.isFalse wrongHash "A gap cannot bind an equal position with a different hash"
        let! bound = bind first attempt target
        Expect.isTrue bound "The old candidate is externally bound"
        let! retiredGeneration = supersede first attempt generation
        Expect.isFalse retiredGeneration "The pre-fence generation is forever reserved"

        use! transaction = first.BeginTransactionAsync token

        let! winner =
            if replacementFirst then
                supersede first attempt replacement
            else
                activate first attempt target

        Expect.isTrue winner "Hold the winning mutation uncommitted"

        let contender =
            if replacementFirst then
                activate second attempt target
            else
                supersede second attempt replacement

        let! waited = waitedOnLock observer second
        do! transaction.CommitAsync token
        let! accepted = contender
        Expect.isTrue waited "The second owner command really waits on PostgreSQL"
        Expect.isFalse accepted "The losing mutation is refused after the lock clears"

        if replacementFirst then
            let! stale = supersede first attempt (Guid.NewGuid())
            Expect.isFalse stale "The original attempt cannot supersede a different pending attempt"
            let! reused = supersede first replacement attempt
            Expect.isFalse reused "The superseded identity cannot be reused"
            let! originalBind = bind first attempt target
            Expect.isFalse originalBind "The superseded binding cannot be used"

            let! currentFence = WitnessRestore.fence source 19L installation replacement token

            Expect.isTrue
                currentFence.Value.Gap
                "The adapter reads the original gap on the successor"

            let! coherent =
                call
                    first
                    """SELECT count(*)=1 AND min(gap_reason)='WAL_UNAVAILABLE'
                       FROM claimgrind_witness.transitions
                       WHERE installation=$1 AND gap_reason IS NOT NULL"""
                    [| box installation |]

            Expect.isTrue coherent "Supersession adds no new gap record"

            let! changed =
                call
                    first
                    "SELECT claimgrind_witness.record_gap($1,$2,'DISCONTINUOUS_HISTORY')"
                    [| box installation; box replacement |]

            Expect.isFalse changed "The successor cannot revise the original decision"
            let successor = Guid.NewGuid()
            let! premature = bind first replacement successor
            Expect.isFalse premature "The successor must seal before binding"
            let! changedCheckpoint = seal first replacement successor (Array.create 32 0x73uy)

            Expect.isFalse
                changedCheckpoint
                "The witness refuses to seal a different checkpoint for the successor"

            let! successorSeal = seal first replacement successor preparation
            Expect.isTrue successorSeal "The original gap is sufficient for the successor to seal"
            let! retiredAttempt = supersede first replacement attempt
            Expect.isFalse retiredAttempt "A sealed pending replacement cannot reuse an old attempt"
            let! successorBind = bind first replacement successor
            Expect.isTrue successorBind "The successor can bind its own target"
            let! activated = activate first replacement successor
            Expect.isTrue activated "Only the successor may activate"
        else
            let! stillActive =
                call
                    first
                    "SELECT claimgrind_witness.is_active($1,$2,19,'00000002',$3,'2030-01-01'::timestamptz)"
                    [| box installation; box attempt; box target |]

            Expect.isTrue stillActive "Refused supersession leaves the winning activation available"

            let! ordinaryFence =
                call
                    first
                    "SELECT claimgrind_witness.fence($1,$2,$3)"
                    [| box installation; box attempt; box replacement |]

            Expect.isTrue
                ordinaryFence
                "The unused ID can begin an ordinary restore from the active generation"

        let! nextTrail =
            call
                first
                """SELECT i.trail_generation=2 AND a.prior_trail_generation=1
                   FROM claimgrind_witness.installations i
                   JOIN claimgrind_witness.activations a USING (installation)
                   WHERE i.installation=$1"""
                [| box installation |]

        Expect.isTrue
            nextTrail
            "A restore that records a disclosure gap starts the next witnessed trail"
    }

/// A restore must keep the newest ledger head the witness anchored, not only the position the
/// installation was admitted at; a checkpoint behind it would roll acknowledged writes back. Only
/// an explicitly recorded gap lowers the requirement to the admitted position.
let private restoreBehindAnchor (source: NpgsqlDataSource) gapped =
    task {
        use! connection = source.OpenConnectionAsync token

        let installation, generation, primary =
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        let attempt, target = Guid.NewGuid(), Guid.NewGuid()
        let preparation = Array.create 32 0x19uy
        let admittedHash = Array.zeroCreate<byte> 32
        let anchoredHash = Array.create 32 0x55uy

        let! _ =
            DatabaseSession.execute
                connection
                """INSERT INTO claimgrind_witness.installations(
                       installation,generation,primary_id,system_id,timeline,disclosure_lsn,
                       admitted_sequence,admitted_hash,expiry_floor_ticks,trail_months,ledger_sequence,ledger_hash,
                       ledger_public_key,acknowledgement_key)
                   VALUES($1,$2,$3,19,'00000001','0/100',2,$4,1000,24,5,$5,
                       decode(repeat('00',91),'hex'),decode(repeat('00',32),'hex'))"""
                [|
                    box installation
                    box generation
                    box primary
                    box admittedHash
                    box anchoredHash
                |]
                token

        let call = booleanQuery connection

        let! fenced =
            call
                "SELECT claimgrind_witness.fence($1,$2,$3)"
                [| box installation; box generation; box attempt |]

        Expect.isTrue fenced "The witness fences the original primary"

        if gapped then
            let! gap =
                call
                    "SELECT claimgrind_witness.record_gap($1,$2,'WAL_UNAVAILABLE')"
                    [| box installation; box attempt |]

            Expect.isTrue gap "The owner records an explicit gap"

        // Without a gap the fork must cover the acknowledged disclosure position.
        let! sealedAttempt =
            call
                """SELECT claimgrind_witness.seal_fence($1,$2,claimgrind_witness.fence_digest($1,$2),
                           19,'00000002','0/200',$3::pg_lsn,$4,$5,$5)"""
                [|
                    box installation
                    box attempt
                    (if gapped then DatabaseSession.nullValue else box "0/150")
                    box target
                    box preparation
                |]

        Expect.isTrue sealedAttempt "The decision is sealed"

        let bind (sequence: int64) (hash: byte array) =
            call
                """SELECT claimgrind_witness.prepare_target($1,$2,$3,19,'00000002',
                           claimgrind_witness.fence_digest($1,$2),$4,$5,$6,1000,'2030-01-01'::timestamptz)"""
                [|
                    box installation
                    box attempt
                    box target
                    box preparation
                    box sequence
                    box hash
                |]

        if gapped then
            let! admitted = bind 2L admittedHash
            Expect.isTrue admitted "A recorded gap accepts the admitted position"
        else
            let! admitted = bind 2L admittedHash

            Expect.isFalse
                admitted
                "A checkpoint at the admitted position, behind the anchored head, is refused"

            let! otherHash = bind 5L admittedHash

            Expect.isFalse
                otherHash
                "A checkpoint at the anchored sequence with another hash is refused"

            let! anchored = bind 5L anchoredHash
            Expect.isTrue anchored "A checkpoint that holds the anchored head is bound"

        let! activated =
            call
                "SELECT claimgrind_witness.activate($1,$2,19,'00000002','0/200',$3::pg_lsn,'2030-01-02',$4,$5,0)"
                [|
                    box installation
                    box attempt
                    (if gapped then DatabaseSession.nullValue else box "0/150")
                    box target
                    box preparation
                |]

        Expect.isTrue activated "The bound target activates"

        let! gaps =
            DatabaseSession.rows
                connection
                "SELECT activation,reason,waived_sequence,waived_hash FROM claimgrind_witness.accepted_gaps($1)"
                [| box installation |]
                token

        if gapped then
            match gaps with
            | [ row ] ->
                Expect.equal
                    (DatabaseSession.value<Guid> 0 row)
                    attempt
                    "The gap names its activation"

                Expect.equal
                    (DatabaseSession.value<string> 1 row)
                    "WAL_UNAVAILABLE"
                    "The gap names its reason"

                Expect.equal
                    (DatabaseSession.value<int64> 2 row)
                    5L
                    "The gap names the waived sequence"

                Expect.equal
                    (DatabaseSession.value<byte array> 3 row)
                    anchoredHash
                    "The gap names the waived hash"
            | other -> failtestf "Expected one accepted gap, got %A" other
        else
            Expect.isEmpty gaps "A covering restore accepts no gap"
    }

[<Tests>]
let witnessRestoreBehindAnchor =
    testCaseAsync
        "witness refuses a restore checkpoint behind the anchored ledger head"
        (async {
            let witness = PostgresFixture.createWitness ()

            try
                let! _ = PostgresFixture.setupWitness witness token |> Async.AwaitTask
                use source = NpgsqlDataSource.Create(PostgresFixture.witnessOwnerSession witness)
                do! restoreBehindAnchor source false |> Async.AwaitTask
                do! restoreBehindAnchor source true |> Async.AwaitTask
            finally
                witness.DisposeAsync().AsTask().GetAwaiter().GetResult()
        })

[<Tests>]
let witnessSupersessionRaces =
    testCaseAsync
        "witness owner supersession and activation serialize in both orders"
        (async {
            let witness = PostgresFixture.createWitness ()

            try
                let! _ = PostgresFixture.setupWitness witness token |> Async.AwaitTask
                use source = NpgsqlDataSource.Create(PostgresFixture.witnessOwnerSession witness)
                use inspector = NpgsqlDataSource.Create(witness.Container.GetConnectionString())
                do! supersessionRace source inspector true |> Async.AwaitTask
                do! supersessionRace source inspector false |> Async.AwaitTask
            finally
                witness.DisposeAsync().AsTask().GetAwaiter().GetResult()
        })

[<Tests>]
let witnessDecisionRaces =
    testCaseAsync
        "witness decision seal and owner gap serialize in both orders"
        (async {
            let witness = PostgresFixture.createWitness ()

            try
                let! _ = PostgresFixture.setupWitness witness token |> Async.AwaitTask
                use source = NpgsqlDataSource.Create(PostgresFixture.witnessOwnerSession witness)
                use inspector = NpgsqlDataSource.Create(witness.Container.GetConnectionString())
                do! decisionRace source inspector true |> Async.AwaitTask
                do! decisionRace source inspector false |> Async.AwaitTask
            finally
                witness.DisposeAsync().AsTask().GetAwaiter().GetResult()
        })

[<Tests>]
let witnessTests =
    testCaseAsync
        "independent witness fences an earlier physical branch and preserves exact restore approvals and gaps through process death"
        (async {
            let! database = PostgresFixture.createArchived () |> Async.AwaitTask
            let witness = PostgresFixture.createWitness ()

            try
                do! qualifyWitnessedRestore database witness |> Async.AwaitTask
            finally
                witness.DisposeAsync().AsTask().GetAwaiter().GetResult()
                database.Fixture.Dispose()
        })
