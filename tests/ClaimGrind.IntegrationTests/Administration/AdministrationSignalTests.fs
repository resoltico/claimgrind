module ClaimGrind.IntegrationTests.AdministrationSignalTests

open System
open System.Threading
open Microsoft.Extensions.Logging
open Npgsql
open System.IO
open System.Diagnostics
open System.Text.Json
open System.Threading.Tasks
open Expecto
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.IntegrationTests.VerificationSupport

let private signalled () =
    task {
        let! database = PostgresFixture.create ()
        let directory = PrivateTestPaths.newPrivateDirectory "claimgrind-owner-signals-"
        let mutable complete = false

        try
            let! _ = ClaimGrind.TestSupport.StoreFixtures.bootstrap database.Fixture

            let configuration =
                typeof<Administration>
                    .Assembly
                    .GetCustomAttributes(typeof<Reflection.AssemblyConfigurationAttribute>, false)
                |> Array.exactlyOne
                |> unbox<Reflection.AssemblyConfigurationAttribute>
                |> _.Configuration

            let! binary =
                AdministrationProcess.publishConfiguration
                    configuration
                    (Path.Combine(directory, "published"))

            let connection =
                AdministrationProcess.privateText
                    directory
                    "connection"
                    (PostgresFixture.adminConnectionString database)

            let! _ =
                AdministrationProcess.invoke binary connection database.DataKeyFile [ "status" ] 0

            let! checkpoint =
                LedgerAdministration.head database.AdminSource database.MasterKey token

            let checkpointFile =
                AdministrationProcess.privateText
                    directory
                    "checkpoint"
                    (System.Text.Encoding.UTF8.GetString(
                        ClaimGrind.RecordFormat.CheckpointRecord.encode checkpoint
                    ))

            let config =
                AdministrationProcess.start
                    [
                        binary
                        "rebuild"
                        "--checkpoint"
                        checkpointFile
                        "--pause-generation"
                        "1"
                        "--pause-id"
                        "10000000-0000-4000-8000-000000000099"
                    ]

            AdministrationProcess.configure config connection database.DataKeyFile
            let! _, refusal, quiet = AdministrationProcess.execute config
            use refusalDocument = JsonDocument.Parse refusal

            Expect.equal
                (refusalDocument.RootElement.GetProperty("fault").GetString())
                "MAINTENANCE_REQUIRED"
                "Expected owner refusal"

            Expect.equal quiet "" "Business refusal is not a storage diagnostic"

            // lock_timeout bounds the acquire's wait: a signal that reaches the child late may lose
            // to it, and the correct outcome is then UNAVAILABLE. Such an attempt is discarded.
            let lateAfter = TimeSpan.FromSeconds 4.

            let lockTimeout =
                TimeSpan.FromMilliseconds(float Transactions.timeouts.LockMilliseconds)

            let signalOnce signal (delay: TimeSpan) =
                task {
                    let! before =
                        InstallationStatus.read database.AdminSource database.MasterKey token

                    use! holder = database.OwnerSource.OpenConnectionAsync()
                    use! held = holder.BeginTransactionAsync()
                    let! _ = Transactions.head holder token

                    let config =
                        AdministrationProcess.start
                            [
                                binary
                                "maintenance"
                                "acquire"
                                (before.Maintenance.Generation.ToString(
                                    Globalization.CultureInfo.InvariantCulture
                                ))
                                "10000000-0000-4000-8000-000000000099"
                            ]

                    AdministrationProcess.configure config connection database.DataKeyFile

                    use child =
                        Process.Start(config)
                        |> Option.ofObj
                        |> Option.defaultWith (fun () -> failtest "Owner process did not start")

                    let output = child.StandardOutput.ReadToEndAsync()
                    let errors = child.StandardError.ReadToEndAsync()

                    try
                        use! monitor = database.SuperuserSource.OpenConnectionAsync()
                        let timer = Stopwatch.StartNew()
                        // How long the child had already waited when the wait was first seen.
                        let mutable waited = None

                        while waited.IsNone && timer.Elapsed < TimeSpan.FromSeconds 10. do
                            let! rows =
                                DatabaseSession.rows
                                    monitor
                                    "SELECT EXTRACT(EPOCH FROM clock_timestamp()-query_start)::float8 FROM pg_stat_activity WHERE wait_event_type='Lock' AND query LIKE '%claimgrind.lock_ledger_head()%'"
                                    [||]
                                    token

                            match rows with
                            | row :: _ ->
                                waited <-
                                    Some(TimeSpan.FromSeconds(DatabaseSession.value<float> 0 row))
                            | [] -> do! Task.Delay 20

                        let waited =
                            waited
                            |> Option.defaultWith (fun () ->
                                failtest "The published command reached real work before COMMIT")

                        let sinceSeen = Stopwatch.StartNew()

                        if delay > TimeSpan.Zero then
                            do! Task.Delay delay

                        let kill = ProcessStartInfo("/bin/kill", UseShellExecute = false)
                        kill.ArgumentList.Add("-" + signal)
                        kill.ArgumentList.Add(string child.Id)

                        use sender =
                            Process.Start(kill)
                            |> Option.ofObj
                            |> Option.defaultWith (fun () -> failtest "Signal sender did not start")

                        do! sender.WaitForExitAsync()
                        let sentAfterWait = waited + sinceSeen.Elapsed
                        do! child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 15.)
                        let! output = output
                        let! errors = errors
                        do! held.RollbackAsync()

                        let! status =
                            InstallationStatus.read database.AdminSource database.MasterKey token

                        Expect.isFalse
                            status.Maintenance.Active
                            "No mutation committed before the reply"

                        let! positive =
                            RegisterMaintenanceStore.change
                                database.AdminSource
                                database.MasterKey
                                (MaintenanceChange.Acquire(
                                    before.Maintenance.Generation,
                                    System.Guid.Parse "10000000-0000-4000-8000-000000000099"
                                ))
                                token

                        Expect.isTrue
                            positive.State.Active
                            "Locks and connections are independently reusable"

                        let! _ =
                            RegisterMaintenanceStore.change
                                database.AdminSource
                                database.MasterKey
                                (MaintenanceChange.Resume(positive.State.Handle |> Option.get))
                                token

                        let fault =
                            match output.Split('\n', StringSplitOptions.RemoveEmptyEntries) with
                            | [| line |] ->
                                use reply = JsonDocument.Parse line

                                reply.RootElement.GetProperty("fault").GetString()
                                |> Option.ofObj
                                |> Option.defaultValue ""
                            | lines ->
                                failtestf "One reply after awaited cleanup, got %d" lines.Length

                        return
                            {|
                                SentAfterWait = sentAfterWait
                                Delivered = sender.ExitCode = 0
                                ExitCode = child.ExitCode
                                Fault = fault
                                Errors = errors
                            |}
                    finally
                        if not child.HasExited then
                            child.Kill(true)
                }

            /// Signals until one reaches the child well inside the lock timeout, at most 3 times;
            /// `delays` holds back the signal of the first attempts. Returns the timely attempt
            /// and the discarded ones.
            let deliver signal (delays: TimeSpan list) =
                let rec attempt number discarded =
                    task {
                        let delay =
                            delays |> List.tryItem (number - 1) |> Option.defaultValue TimeSpan.Zero

                        let! result = signalOnce signal delay

                        if result.SentAfterWait < lateAfter then
                            return result, List.rev discarded
                        else
                            printfn
                                "SIG%s reached the owner process %.0f ms after its lock wait began; discarding attempt %d of 3 (%s)"
                                signal
                                result.SentAfterWait.TotalMilliseconds
                                number
                                result.Fault

                            if number = 3 then
                                return
                                    failtestf
                                        "SIG%s never reached the owner process within %A"
                                        signal
                                        lateAfter
                            else
                                return! attempt (number + 1) (result :: discarded)
                    }

                attempt 1 []

            let expectCancelled
                signal
                (result:
                    {|
                        SentAfterWait: TimeSpan
                        Delivered: bool
                        ExitCode: int
                        Fault: string
                        Errors: string
                    |})
                =
                Expect.isTrue result.Delivered "Applicable POSIX signal delivered"
                Expect.equal result.ExitCode 3 "Definite cancellation uses the public failed exit"

                Expect.equal
                    result.Fault
                    "CANCELLED"
                    $"Pre-dispatch cancellation is not outcome unknown (SIG{signal} sent {result.SentAfterWait.TotalMilliseconds:F0} ms after the lock wait began; stderr: {result.Errors})"

                AdministrationProcess.requireDiagnostics result.Errors

                Expect.isGreaterThan
                    result.Errors.Length
                    0
                    "The production sink reports the cancelled storage attempt"

            for signal in [ "INT"; "TERM" ] do
                let! result, _ = deliver signal []
                expectCancelled signal result

            // Negative control: a first signal held back past the lock timeout is discarded, its
            // outcome is the retryable UNAVAILABLE, and the retry is cancelled as usual.
            let! retried, discarded =
                deliver "INT" [ lockTimeout + TimeSpan.FromMilliseconds 500. ]

            match discarded with
            | [ late ] ->
                Expect.isGreaterThanOrEqual
                    late.SentAfterWait
                    lockTimeout
                    "The held-back signal came after the lock timeout"

                Expect.equal late.ExitCode 3 "A lock timeout uses the public failed exit"

                Expect.equal
                    late.Fault
                    "UNAVAILABLE"
                    $"A signal after the lock timeout finds UNAVAILABLE (stderr: {late.Errors})"
            | other -> failtestf "Exactly the held-back attempt is discarded: %A" other

            expectCancelled "INT" retried

            complete <- true
        finally
            database.Fixture.Dispose()

            if complete then
                Directory.Delete(directory, true)
    }

