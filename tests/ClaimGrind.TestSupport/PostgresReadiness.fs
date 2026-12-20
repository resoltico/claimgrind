module ClaimGrind.TestSupport.PostgresReadiness

open System
open System.Threading
open DotNet.Testcontainers.Configurations
open DotNet.Testcontainers.Builders
open Npgsql
open Testcontainers.PostgreSql

/// Every host-path readiness attempt per container: which check, when after the first attempt,
/// how long it took and how it ended. Written when readiness fails, so an intermittent stall
/// names the check and the error behind it.
module Attempts =
    let private recorded =
        Collections.Concurrent.ConcurrentDictionary<
            string,
            Diagnostics.Stopwatch * Collections.Concurrent.ConcurrentQueue<string>
         >()

    let rec private describe (error: exn) =
        match error with
        | :? Net.Sockets.SocketException as socket -> $"SocketException({socket.SocketErrorCode})"
        | :? PostgresException as postgres -> $"PostgresException({postgres.SqlState})"
        | error ->
            match error.InnerException with
            | null -> error.GetType().Name
            | inner -> error.GetType().Name + "<" + describe inner + ">"

    let record (container: string) check (attempt: unit -> Threading.Tasks.Task<bool>) =
        task {
            let clock, entries =
                recorded.GetOrAdd(
                    container,
                    fun _ ->
                        Diagnostics.Stopwatch.StartNew(), Collections.Concurrent.ConcurrentQueue()
                )

            let started = clock.Elapsed
            let timer = Diagnostics.Stopwatch.StartNew()

            let! outcome =
                task {
                    try
                        let! ready = attempt ()
                        return if ready then Ok() else Error "NOT_READY"
                    with error ->
                        return Error(describe error)
                }

            entries.Enqueue(
                sprintf
                    "%s at=+%.0fms took=%.0fms %s"
                    check
                    started.TotalMilliseconds
                    timer.Elapsed.TotalMilliseconds
                    (match outcome with
                     | Ok() -> "ok"
                     | Error reason -> reason)
            )

            return Result.isOk outcome
        }

    /// The recorded attempts for a container, removed; each container is described once.
    let take (container: string) =
        match recorded.TryRemove container with
        | true, (_, entries) -> List.ofSeq entries
        | _ -> []

/// One authenticated host session; its failure is thrown so the attempt log can name it.
let private hostSession connectionString =
    task {
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 1.)
        use connection = new NpgsqlConnection(connectionString)
        do! connection.OpenAsync(deadline.Token)
        use command = new NpgsqlCommand("SELECT 1", connection)
        let! value = command.ExecuteScalarAsync(deadline.Token)
        return Object.Equals(value, box 1)
    }

/// A mapped TCP listener alone does not establish a usable PostgreSQL session.
let hostReady connectionString =
    task {
        try
            return! hostSession connectionString
        with
        | :? NpgsqlException
        | :? IO.IOException
        | :? TimeoutException
        | :? OperationCanceledException -> return false
    }

/// The mapped port accepts a TCP connection from the host.
let portReady (host: string) (port: int) =
    task {
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 1.)
        use client = new Net.Sockets.TcpClient()
        do! client.ConnectAsync(host, port, deadline.Token)
        return client.Connected
    }

let strategy () =
    // An explicit strategy replaces the PostgreSQL module default.
    // Retain its protocol check and mapped TCP check; authenticate over the host path too.
    let protocol =
        [|
            "pg_isready"
            "--host"
            "localhost"
            "--dbname"
            PostgreSqlBuilder.DefaultDatabase
            "--username"
            PostgreSqlBuilder.DefaultUsername
        |]

    let hostDeadline =
        TimeSpan.FromSeconds(float (NpgsqlConnectionStringBuilder().Timeout))

    // Fresh clusters usually initialize in seconds; avoid whole-second polling gaps and
    // the library's one-hour protocol default while retaining both readiness checks.
    let interval = TimeSpan.FromMilliseconds 250.

    Wait
        .ForUnixContainer()
        .UntilCommandIsCompleted(
            protocol,
            fun wait -> wait.WithInterval(interval).WithTimeout(TimeSpan.FromSeconds 60.) |> ignore
        )
        .AddCustomWaitStrategy(
            { new IWaitUntil with
                member _.UntilAsync container =
                    let port =
                        int (container.GetMappedPublicPort(int PostgreSqlBuilder.PostgreSqlPort))

                    Attempts.record container.Id $"tcp port={port}" (fun () ->
                        portReady container.Hostname port)
            },
            fun wait -> wait.WithInterval(interval).WithTimeout(hostDeadline) |> ignore
        )
        .AddCustomWaitStrategy(
            { new IWaitUntil with
                member _.UntilAsync container =
                    let settings = NpgsqlConnectionStringBuilder()
                    settings.Host <- container.Hostname

                    settings.Port <-
                        int (container.GetMappedPublicPort(int PostgreSqlBuilder.PostgreSqlPort))

                    settings.Database <- PostgreSqlBuilder.DefaultDatabase
                    settings.Username <- PostgreSqlBuilder.DefaultUsername
                    settings.Password <- PostgreSqlBuilder.DefaultPassword
                    settings.Pooling <- false
                    settings.Timeout <- 1
                    settings.CommandTimeout <- 1

                    Attempts.record container.Id "session" (fun () ->
                        hostSession settings.ConnectionString)
            },
            fun wait -> wait.WithInterval(interval).WithTimeout(hostDeadline) |> ignore
        )
