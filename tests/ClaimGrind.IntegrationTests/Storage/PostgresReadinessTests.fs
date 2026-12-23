module ClaimGrind.IntegrationTests.PostgresReadinessTests

open System
open System.Net
open System.Net.Sockets
open Expecto
open DotNet.Testcontainers.Builders
open ClaimGrind.TestSupport

let private waits () =
    let strategy = PostgresReadiness.strategy ()
    strategy, strategy.Build() |> Seq.toArray

let private unavailableProtocol () =
    task {
        let strategy, configured = waits ()
        configured[1].WithTimeout(TimeSpan.FromMilliseconds 500.) |> ignore

        let container =
            ContainerBuilder(PostgresBaseline.image ())
                .WithLabel("claimgrind.test", "readiness-refusal")
                .WithLabel("claimgrind.test-run", Guid.NewGuid().ToString("D"))
                .WithEntrypoint("sleep")
                .WithCommand("30")
                .WithWaitStrategy(strategy)
                .Build()

        try
            try
                do! container.StartAsync()
                failtest "A running container without PostgreSQL cannot be ready"
            with :? TimeoutException ->
                ()
        finally
            container.DisposeAsync().AsTask().GetAwaiter().GetResult()
    }

let private hostProtocol () =
    async {
        use listener = new TcpListener(IPAddress.Loopback, 0)
        listener.Start()
        let port = (listener.LocalEndpoint :?> IPEndPoint).Port

        let accept () =
            task {
                use! client = listener.AcceptTcpClientAsync()
                client.Close()
            }

        let first = accept ()
        use client = new TcpClient()
        do! client.ConnectAsync(IPAddress.Loopback, port) |> Async.AwaitTask
        do! first |> Async.AwaitTask
        let second = accept ()
        let settings = Npgsql.NpgsqlConnectionStringBuilder()
        settings.Host <- "127.0.0.1"
        settings.Port <- port
        settings.Username <- "synthetic"
        settings.Password <- "synthetic"
        settings.Pooling <- false
        settings.Timeout <- 1
        let! ready = PostgresReadiness.hostReady settings.ConnectionString |> Async.AwaitTask
        do! second |> Async.AwaitTask
        Expect.isFalse ready "TCP acceptance cannot stand in for a host PostgreSQL session"
    }

/// PostgreSQL listening only inside the container: the in-container check passes, and the host
/// forward accepts and drops every connection, as Docker Desktop's stalled forwards do.
let private forwardStalled (builder: Testcontainers.PostgreSql.PostgreSqlBuilder) =
    builder.WithCommand("-c", "listen_addresses=localhost")

/// Starts containers from a sequence of builds through the fixture's start path, counting builds.
let private startSequence (builds: (unit -> Testcontainers.PostgreSql.PostgreSqlContainer) list) =
    task {
        let remaining = Collections.Generic.Queue(builds)
        let mutable built = 0

        let! outcome =
            task {
                try
                    let! container, replaced =
                        PostgresFixture.startReady (fun () ->
                            built <- built + 1
                            Threading.Tasks.Task.FromResult(remaining.Dequeue () ()))

                    do! container.DisposeAsync().AsTask()
                    return Ok(List.length replaced)
                with error ->
                    return Error error
            }

        return built, outcome
    }

let private stalledForwardReplaced () =
    task {
        let! built, outcome =
            startSequence
                [
                    fun () -> PostgresFixture.configured forwardStalled
                    fun () -> PostgresFixture.configured id
                ]

        Expect.equal built 2 "The stalled container is replaced once"
        Expect.equal outcome (Ok 1) "The replacement becomes ready and the replacement is reported"
    }

let private stalledForwardBounded () =
    task {
        let! built, outcome =
            startSequence (List.replicate 4 (fun () -> PostgresFixture.configured forwardStalled))

        Expect.equal built 3 "A forward that stays stalled is replaced at most twice"

        match outcome with
        | Error(:? TimeoutException) -> ()
        | other -> failtestf "The last stalled start fails with its timeout: %A" other
    }

/// The replacement starts on the volume its stalled predecessor initialized.
let private stalledSeedReplaced () =
    task {
        let mutable built = 0

        let! volume =
            PostgresFixture.createSeedWith (fun volume ->
                built <- built + 1

                PostgresFixture.seedContainer (if built = 1 then forwardStalled else id) volume)

        do! volume.DisposeAsync().AsTask()
        Expect.equal built 2 "The stalled seed is replaced once, and the replacement completes it"
    }

let private otherFailureNotReplaced () =
    task {
        let! built, outcome =
            startSequence
                [
                    fun () ->
                        // PostgreSQL never runs, so readiness times out before any host-path check.
                        // The PostgreSQL builder appends its own server arguments to the command, so
                        // the shell ignores them as positional parameters and the container stays up.
                        PostgresFixture.configured (fun builder ->
                            builder
                                .WithEntrypoint("sh", "-c", "exec sleep 30", "sh")
                                .WithWaitStrategy(
                                    Wait
                                        .ForUnixContainer()
                                        .UntilCommandIsCompleted(
                                            [| "pg_isready"; "--host"; "localhost" |],
                                            fun wait ->
                                                wait
                                                    .WithInterval(TimeSpan.FromMilliseconds 250.)
                                                    .WithTimeout(TimeSpan.FromSeconds 2.)
                                                |> ignore
                                        )
                                ))
                    fun () -> PostgresFixture.configured id
                ]

        Expect.equal built 1 "A readiness timeout before the host path is not replaced"

        match outcome with
        | Error(:? TimeoutException) -> ()
        | other -> failtestf "The protocol timeout is reported: %A" other
    }

[<Tests>]
let tests =
    testList
        "PostgreSQL readiness"
        [
            testCase
                "protocol mapped-port and authenticated host checks retain bounded polling"
                (fun () ->
                    let _, configured = waits ()

                    Expect.equal
                        configured.Length
                        4
                        "Running container plus three readiness checks"

                    for wait in configured[1..] do
                        Expect.equal wait.Interval (TimeSpan.FromMilliseconds 250.) "Poll promptly"

                    Expect.equal
                        configured[1].Timeout
                        (TimeSpan.FromSeconds 60.)
                        "Protocol deadline"

                    Expect.equal
                        configured[2].Timeout
                        (TimeSpan.FromSeconds(
                            float (Npgsql.NpgsqlConnectionStringBuilder().Timeout)
                        ))
                        "Mapped-port deadline retains the connection timeout"

                    Expect.equal
                        configured[3].Timeout
                        configured[2].Timeout
                        "Host authentication keeps the same deadline")
            testCaseAsync "a TCP-only listener cannot report PostgreSQL ready" (hostProtocol ())
            testCaseAsync
                "running container without PostgreSQL times out"
                (async { do! unavailableProtocol () |> Async.AwaitTask })
            testCaseAsync
                "a container whose host forward stalls is replaced"
                (async { do! stalledForwardReplaced () |> Async.AwaitTask })
            testCaseAsync
                "a host forward that stays stalled is replaced at most twice"
                (async { do! stalledForwardBounded () |> Async.AwaitTask })
            testCaseAsync
                "a stalled seed container is replaced on the volume it initialized"
                (async { do! stalledSeedReplaced () |> Async.AwaitTask })
            testCaseAsync
                "a readiness timeout before the host path is not replaced"
                (async { do! otherFailureNotReplaced () |> Async.AwaitTask })
        ]