type private CommitCancellationLogger(onCommit: unit -> unit) =
    interface ILogger with
        member _.IsEnabled _ = true

        member _.BeginScope<'TState when 'TState: not null>(_: 'TState) =
            { new IDisposable with
                member _.Dispose() = ()
            }

        member _.Log<'TState>
            (
                _: LogLevel,
                event: EventId,
                _: 'TState,
                _: exn | null,
                _: Func<'TState, exn | null, string>
            ) =
            if event.Name = "CommittedTransaction" then
                onCommit ()

let private confirmedCleanup () =
    task {
        let! database = PostgresFixture.create ()

        try
            let! _ = ClaimGrind.TestSupport.StoreFixtures.bootstrap database.Fixture
            use cancellation = new CancellationTokenSource()

            let mutable confirmedBeforeReturn = false

            use factory =
                { new ILoggerFactory with
                    member _.AddProvider _ = ()

                    member _.CreateLogger _ =
                        CommitCancellationLogger(fun () ->
                            confirmedBeforeReturn <- true
                            cancellation.Cancel())
                        :> ILogger

                    member _.Dispose() = ()
                }

            let builder =
                NpgsqlDataSourceBuilder(PostgresFixture.adminConnectionString database)

            builder.UseLoggerFactory factory |> ignore
            use source = builder.Build()
            // Npgsql emits CommittedTransaction after awaiting the server's COMMIT response.
            // https://github.com/npgsql/npgsql/blob/v11.0.0/src/Npgsql/NpgsqlTransaction.cs#L164-L165
            let! confirmed =
                RegisterMaintenanceStore.change
                    source
                    database.MasterKey
                    (MaintenanceChange.Acquire(
                        0L,
                        System.Guid.Parse "10000000-0000-4000-8000-000000000099"
                    ))
                    cancellation.Token

            Expect.isTrue
                confirmedBeforeReturn
                "The actual admin command is cancelled after provider confirmation, before returning"

            Expect.isTrue
                cancellation.IsCancellationRequested
                "The command token really was cancelled"

            Expect.isTrue
                confirmed.State.Active
                "Confirmed administrative success is not converted into cancellation or uncertainty"

            use cancellation = new CancellationTokenSource()

            use administration =
                new Administration(
                    PostgresFixture.adminConnectionString database,
                    ClaimGrind.Wire.BuildIdentity.current.Version,
                    database.MasterKey,
                    PostgresFixture.ledgerKey
                )

            let! report =
                administration.Maintenance(
                    (MaintenanceChange.Acquire(
                        0L,
                        System.Guid.Parse "10000000-0000-4000-8000-000000000099"
                    )),
                    cancellation.Token
                )
            // Cancellation is deliberately after the actual public admin API confirmed COMMIT,
            // and before owner disposal. It cannot retrospectively replace the accepted report.
            cancellation.Cancel()
            (administration :> IDisposable).Dispose()

            Expect.isTrue
                cancellation.IsCancellationRequested
                "Real command token cancelled after confirmed admin success"

            Expect.isTrue
                report.State.Active
                "Confirmed administrative report survives late cancellation and disposal"

            use independent =
                new Administration(
                    PostgresFixture.adminConnectionString database,
                    ClaimGrind.Wire.BuildIdentity.current.Version,
                    database.MasterKey,
                    PostgresFixture.ledgerKey
                )

            let! status = independent.Status token

            Expect.isTrue
                status.Maintenance.Active
                "Independent owner connection confirms the actual committed mutation"
        finally
            database.Fixture.Dispose()
    }

[<Tests>]
let tests =
    testList
        "published administration signals"
        [
            testCaseAsync
                "confirmed administrative commit survives late cancellation and owner disposal"
                (async { do! confirmedCleanup () |> Async.AwaitTask })
            testCaseAsync
                "SIGINT and SIGTERM cancel blocked owner work and await cleanup"
                (async { do! signalled () |> Async.AwaitTask })
        ]
