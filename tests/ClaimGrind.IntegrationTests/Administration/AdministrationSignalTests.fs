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

/// This process's SIGINT disposition. A child inherits an ignored SIGINT: a non-interactive shell
/// starts background jobs that way, and the owner command then rightly never sees the signal. The
/// handler is the first field of `struct sigaction` on macOS and glibc; the rest stays as saved.
module private InterruptDisposition =
    [<System.Runtime.InteropServices.DllImport("libc", EntryPoint = "sigaction", SetLastError = true)>]
    extern int private readAction(int signal, nativeint action, byte[] previous)

    [<System.Runtime.InteropServices.DllImport("libc", EntryPoint = "sigaction", SetLastError = true)>]
    extern int private writeAction(int signal, byte[] action, nativeint previous)

    let private interrupt = 2
    let private size = 256
    let private ignore' = 1n

    let private read () =
        let saved = Array.zeroCreate<byte> size

        if readAction (interrupt, 0n, saved) <> 0 then
            failtest "sigaction could not read the SIGINT disposition"

        saved

    let private handler (action: byte array) =
        BitConverter.ToInt64(action, 0) |> nativeint

    let private write (action: byte array) =
        if writeAction (interrupt, action, 0n) <> 0 then
            failtest "sigaction could not set the SIGINT disposition"

    let private only (target: nativeint) =
        let action = Array.zeroCreate<byte> size
        BitConverter.TryWriteBytes(Span<byte>(action, 0, 8), int64 target) |> ignore
        action

    /// Gives children the default SIGINT when this process ignores it; changes nothing otherwise.
    let admit () =
        if handler (read ()) = ignore' then
            write (only 0n)

    /// Ignores SIGINT here, as a background job does; returns what to restore.
    let ignoreHere () =
        let saved = read ()
        write (only ignore')
        saved

    let restore saved = write saved

/// A loopback path to the database that, once armed, holds each new connection for a while before
/// relaying it. PostgreSQL cancels a statement through a new connection, so an armed link delivers a
/// cancellation late while the session it cancels keeps running. It relays bytes unread.
type private HeldLink(host: string, port: int, hold: TimeSpan) =
    let listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
    let stopping = new CancellationTokenSource()
    let mutable armed = false

    let pump (source: System.Net.Sockets.NetworkStream) (target: System.Net.Sockets.NetworkStream) =
        task {
            try
                do! source.CopyToAsync(target, stopping.Token)
            finally
                target.Socket.Shutdown System.Net.Sockets.SocketShutdown.Send
        }

    let serve (client: System.Net.Sockets.TcpClient) =
        task {
            use client = client

            try
                if Volatile.Read &armed then
                    do! Task.Delay(hold, stopping.Token)

                use upstream = new System.Net.Sockets.TcpClient()
                do! upstream.ConnectAsync(host, port, stopping.Token)
                use fromClient = client.GetStream()
                use toServer = upstream.GetStream()
                let! _ = Task.WhenAll(pump fromClient toServer, pump toServer fromClient)
                ()
            with _ ->
                ()
        }
        |> ignore

    do
        listener.Start()

        task {
            try
                while true do
                    let! client = listener.AcceptTcpClientAsync stopping.Token
                    serve client
            with _ ->
                ()
        }
        |> ignore

    member _.Port = (listener.LocalEndpoint :?> System.Net.IPEndPoint).Port
    member _.Arm() = Volatile.Write(&armed, true)
    member _.Disarm() = Volatile.Write(&armed, false)

    interface IDisposable with
        member _.Dispose() =
            stopping.Cancel()
            listener.Stop()
            stopping.Dispose()

let private signalled () =
    task {
        // The children below must be able to see SIGINT whatever this process inherited.
        InterruptDisposition.admit ()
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
            let lockTimeout =
                TimeSpan.FromMilliseconds(float Transactions.timeouts.LockMilliseconds)

            // The child's connection may run through a link that delivers its cancellation late.
            let direct =
                NpgsqlConnectionStringBuilder(PostgresFixture.adminConnectionString database)

            use link =
                new HeldLink(
                    direct.Host |> nonNull,
                    direct.Port,
                    lockTimeout + TimeSpan.FromSeconds 1.
                )

            let linked =
                AdministrationProcess.privateText
                    directory
                    "linked-connection"
                    (NpgsqlConnectionStringBuilder(
                        direct.ConnectionString,
                        Host = "127.0.0.1",
                        Port = link.Port
                    ))
                        .ConnectionString

            /// How the server ended a backend's lock wait, from its own log: the cause it names and the
            /// time from the statement's start, both on the server's clock. Absent when the server
            /// logged no cancellation for that backend.
            let waitEnd (pid: int) (statementStart: DateTime) (since: DateTime) =
                // The log cuts its times to whole milliseconds. With the start cut the same way, a
                // wait never seems shorter than its whole milliseconds.
                let statementStart =
                    statementStart.AddTicks(-(statementStart.Ticks % TimeSpan.TicksPerMillisecond))

                task {
                    let marker = $" [{pid}] ERROR:  canceling statement due to "
                    let timer = Stopwatch.StartNew()
                    let mutable found = None

                    // The container's log may trail the reply by a moment.
                    while found.IsNone && timer.Elapsed < TimeSpan.FromSeconds 5. do
                        let! logs =
                            database.Container.GetLogsAsync(
                                since,
                                DateTime.UtcNow.AddMinutes 1.,
                                false,
                                token
                            )

                        let struct (standard, errors) = logs

                        found <-
                            (standard + "\n" + errors).Split('\n')
                            |> Array.tryFind (fun line ->
                                line.Contains(marker, StringComparison.Ordinal))

                        if found.IsNone then
                            do! Task.Delay 100

                    return
                        found
                        |> Option.map (fun line ->
                            let at = line.IndexOf(marker, StringComparison.Ordinal)
                            let stamp = line.Substring(0, at)

                            let logged =
                                match
                                    DateTime.TryParseExact(
                                        stamp,
                                        "yyyy-MM-dd HH:mm:ss.fff 'UTC'",
                                        Globalization.CultureInfo.InvariantCulture,
                                        Globalization.DateTimeStyles.AdjustToUniversal
                                        ||| Globalization.DateTimeStyles.AssumeUniversal
                                    )
                                with
                                | true, value -> value
                                | false, _ -> failtestf "Unreadable server log time: %s" line

                            line.Substring(at + marker.Length).Trim(), logged - statementStart)
                }

            /// Signals the owner process during its lock wait, or with `held`, never: it waits for the
            /// process to answer by itself. The wait's cause and length come from the server alone.
            let signalThrough connection (late: bool) (held: bool) signal (delay: TimeSpan) =
                task {
                    let since = DateTime.UtcNow.AddSeconds -5.

                    let! before =
                        InstallationStatus.read database.AdminSource database.MasterKey token

                    use! holder = database.OwnerSource.OpenConnectionAsync()
                    use! holding = holder.BeginTransactionAsync()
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
                        // The child's backend and when its statement began, on the server's clock.
                        let mutable backend = None

                        while waited.IsNone && timer.Elapsed < TimeSpan.FromSeconds 10. do
                            let! rows =
                                DatabaseSession.rows
                                    monitor
                                    "SELECT EXTRACT(EPOCH FROM clock_timestamp()-query_start)::float8, pid, EXTRACT(EPOCH FROM query_start)::float8 FROM pg_stat_activity WHERE wait_event_type='Lock' AND query LIKE '%claimgrind.lock_ledger_head()%'"
                                    [||]
                                    token

                            match rows with
                            | row :: _ ->
                                waited <-
                                    Some(TimeSpan.FromSeconds(DatabaseSession.value<float> 0 row))

                                backend <-
                                    Some(
                                        DatabaseSession.value<int> 1 row,
                                        DateTime.UnixEpoch.AddSeconds(
                                            DatabaseSession.value<float> 2 row
                                        )
                                    )
                            | [] -> do! Task.Delay 20

                        let waited =
                            waited
                            |> Option.defaultWith (fun () ->
                                failtest "The published command reached real work before COMMIT")

                        let pid, statementStart = backend |> Option.get
                        let sinceSeen = Stopwatch.StartNew()

                        if delay > TimeSpan.Zero then
                            do! Task.Delay delay

                        if late then
                            link.Arm()

                        let! delivered =
                            task {
                                if held then
                                    return false
                                else
                                    let kill =
                                        ProcessStartInfo("/bin/kill", UseShellExecute = false)

                                    kill.ArgumentList.Add("-" + signal)
                                    kill.ArgumentList.Add(string child.Id)

                                    use sender =
                                        Process.Start(kill)
                                        |> Option.ofObj
                                        |> Option.defaultWith (fun () ->
                                            failtest "Signal sender did not start")

                                    do! sender.WaitForExitAsync()
                                    return sender.ExitCode = 0
                            }

                        let sentAfterWait = waited + sinceSeen.Elapsed
                        do! child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 15.)

                        // Asked at once: does the server still wait for the lock?
                        let! waiting =
                            DatabaseSession.rows
                                monitor
                                $"SELECT 1 FROM pg_stat_activity WHERE wait_event_type='Lock' AND pid={pid}"
                                [||]
                                token

                        link.Disarm()
                        let! output = output
                        let! errors = errors
                        do! holding.RollbackAsync()
                        let! ended = waitEnd pid statementStart since

                        let! status =
                            InstallationStatus.read database.AdminSource database.MasterKey token

                        Expect.isFalse
                            status.Maintenance.Active
                            "No mutation committed before the reply"

                        let! positive =
                            MaintenanceChanges.change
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
                            MaintenanceChanges.change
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
                                AnsweredFirst = not (List.isEmpty waiting)
                                Delivered = delivered
                                ExitCode = child.ExitCode
                                Fault = fault
                                Errors = errors
                                WaitEnd = ended
                            |}
                    finally
                        link.Disarm()

                        if not child.HasExited then
                            child.Kill(true)
                }

            let signalOnce = signalThrough connection false false

            /// Signals until the cancellation, not the lock timeout, ends the server's wait, at
            /// most 3 times. Which one won is the server's own record, so a child the host delays
            /// past the lock timeout is discarded whatever it answered. Three discards are a
            /// failure: a command that no longer cancels on a signal would always lose that race.
            let deliver signal =
                let rec attempt number =
                    task {
                        let! result = signalOnce signal TimeSpan.Zero

                        match result.WaitEnd with
                        | Some(cause, _) when cause = "user request" -> return result
                        | ended ->
                            printfn
                                "SIG%s sent %.0f ms into the lock wait did not end it (server: %A, reply %s); discarding attempt %d of 3"
                                signal
                                result.SentAfterWait.TotalMilliseconds
                                ended
                                result.Fault
                                number

                            if number = 3 then
                                return
                                    failtestf
                                        "Inconclusive: in 3 attempts SIG%s never ended the lock wait before the lock timeout"
                                        signal
                            else
                                return! attempt (number + 1)
                    }

                attempt 1

            let expectAnswered
                signal
                (result:
                    {|
                        SentAfterWait: TimeSpan
                        AnsweredFirst: bool
                        Delivered: bool
                        ExitCode: int
                        Fault: string
                        Errors: string
                        WaitEnd: (string * TimeSpan) option
                    |})
                =
                Expect.isTrue result.Delivered "Applicable POSIX signal delivered"
                Expect.equal result.ExitCode 3 "Definite cancellation uses the public failed exit"

                Expect.equal
                    result.Fault
                    "CANCELLED"
                    $"Pre-dispatch cancellation is not outcome unknown (SIG{signal} sent {result.SentAfterWait.TotalMilliseconds:F0} ms after the lock wait began; stderr: {result.Errors})"

                AdministrationProcess.requireDiagnostics result.Errors

            let expectCancelled signal result =
                expectAnswered signal result

                Expect.isGreaterThan
                    result.Errors.Length
                    0
                    "The production sink reports the cancelled storage attempt"

            for signal in [ "INT"; "TERM" ] do
                let! result = deliver signal
                expectCancelled signal result

            // A test host started as a background job ignores SIGINT, and so would its children;
            // the preparation above makes the child see it all the same.
            let ignored = InterruptDisposition.ignoreHere ()

            try
                InterruptDisposition.admit ()
                let! result = deliver "INT"
                expectCancelled "INT" result
            finally
                InterruptDisposition.restore ignored

            // Negative control: with no signal the lock timeout ends the wait, on the server's
            // clock no sooner than lock_timeout, and the outcome is the retryable UNAVAILABLE.
            let! unsignalled = signalThrough connection false true "INT" TimeSpan.Zero
            Expect.isFalse unsignalled.Delivered "No signal was sent"

            match unsignalled.WaitEnd with
            | Some(cause, waited) ->
                Expect.equal cause "lock timeout" "The server's lock timeout ended the wait"

                Expect.isGreaterThanOrEqual
                    waited
                    lockTimeout
                    "The server waited the whole lock timeout"
            | None -> failtest "The server logged no end of the lock wait"

            Expect.equal unsignalled.ExitCode 3 "A lock timeout uses the public failed exit"

            Expect.equal
                unsignalled.Fault
                "UNAVAILABLE"
                $"An unsignalled lock wait finds UNAVAILABLE (stderr: {unsignalled.Errors})"

            // The cancellation would reach the database only after the lock timeout. The process
            // answers all the same, while the server still waits: that order, not a duration, shows
            // that it does not wait for the server. An attempt that a busy host delays past the lock
            // timeout shows nothing and is repeated, at most 3 times. A command that waited for the
            // server would never answer first.
            let answerFirst () =
                let rec attempt number =
                    task {
                        let! result = signalThrough linked true false "INT" TimeSpan.Zero

                        if result.AnsweredFirst || number = 3 then
                            return result
                        else
                            printfn
                                "SIGINT sent %.0f ms into the lock wait was answered after it; discarding attempt %d of 3"
                                result.SentAfterWait.TotalMilliseconds
                                number

                            return! attempt (number + 1)
                    }

                attempt 1

            let! delivered = answerFirst ()

            Expect.isTrue
                delivered.AnsweredFirst
                "Ctrl-C answers while the server still waits for the lock"

            // The provider never got to report the storage attempt: the process answered first.
            expectAnswered "INT" delivered

            // A COMMIT is sent and its answer never comes: the proxy holds it until the test ends. The
            // process answers Ctrl-C all the same, and since the commit may have landed, the answer is
            // that the outcome is unknown.
            let! before = InstallationStatus.read database.AdminSource database.MasterKey token

            use commitProxy =
                new CommitProxy.Proxy(
                    direct.Host |> nonNull,
                    direct.Port,
                    CommitProxy.Drop.HoldAfterCommit,
                    allowReconnect = true
                )

            let held =
                AdministrationProcess.privateText
                    directory
                    "held-connection"
                    (NpgsqlConnectionStringBuilder(
                        direct.ConnectionString,
                        Host = "127.0.0.1",
                        Port = commitProxy.Port,
                        SslMode = SslMode.Disable,
                        GssEncryptionMode = GssEncryptionMode.Disable
                    ))
                        .ConnectionString

            let acquire =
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

            AdministrationProcess.configure acquire held database.DataKeyFile

            use committing =
                Process.Start(acquire)
                |> Option.ofObj
                |> Option.defaultWith (fun () -> failtest "Owner process did not start")

            let output = committing.StandardOutput.ReadToEndAsync()
            let errors = committing.StandardError.ReadToEndAsync()

            try
                do! commitProxy.Intercepted.WaitAsync(TimeSpan.FromSeconds 30.)
                let kill = ProcessStartInfo("/bin/kill", UseShellExecute = false)
                kill.ArgumentList.Add "-INT"
                kill.ArgumentList.Add(string committing.Id)

                use sender =
                    Process.Start(kill)
                    |> Option.ofObj
                    |> Option.defaultWith (fun () -> failtest "Signal sender did not start")

                do! sender.WaitForExitAsync()
                do! committing.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 15.)
                let! output = output
                let! errors = errors

                Expect.equal
                    committing.ExitCode
                    (ClaimGrind.CommandLine.ExitCode.value
                        ClaimGrind.CommandLine.ExitCode.OutcomeUnknown)
                    $"A commit without its answer is unknown after Ctrl-C (stdout: {output}; stderr: {errors})"

                use reply = JsonDocument.Parse output

                Expect.equal
                    (reply.RootElement.GetProperty("kind").GetString())
                    "OUTCOME_UNKNOWN"
                    "The reply never claims the held commit was cancelled"

                let! status = InstallationStatus.read database.AdminSource database.MasterKey token
                Expect.isTrue status.Maintenance.Active "The held commit did land"

                let! _ =
                    MaintenanceChanges.change
                        database.AdminSource
                        database.MasterKey
                        (MaintenanceChange.Resume(status.Maintenance.Handle |> Option.get))
                        token

                ()
            finally
                if not committing.HasExited then
                    committing.Kill(true)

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
                MaintenanceChanges.change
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
