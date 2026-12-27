module ClaimGrind.IntegrationTests.HostingTests

open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

open System
open System.Threading
open Expecto
open Npgsql
open ClaimGrind.Server.Composition
open ClaimGrind.Application
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None

let private run action =
    async {
        let! database = PostgresFixture.create () |> Async.AwaitTask

        try
            do! action database |> Async.AwaitTask
        finally
            database.Fixture.Dispose()
    }

let private connectionString (database: PostgresFixture.Database) =
    let settings =
        NpgsqlConnectionStringBuilder(database.RuntimeSource.ConnectionString)

    settings.Password <- "synthetic-only"
    settings.ConnectionString

let private configuredRuntime
    (result: Result<ClaimGrind.Server.Composition.IRuntime, ClaimGrind.Application.RuntimeOpenFault>)
    =
    let runtime = result |> Result.defaultWith (fun _ -> failtest "Runtime refused")
    runtime

let private call (runtime: ClaimGrind.Server.Composition.IRuntime) principal action =
    task {
        let! result = runtime.WithActor(principal, ignore, CancellationToken.None, action)
        return result |> Result.defaultWith (fun _ -> failtest "Expected admitted operation")
    }

let private runtimeCursors (database: PostgresFixture.Database) =
    task {
        let! owner = caseWorker database.Fixture

        for n, reference in [ 10, "CURSOR-A"; 11, "CURSOR-B" ] do
            let! result =
                (ApprovedService.executeSubmission
                    owner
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

        let! first =
            ClaimGrind.Server.Composition.Runtime.openConnection
                (connectionString database)
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        use first = configuredRuntime first

        let! page =
            call first database.Fixture.Owner (fun actor ->
                (Service.list
                    actor
                    ((ClaimGrind.TestSupport.Inputs.caseListPage (
                        { AfterCursor = None; Limit = 1 }
                    )))
                    (token)))

        let cursor =
            match page with
            | Outcome.Succeeded page -> page.NextCursor
            | _ -> failtest "Missing page"

        Expect.isSome cursor "A page is available"

        let! same =
            call first database.Fixture.Owner (fun actor ->
                (Service.list
                    actor
                    ((ClaimGrind.TestSupport.Inputs.caseListPage (
                        { AfterCursor = cursor; Limit = 2 }
                    )))
                    (token)))

        match same with
        | Outcome.Succeeded page ->
            Expect.equal page.Items.Length 1 "Every facade accepts the plain position"
        | _ -> failtest "Same-runtime continuation refused"

        let! second =
            ClaimGrind.Server.Composition.Runtime.openConnection
                (connectionString database)
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        use second = configuredRuntime second

        let! continued =
            call second database.Fixture.Owner (fun actor ->
                (Service.list
                    actor
                    ((ClaimGrind.TestSupport.Inputs.caseListPage (
                        { AfterCursor = cursor; Limit = 2 }
                    )))
                    (token)))

        match continued with
        | Outcome.Succeeded page ->
            Expect.equal page.Items.Length 1 "Plain positions survive runtime restart"
        | _ -> failtest "Restart continuation refused"

    }

let private readinessCancellation (database: PostgresFixture.Database) =
    task {
        let! _ = bootstrap database.Fixture

        let! opened =
            ClaimGrind.Server.Composition.Runtime.openConnection
                (connectionString database)
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        use runtime = configuredRuntime opened
        use! owner = database.OwnerSource.OpenConnectionAsync token
        use! transaction = owner.BeginTransactionAsync token

        use blocking =
            new NpgsqlCommand(
                "LOCK claimgrind.baseline_identity IN ACCESS EXCLUSIVE MODE",
                owner,
                transaction
            )

        let! _ = blocking.ExecuteNonQueryAsync token
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 2.)
        let watch = Diagnostics.Stopwatch.StartNew()
        let! blocked = runtime.Ready deadline.Token
        Expect.isFalse blocked "Cancelled schema query cannot report ready"

        Expect.isTrue
            deadline.IsCancellationRequested
            "Real blocked query reaches cancellation deadline"

        Expect.isLessThan watch.Elapsed.TotalSeconds 8. "Actual provider cancellation/cleanup bound"

        printfn
            "Readiness blocked query and provider cleanup: %.0f ms"
            watch.Elapsed.TotalMilliseconds

        do! transaction.RollbackAsync token
        let! recovered = runtime.Ready token
        Expect.isTrue recovered "Same runtime pool recovers after provider cleanup"
    }

[<Tests>]
let tests =
    testList
        "runtime composition"
        [
            testCaseAsync
                "readiness cancellation reaches isolated PostgreSQL and recovers its pool"
                (run readinessCancellation)
            testCaseAsync
                "readiness checks schema availability and closes after shutdown without reading case payloads"
                (run (fun database ->
                    task {
                        let! _ = bootstrap database.Fixture
                        use! owner = database.OwnerSource.OpenConnectionAsync token

                        let! opened =
                            ClaimGrind.Server.Composition.Runtime.openConnection
                                (connectionString database)
                                database.MasterKey
                                PostgresFixture.ledgerKey
                                token

                        use runtime = configuredRuntime opened

                        let! _ =
                            ClaimGrind.Application.Storage.DatabaseSession.execute
                                owner
                                "REVOKE SELECT ON claimgrind.ledger FROM claimgrind_runtime; GRANT SELECT(sequence,entry_hash) ON claimgrind.ledger TO claimgrind_runtime"
                                [||]
                                token

                        let! ready = runtime.Ready token
                        Expect.isTrue ready "Current reachable schema"

                        let! _ =
                            ClaimGrind.Application.Storage.DatabaseSession.execute
                                owner
                                "UPDATE claimgrind.baseline_identity SET script_sha256=decode(repeat('00',32),'hex')"
                                [||]
                                token

                        let! mismatch = runtime.Ready token
                        Expect.isFalse mismatch "Changed checksum refuses readiness"
                        let! _ = runtime.Shutdown(TimeSpan.FromSeconds 1.)
                        let! closed = runtime.Ready token
                        Expect.isFalse closed "Closed admission"
                    }))
            testCaseAsync
                "the register names an owner pause and a divergence as its readiness reason"
                (run (fun database ->
                    task {
                        let! _ = bootstrap database.Fixture
                        use! owner = database.OwnerSource.OpenConnectionAsync token

                        let! opened =
                            ClaimGrind.Server.Composition.Runtime.openConnection
                                (connectionString database)
                                database.MasterKey
                                PostgresFixture.ledgerKey
                                token

                        use runtime = configuredRuntime opened
                        let! open' = runtime.Register token
                        Expect.equal open' None "An open register is ready"

                        let! _ =
                            ClaimGrind.Application.Storage.DatabaseSession.execute
                                owner
                                "UPDATE claimgrind.register_maintenance SET generation=generation+1,pause_id=gen_random_uuid()"
                                [||]
                                token

                        let! paused = runtime.Register token

                        Expect.equal
                            paused
                            (Some ClaimGrind.Application.Contracts.ReadinessReason.RegisterPaused)
                            "An owner pause is named"

                        use! auditor = database.AuditorSource.OpenConnectionAsync token

                        let! _ =
                            ClaimGrind.Application.Storage.DatabaseSession.rows
                                auditor
                                "SELECT claimgrind.record_divergence('FULL','HEAD',NULL)"
                                [||]
                                token

                        let! diverged = runtime.Register token

                        Expect.equal
                            diverged
                            (Some ClaimGrind.Application.Contracts.ReadinessReason.RegisterDiverged)
                            "A divergence recorded in the current pause is named"

                        let! _ =
                            ClaimGrind.Application.Storage.DatabaseSession.execute
                                owner
                                "UPDATE claimgrind.register_maintenance SET generation=generation+1,pause_id=NULL"
                                [||]
                                token

                        let! resumed = runtime.Register token
                        Expect.equal resumed None "A resumed register is ready again"

                        let! _ =
                            ClaimGrind.Application.Storage.DatabaseSession.execute
                                owner
                                "UPDATE claimgrind.register_maintenance SET generation=generation+1,pause_id=gen_random_uuid()"
                                [||]
                                token

                        let! repaused = runtime.Register token

                        Expect.equal
                            repaused
                            (Some ClaimGrind.Application.Contracts.ReadinessReason.RegisterPaused)
                            "A divergence of an earlier pause does not name a later one"

                        let! _ = runtime.Shutdown(TimeSpan.FromSeconds 1.)
                        let! closed = runtime.Register token

                        Expect.equal
                            closed
                            (Some ClaimGrind.Application.Contracts.ReadinessReason.Stopping)
                            "Closed admission is named"
                    }))
            testCaseAsync
                "admitted runtime binds principal and closes admission on shutdown"
                (run (fun database ->
                    task {
                        let! _ = caseWorker database.Fixture

                        let! opened =
                            ClaimGrind.Server.Composition.Runtime.openConnection
                                (connectionString database)
                                database.MasterKey
                                PostgresFixture.ledgerKey
                                token

                        use runtime = configuredRuntime opened

                        Expect.equal runtime.BusinessTimeZone "Etc/UTC" "Stored calendar"

                        let viaContext = Collections.Concurrent.ConcurrentQueue<ActorId>()

                        let! context =
                            runtime.WithActor(
                                database.Fixture.Owner,
                                viaContext.Enqueue,
                                token,
                                fun actor -> Service.context actor () token
                            )

                        Expect.isOk context "The owner's context is admitted"

                        Expect.equal
                            (viaContext.ToArray() |> Array.distinct |> Array.length)
                            1
                            "The runtime reports the requester its context resolves"

                        let owner = database.Fixture.Owner
                        let tag = runtime.PrincipalTag owner
                        let _, issuer, subject = PrincipalKey.parts owner

                        let other =
                            PrincipalKey.human issuer (subject + "-other")
                            |> Result.defaultWith (fun _ -> failtest "Synthetic principal")

                        Expect.equal tag (runtime.PrincipalTag owner) "A principal keeps one tag"
                        Expect.equal tag.Length 22 "A 128-bit tag in unpadded base64url"

                        Expect.isTrue
                            (tag
                             |> Seq.forall (fun c ->
                                 Char.IsAsciiLetterOrDigit c || c = '-' || c = '_'))
                            "The tag is safe in any log"

                        Expect.notEqual
                            (runtime.PrincipalTag other)
                            tag
                            "Principals get distinct tags"

                        Expect.isFalse (tag.Contains subject) "The tag does not carry the subject"

                        let named address name =
                            runtime.ProviderSessionTag(Uri address, name)

                        let session = named "https://issuer.example/" "session"

                        Expect.isTrue
                            (session.Length = 64 && session |> Seq.forall Char.IsAsciiHexDigitLower)
                            "A provider session's tag has the form the store keeps"

                        Expect.equal
                            (List.distinct
                                [
                                    session
                                    named "https://issuer.example/" "session"
                                    named "https://issuer.example/" "other"
                                    named "https://other.example/" "session"
                                ])
                                .Length
                            3
                            "Only the same name at the same provider has the same tag"

                        let viaWrite = Collections.Concurrent.ConcurrentQueue<ActorId>()

                        let! result =
                            runtime.WithActor(
                                database.Fixture.Owner,
                                viaWrite.Enqueue,
                                token,
                                fun actor ->
                                    (ApprovedService.executeSubmission
                                        actor
                                        (((request
                                            (database.Fixture)
                                            (30)
                                            ("synthetic-hosting")
                                            (0L)
                                            "case.open"
                                            (ClaimGrind.TestSupport.Submissions.fields (
                                                RegistrationInput.values (registration)
                                            )))))
                                        (token))
                            )

                        let result =
                            result
                            |> Result.defaultWith (fun _ -> failtest "Expected admitted operation")

                        accepted result |> ignore

                        Expect.equal
                            (viaWrite.ToArray() |> Array.distinct)
                            (viaContext.ToArray() |> Array.distinct)
                            "The runtime reports the same requester once its write resolves it"

                        let! closed = runtime.Shutdown(TimeSpan.FromSeconds 1.)
                        Expect.equal closed ShutdownOutcome.Drained "Shutdown"

                        let! after =
                            runtime.WithActor(
                                database.Fixture.Owner,
                                ignore,
                                token,
                                fun actor -> (Service.context actor () token)
                            )

                        Expect.equal
                            after
                            (Error ActorAdmissionFailure.Stopping)
                            "InstallationCheck closed"
                    }))
            for name, change, expected in
                [
                    "absent schema",
                    "DROP SCHEMA claimgrind CASCADE",
                    ClaimGrind.Application.RuntimeOpenFault.SchemaMismatch
                    "missing baseline identity",
                    "DELETE FROM claimgrind.baseline_identity",
                    ClaimGrind.Application.RuntimeOpenFault.SchemaMismatch
                    "unknown baseline identity",
                    "UPDATE claimgrind.baseline_identity SET identifier='unknown'",
                    ClaimGrind.Application.RuntimeOpenFault.SchemaMismatch
                    "foreign",
                    "DROP SCHEMA claimgrind CASCADE;CREATE SCHEMA claimgrind;GRANT USAGE ON SCHEMA claimgrind TO claimgrind_runtime",
                    ClaimGrind.Application.RuntimeOpenFault.SchemaMismatch
                    "superuser",
                    "ALTER ROLE claimgrind_runtime SUPERUSER",
                    ClaimGrind.Application.RuntimeOpenFault.UnsafeRole
                    "owner",
                    "ALTER SCHEMA claimgrind OWNER TO claimgrind_runtime",
                    ClaimGrind.Application.RuntimeOpenFault.UnsafeRole
                    "missing installation",
                    "DELETE FROM claimgrind.installation",
                    ClaimGrind.Application.RuntimeOpenFault.InstallationInvalid
                    "zone",
                    "UPDATE claimgrind.installation SET business_time_zone='Invalid/Zone'",
                    ClaimGrind.Application.RuntimeOpenFault.InstallationInvalid
                    "head",
                    "UPDATE claimgrind.ledger_head SET sequence=1",
                    ClaimGrind.Application.RuntimeOpenFault.HeadMismatch
                ] do
                testCaseAsync
                    ($"typed runtime open refusal: {name}")
                    (run (fun database ->
                        task {
                            // Role and ownership changes are cluster-operator fault injection.
                            let source =
                                if name = "superuser" || name = "owner" then
                                    database.SuperuserSource
                                else
                                    database.OwnerSource

                            use! connection = source.OpenConnectionAsync()
                            let! _ = DatabaseSession.execute connection change [||] token

                            let! opened =
                                ClaimGrind.Server.Composition.Runtime.openConnection
                                    (connectionString database)
                                    database.MasterKey
                                    PostgresFixture.ledgerKey
                                    token

                            match opened with
                            | Error fault -> Expect.equal fault expected "Typed refusal"
                            | Ok runtime ->
                                runtime.Dispose()
                                failtest "Unexpected admission"
                        }))
            testCaseAsync
                "remote unverified transport and pre-cancellation have typed faults"
                (async {
                    use masterKey = PostgresFixture.newMasterKey ()

                    let! opened =
                        ClaimGrind.Server.Composition.Runtime.openConnection
                            "Host=remote.example;SSL Mode=Require"
                            masterKey
                            PostgresFixture.ledgerKey
                            token
                        |> Async.AwaitTask

                    Expect.equal
                        (opened |> Result.map (fun runtime -> runtime.Dispose()))
                        (Error ClaimGrind.Application.RuntimeOpenFault.InvalidTransport)
                        "Transport refused without connecting"

                    use cancelled = new CancellationTokenSource()
                    cancelled.Cancel()

                    use masterKey = PostgresFixture.newMasterKey ()

                    let! result =
                        ClaimGrind.Server.Composition.Runtime.openConnection
                            "Host=localhost"
                            masterKey
                            PostgresFixture.ledgerKey
                            cancelled.Token
                        |> Async.AwaitTask

                    Expect.equal
                        (result |> Result.map (fun runtime -> runtime.Dispose()))
                        (Error ClaimGrind.Application.RuntimeOpenFault.Cancelled)
                        "Cancellation surfaced"
                })
            testCaseAsync
                "expired drain bound preserves a real admitted transaction"
                (run (fun database ->
                    task {
                        let! _ = caseWorker database.Fixture

                        let! opened =
                            ClaimGrind.Server.Composition.Runtime.openConnection
                                (connectionString database)
                                database.MasterKey
                                PostgresFixture.ledgerKey
                                token

                        use runtime = configuredRuntime opened

                        use! holder = database.OwnerSource.OpenConnectionAsync()
                        use! transaction = holder.BeginTransactionAsync()
                        let! _ = Transactions.head holder token

                        let running =
                            call runtime database.Fixture.Owner (fun actor ->
                                (ApprovedService.executeSubmission
                                    actor
                                    (((request
                                        (database.Fixture)
                                        (40)
                                        ("synthetic-drain")
                                        (0L)
                                        "case.open"
                                        (ClaimGrind.TestSupport.Submissions.fields (
                                            RegistrationInput.values (registration)
                                        )))))
                                    (token)))

                        let deadline = DateTimeOffset.UtcNow.AddSeconds 3.
                        let mutable waiting = false
                        use! observer = database.RuntimeSource.OpenConnectionAsync()

                        while not waiting && DateTimeOffset.UtcNow < deadline do
                            let! rows =
                                DatabaseSession.rows
                                    observer
                                    "SELECT EXISTS(SELECT FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock')"
                                    [||]
                                    token

                            waiting <- DatabaseSession.value<bool> 0 rows.Head

                            if not waiting then
                                do! System.Threading.Tasks.Task.Delay 10

                        Expect.isTrue waiting "Admitted writer is waiting for the head"
                        let! shutdown = runtime.Shutdown(TimeSpan.Zero)
                        Expect.equal shutdown ShutdownOutcome.BoundExpired "Bound expires"
                        do! transaction.CommitAsync()
                        let! outcome = running
                        accepted outcome |> ignore

                        let! verified =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                None
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        Expect.equal
                            (match verified with
                             | VerificationResult.Verified(position, _) -> position.Sequence
                             | VerificationResult.Diverged finding ->
                                 failtestf "History diverged: %A" finding)
                            (CaseFixtures.sequence 4L)
                            "Owner root and two grants precede exactly one admitted transaction"
                    }))
            testCaseAsync "plain cursor positions survive runtime lifetimes" (run runtimeCursors)
        ]
