module internal ClaimGrind.AcceptanceTests.PublishedFixture

open ClaimGrind.TestSupport
open ClaimGrind.Domain

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Net.Security
open System.Net.Sockets
open System.Security.Cryptography.X509Certificates
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Npgsql
open Testcontainers.PostgreSql
open Expecto

let private database (image: string) initdbArguments runId =
    (new PostgreSqlBuilder(image))
        .WithEnvironment("POSTGRES_INITDB_ARGS", initdbArguments)
        .WithName("claimgrind-acceptance-db-" + runId)
        .WithLabel("claimgrind.test", "acceptance")
        .WithLabel("claimgrind.test-run", runId)
        .WithTmpfsMount("/var/lib/postgresql")
        .WithCommand("-c", "fsync=on")
        .WithCreateParameterModifier(FixturePorts.publish)
        .WithWaitStrategy(ClaimGrind.TestSupport.PostgresReadiness.strategy ())
        .Build()

let private pinnedHandler (certificate: X509Certificate2) observe =
    let handler =
        new HttpClientHandler(AllowAutoRedirect = false, UseCookies = false, UseProxy = false)

    handler.ServerCertificateCustomValidationCallback <-
        fun _ supplied presented errors ->
            use chain = new X509Chain()
            chain.ChainPolicy.TrustMode <- X509ChainTrustMode.CustomRootTrust
            chain.ChainPolicy.CustomTrustStore.Add certificate |> ignore
            chain.ChainPolicy.RevocationMode <- X509RevocationMode.NoCheck
            chain.ChainPolicy.DisableCertificateDownloads <- true

            match Option.ofObj presented with
            | Some actual ->
                for index in 1 .. actual.ChainElements.Count - 1 do
                    chain.ChainPolicy.ExtraStore.Add actual.ChainElements[index].Certificate
                    |> ignore
            | None -> ()

            match supplied with
            | null -> false
            | value ->
                observe value

                errors &&& SslPolicyErrors.RemoteCertificateNameMismatch = SslPolicyErrors.None
                && chain.Build value

    handler

let private controlClient certificate observe =
    new HttpClient(pinnedHandler certificate observe, Timeout = TimeSpan.FromSeconds 5.)

let browserRelay origin backend certificate directory =
    new HttpsProxy.Proxy(origin, backend, certificate, pinnedHandler certificate ignore, directory)

let rec internal awaitReady (http: HttpClient) (origin: string) hasExited =
    awaitHealth http origin "/health/ready" hasExited

/// Waits until a public health route succeeds: `/health/ready`, or `/health/live` for a front
/// whose writer is started but not ready.
and internal awaitHealth (http: HttpClient) (origin: string) (path: string) hasExited =
    task {
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90.))
        let mutable ready = false

        try
            while not ready do
                if hasExited () then
                    failtest "Published Web exited before readiness; see private fixture logs."

                deadline.Token.ThrowIfCancellationRequested()

                try
                    use! response = http.GetAsync(origin + path, deadline.Token)
                    ready <- response.IsSuccessStatusCode
                with
                | :? HttpRequestException -> ()
                | :? OperationCanceledException when not deadline.IsCancellationRequested -> ()

                if not ready then
                    do! Task.Delay(250, deadline.Token)
        with :? OperationCanceledException when deadline.IsCancellationRequested ->
            failtest "Published Web readiness timed out after 90 seconds. See private fixture logs."
    }

let private webEnvironment
    directory
    origin
    (identity: IdentityServer.Identity)
    connection
    certificate
    =
    let values = Dictionary<string, string>()
    let keyRing = Directory.CreateDirectory(Path.Combine(directory, "key-ring"))

    File.SetUnixFileMode(
        keyRing.FullName,
        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
    )

    for name, value in
        [
            "CLAIMGRIND_CONNECTION_FILE", connection
            "CLAIMGRIND_WEB_CERTIFICATE_PATH", certificate
            "CLAIMGRIND_WEB_KEY_RING_DIRECTORY", keyRing.FullName
            "CLAIMGRIND_WEB_ORIGIN", origin
            "CLAIMGRIND_OIDC_ISSUER", identity.Issuer
            "CLAIMGRIND_OIDC_CLIENT_ID", "web"
            "CLAIMGRIND_OIDC_CLIENT_SECRET_FILE",
            FixtureFiles.text directory "web.secret" identity.WebSecret
            "CLAIMGRIND_OIDC_API_AUDIENCE", "api"
            "CLAIMGRIND_OIDC_CLI_CLIENT_ID", "cli"
            "CLAIMGRIND_OIDC_CLI_APPROVAL_CLIENT_ID", "cli-approval"
            "CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_ID", "web-approval"
            "CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_SECRET_FILE",
            FixtureFiles.text directory "web-approval.secret" identity.WebApprovalSecret
            "CLAIMGRIND_OIDC_SERVICE_CLIENT_IDS", "service,second-service"
            "CLAIMGRIND_OIDC_ACCEPTED_AMR", SyntheticMethod.Name
            "CLAIMGRIND_OIDC_CA_CERT_FILE",
            FixtureFiles.text directory "identity.pem" (identity.Root.ExportCertificatePem())
        ] do
        values[name] <- value

    values

let private initializeWitness
    root
    directory
    (container: PostgreSqlContainer)
    (environment: Dictionary<string, string>)
    =
    task {
        use source = NpgsqlDataSource.Create(container.GetConnectionString())
        use! connection = source.OpenConnectionAsync()
        let adminPassword = Guid.NewGuid().ToString("N")
        let runtimePassword = Guid.NewGuid().ToString("N")

        use setup =
            new NpgsqlCommand(
                $"""CREATE ROLE claimgrind_witness_owner NOLOGIN;
                CREATE ROLE claimgrind_witness_runtime LOGIN NOINHERIT PASSWORD '{runtimePassword}';
                CREATE ROLE claimgrind_witness_admin LOGIN NOINHERIT PASSWORD '{adminPassword}';
                GRANT CONNECT ON DATABASE postgres TO claimgrind_witness_runtime, claimgrind_witness_admin;
                ALTER DATABASE postgres OWNER TO claimgrind_witness_owner;
                REVOKE ALL ON DATABASE postgres FROM PUBLIC;
                GRANT EXECUTE ON FUNCTION pg_catalog.pg_control_system() TO claimgrind_witness_owner, claimgrind_witness_runtime, claimgrind_witness_admin;
                SET ROLE claimgrind_witness_owner;""",
                connection
            )

        let! _ = setup.ExecuteNonQueryAsync()

        use schema =
            new NpgsqlCommand(File.ReadAllText(Path.Combine(root, "db", "witness.sql")), connection)

        let! _ = schema.ExecuteNonQueryAsync()

        let administration =
            NpgsqlConnectionStringBuilder(
                container.GetConnectionString(),
                Username = "claimgrind_witness_admin",
                Password = adminPassword
            )

        // The superuser's session as the owner, for tests that hold locks on the witness tables.
        let inspector =
            NpgsqlConnectionStringBuilder(
                container.GetConnectionString(),
                Options = "-c role=claimgrind_witness_owner"
            )

        FixtureFiles.text directory "witness-inspector.connection" inspector.ConnectionString
        |> ignore

        let runtime =
            NpgsqlConnectionStringBuilder(
                container.GetConnectionString(),
                Username = "claimgrind_witness_runtime",
                Password = runtimePassword
            )

        environment["CLAIMGRIND_WITNESS_ADMIN_CONNECTION_FILE"] <-
            FixtureFiles.text directory "witness-admin.connection" administration.ConnectionString

        return FixtureFiles.text directory "witness-runtime.connection" runtime.ConnectionString
    }

let private startPrerequisites
    (postgres: CancellationToken -> Task)
    (witness: CancellationToken -> Task)
    (identity: IdentityServer.Identity)
    =
    task {
        use startup = new CancellationTokenSource(TimeSpan.FromMinutes 6.)
        use identityHttp = controlClient identity.Root ignore
        identityHttp.MaxResponseContentBufferSize <- 65536L

        let ready name (start: CancellationToken -> Task) =
            task {
                try
                    let timer = System.Diagnostics.Stopwatch.StartNew()
                    do! start startup.Token

                    Console.WriteLine(
                        $"Acceptance prerequisite {name}: {timer.Elapsed.TotalSeconds:F2}s"
                    )
                with error ->
                    startup.Cancel()
                    return raise error
            }

        let databaseReady = ready "PostgreSQL" postgres
        let witnessReady = ready "witness" witness

        let identityReady =
            ready "identity" (fun token -> identity.Start(identityHttp, token) :> Task)
        // Await both tasks even on refusal before fixture teardown disposes their containers.
        do! Task.WhenAll([| databaseReady :> Task; witnessReady :> Task; identityReady :> Task |])
    }

let private initializerFault output =
    let vocabulary = ClaimGrind.Application.Contracts.OperatorFault.vocabulary

    match ClaimGrind.Json.StrictJson.read 65_536 output with
    | Ok json ->
        match
            ClaimGrind.Json.JsonValue.tryMember "kind" json,
            ClaimGrind.Json.JsonValue.tryMember "fault" json
        with
        | Some(ClaimGrind.Json.JsonValue.String "OPERATOR_FAULT"),
          Some(ClaimGrind.Json.JsonValue.String fault) ->
            Vocabulary.tryParse vocabulary fault
            |> Option.map (Vocabulary.token vocabulary)
            |> Option.defaultValue "UNRECOGNIZED_REPLY"
        | _ -> "UNRECOGNIZED_REPLY"
    | Error _ -> "UNRECOGNIZED_REPLY"

let private retainInitializerFailure report (result: ProcessRunner.Result) =
    let destination = Path.Combine(report, "service-captures")

    Directory.CreateDirectory(
        destination,
        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
    )
    |> ignore

    let diagnostic =
        JsonSerializer.SerializeToUtf8Bytes
            {|
                command = "initialize"
                exitCode = result.ExitCode
                operatorFault = initializerFault result.StandardOutput
                stdoutBytes = result.StandardOutput.Length
                stderrBytes = result.StandardError.Length
            |}

    FixtureFiles.write destination ($"initializer-{Guid.NewGuid():N}.json") diagnostic
    |> ignore

let initializerDiagnostic =
    testCase "initializer diagnostics retain only admitted fault tokens" (fun () ->
        let bytes (value: string) =
            System.Text.Encoding.UTF8.GetBytes value

        let result: ProcessRunner.Result =
            {
                ExitCode = 2
                StandardOutput =
                    bytes
                        "{\"kind\":\"OPERATOR_FAULT\",\"fault\":\"UNAVAILABLE\",\"private\":\"synthetic secret\"}"
                StandardError = bytes "synthetic private path"
            }

        let report = Directory.CreateTempSubdirectory "claimgrind-initializer-report-"

        try
            retainInitializerFailure report.FullName result

            let capture =
                Directory.GetFiles(
                    Path.Combine(report.FullName, "service-captures"),
                    "initializer-*.json"
                )
                |> Array.exactlyOne
                |> File.ReadAllText

            use diagnostic = JsonDocument.Parse capture

            Expect.equal
                (diagnostic.RootElement.GetProperty("operatorFault").GetString())
                "UNAVAILABLE"
                "The artifact retains the admitted fault token"

            Expect.equal
                (diagnostic.RootElement.GetProperty("exitCode").GetInt32())
                2
                "The artifact identifies the actual exit"

            Expect.isFalse
                (capture.Contains("synthetic", StringComparison.Ordinal))
                "Private stdout and stderr are excluded"

            let untrusted = bytes "{\"kind\":\"OPERATOR_FAULT\",\"fault\":\"private\"}"

            Expect.equal
                (initializerFault untrusted)
                "UNRECOGNIZED_REPLY"
                "An unexpected payload is not copied"
        finally
            report.Delete true)

let private initialize
    directory
    (postgres: PostgreSqlContainer)
    (identity: IdentityServer.Identity)
    admin
    (environment: Dictionary<string, string>)
    =
    task {
        use superuser = NpgsqlDataSource.Create(postgres.GetConnectionString())
        do! PostgresFixture.createRoles superuser CancellationToken.None
        do! PostgresFixture.provisionSchema superuser CancellationToken.None

        environment["CLAIMGRIND_ADMIN_CONNECTION_FILE"] <-
            FixtureFiles.text
                directory
                "admin.connection"
                (PostgresFixture.adminConnection postgres)

        // Direct SQL in published tests models an owner-level session, not administration.
        FixtureFiles.text
            directory
            "owner.connection"
            (PostgresFixture.ownerTamperConnection postgres)
        |> ignore

        let arguments =
            [
                "initialize"
                "Etc/UTC"
                "--owner-issuer"
                identity.Issuer
                "--owner-subject"
                IdentityRealm.ownerSubject
                "--owner-name"
                "Published fixture owner"
                "--owner-role"
                "CASE_HANDLER"
                "--owner-role"
                "PAYMENT_RECORDER"
            ]

        do
            let result = ProcessRunner.dotnet 60_000 admin arguments environment None

            if result.ExitCode <> 0 then
                Environment.GetEnvironmentVariable "CLAIMGRIND_TEST_REPORT_DIRECTORY"
                |> Option.ofObj
                |> Option.iter (fun report -> retainInitializerFailure report result)

                FixtureFiles.write
                    directory
                    ("administration-" + arguments.Head + ".stdout")
                    result.StandardOutput
                |> ignore

                FixtureFiles.write
                    directory
                    ("administration-" + arguments.Head + ".stderr")
                    result.StandardError
                |> ignore

            Expect.equal result.ExitCode 0 ("Published administration " + arguments.Head)

        return
            FixtureFiles.text
                directory
                "runtime.connection"
                (PostgresFixture.runtimeConnection postgres)
    }

/// A held witness installation row. Anchoring waits on it until its lock budget runs out.
type WitnessStall(connection: NpgsqlConnection, transaction: NpgsqlTransaction) =
    let waiters () =
        use command =
            new NpgsqlCommand(
                "SELECT count(*) FROM pg_locks WHERE NOT granted",
                connection,
                transaction
            )

        command.ExecuteScalar() |> nonNull |> unbox<int64>

    /// Releases the row once a request has waited on it and given up, so the writer has answered
    /// that request without the witness.
    member _.ReleaseAfterWaiterGivesUp() =
        task {
            let deadline = DateTime.UtcNow.AddSeconds 30.
            let mutable seen = false
            let mutable waiting = true

            while waiting do
                if DateTime.UtcNow > deadline then
                    invalidOp "No request waited on the stalled witness and gave up."

                let count = waiters ()
                seen <- seen || count > 0L
                waiting <- not seen || count > 0L

                if waiting then
                    do! Task.Delay 10

            do! transaction.RollbackAsync()
            do! connection.DisposeAsync()
        }

type Fixture(?corePermits: int) =
    let postgresImage, initdbArguments = PostgresBaseline.configuration ()
    let ownedDirectory = FixtureCleanup.OwnedDirectory()
    let directory = ownedDirectory.Path
    let root = ClaimGrind.TestSupport.RepositoryRoot.find ()

    let mutable postgres =
        database postgresImage initdbArguments (Guid.NewGuid().ToString("N"))

    let mutable witness =
        database postgresImage initdbArguments ("witness-" + Guid.NewGuid().ToString("N"))

    /// Starts a container through the fixture start path, which replaces a container whose host
    /// forward never answers; `assign` always holds the latest container, so disposal finds it.
    let startOwned (first: PostgreSqlContainer) prefix (assign: PostgreSqlContainer -> unit) token =
        let builds = ref 0

        PostgresFixture.startReadyWith token (fun () ->
            builds.Value <- builds.Value + 1

            let container =
                if builds.Value = 1 then
                    first
                else
                    database postgresImage initdbArguments (prefix + Guid.NewGuid().ToString("N"))

            assign container
            Task.FromResult container)
        :> Task

    let mutable web: PublishedProcesses.Web option = None
    let mutable commitProxy: CommitReplyProxy.Proxy option = None
    let mutable completed = false
    let mutable serviceFailureEvidence: string option = None
    let mutable restarts = 0
    let mutable cli = ""
    let mutable admin = ""
    let mutable webBinary = ""
    let mutable webSettings = Dictionary<string, string>()
    let adminEnvironment = Dictionary<string, string>()

    let dataKeyFile =
        let path = Path.Combine(directory, "data.key")
        PostgresFixture.writeKeyFile path
        path

    let ledgerKeyFile =
        let path = Path.Combine(directory, "ledger.key")
        PostgresFixture.writeLedgerKeyFile path
        path

    let serviceEnvironment = Dictionary<string, string>()

    let originPort, backendPort, identity, certificate, http, proxy =
        let owned = ResizeArray<unit -> unit>()

        let hold (resource: #IDisposable) =
            owned.Insert(0, resource.Dispose)
            resource

        try
            let originPort = hold (FixturePorts.port ())
            let backendPort = hold (FixturePorts.port ())

            let identity =
                new IdentityServer.Identity(
                    originPort.Https,
                    300,
                    IdentityRealm.workflowAccounts,
                    optimized = true
                )

            owned.Insert(
                0,
                fun () ->
                    (identity :> IAsyncDisposable).DisposeAsync().AsTask().GetAwaiter().GetResult()
            )

            let certificate = hold (FixtureFiles.certificate ())
            let http = hold (controlClient certificate ignore)
            let proxy = browserRelay originPort.Https backendPort.Https certificate directory
            originPort, backendPort, identity, certificate, http, proxy
        with error ->
            FixtureDisposal.afterFailure error (List.ofSeq owned)
            reraise ()

    let origin = originPort.Https
    let backend = backendPort.Https

    member _.OpenRuntimeMonitor() =
        task {
            // Observe the published runtime's own role without borrowing its pool.
            let settings =
                NpgsqlConnectionStringBuilder(PostgresFixture.runtimeConnection postgres)

            settings.Pooling <- false
            let connection = new NpgsqlConnection(settings.ConnectionString)

            try
                do! connection.OpenAsync()
                return connection
            with error ->
                connection.Dispose()
                return raise error
        }

    member _.Directory = directory
    member _.Root = root
    member _.Origin = origin
    member _.Backend = backend
    member _.Issuer = identity.Issuer
    member _.Cli = cli
    member _.WebBinary = webBinary
    member _.WebEnvironment = webSettings
    member _.AdministrationEnvironment = adminEnvironment
    member _.Http = http
    member _.Environment = serviceEnvironment
    member _.TransformNextReply(path, rewrite) = proxy.TransformNextReply(path, rewrite)

    member _.TransformNextReplyWithHeaders(path, rewrite) =
        proxy.TransformNextReplyWithHeaders(path, rewrite)

    member _.ArmCommitReplyLoss() =
        commitProxy
        |> Option.defaultWith (fun () -> invalidOp "The owned database proxy is not started.")
        |> fun proxy -> proxy.Arm 1

    /// Holds the witness's installation row from the moment the next change commits, before the
    /// writer learns of the commit, so that only anchoring that change meets the stalled witness.
    /// The returned task completes with the hold once it is taken.
    member this.StallWitnessAfterNextCommit() =
        let held =
            TaskCompletionSource<WitnessStall>(TaskCreationOptions.RunContinuationsAsynchronously)

        let stall () =
            let connection =
                new NpgsqlConnection(
                    File.ReadAllText(Path.Combine(this.Directory, "witness-inspector.connection"))
                )

            connection.Open()
            let transaction = connection.BeginTransaction()

            use command =
                new NpgsqlCommand(
                    "SELECT 1 FROM claimgrind_witness.installations FOR UPDATE",
                    connection,
                    transaction
                )

            command.ExecuteNonQuery() |> ignore
            held.TrySetResult(WitnessStall(connection, transaction)) |> ignore

        commitProxy
        |> Option.defaultWith (fun () -> invalidOp "The owned database proxy is not started.")
        |> fun proxy -> proxy.ArmAction(1, stall) |> ignore

        held.Task

    member _.RequestWebStop() =
        web
        |> Option.defaultWith (fun () -> invalidOp "The owned Web process is not started.")
        |> _.RequestStop()

    member _.WebHasExited = web |> Option.exists _.HasExited

    member _.WaitForWebExit(bound) =
        web
        |> Option.defaultWith (fun () -> invalidOp "The owned Web process is not started.")
        |> _.WaitForExit(bound)

    member private _.CaptureWebLogs() =
        let current =
            web
            |> Option.defaultWith (fun () -> invalidOp "The owned Web process is not started.")

        web <- None
        (current :> IDisposable).Dispose()

    /// The published writer's own reply status, without the front's checks before it.
    member _.WriterStatus(target: string) =
        task {
            let socket = (web |> Option.get).WriterSocket

            use client =
                new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

            do! client.ConnectAsync(UnixDomainSocketEndPoint socket)
            use stream = new NetworkStream(client, true)

            let request =
                $"GET {target} HTTP/1.1\r\nHost: writer\r\nClaimGrind-Forwarded-Client: 127.0.0.1\r\nConnection: close\r\n\r\n"

            do! stream.WriteAsync(ReadOnlyMemory(System.Text.Encoding.ASCII.GetBytes request))
            use reader = new StreamReader(stream)
            let! reply = reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds 30.)
            return reply.Split(' ')[1]
        }

    /// The published `probe` command run with the writer's settings, over its private health socket.
    member _.WriterProbe(target: string) =
        web
        |> Option.defaultWith (fun () -> invalidOp "The owned Web process is not started.")
        |> _.Probe(target)

    member _.WriterErrors =
        web
        |> Option.defaultWith (fun () -> invalidOp "The owned Web process is not started.")
        |> _.WriterErrors

    member this.StopAndCaptureWeb(bound) =
        task {
            this.RequestWebStop()
            let! exitCode = this.WaitForWebExit bound
            Expect.equal exitCode 0 "Published Web exits cleanly before log capture"
            this.CaptureWebLogs()
        }

    member this.RestartWeb() = this.RestartWebUntil "/health/ready"

    /// Restart the writer and front, and wait until the public route succeeds.
    member this.RestartWebUntil(path: string) =
        task {
            this.CaptureWebLogs()
            restarts <- restarts + 1

            let replacement =
                new PublishedProcesses.Web(
                    webBinary,
                    webSettings,
                    directory,
                    logPrefix = $"web-restart-{restarts}"
                )

            web <- Some replacement
            do! awaitHealth http origin path (fun () -> replacement.HasExited)
            replacement.RequireSharedUserReported()
        }

    member this.ReplaceWebCertificate() =
        task {
            use intermediate = FixtureFiles.intermediateCertificate certificate
            use publicIntermediate = X509CertificateLoader.LoadCertificate intermediate.RawData
            use replacement = FixtureFiles.serverCertificate intermediate
            let operatorBundle = X509Certificate2Collection()
            operatorBundle.Add publicIntermediate |> ignore
            operatorBundle.Add replacement |> ignore
            let path = webSettings["CLAIMGRIND_WEB_CERTIFICATE_PATH"]

            FixtureFiles.write
                directory
                (Path.GetFileName path)
                (operatorBundle.Export(X509ContentType.Pfx, "") |> nonNull)
            |> ignore

            do! this.RestartWeb()
            let mutable observed = ""
            use probe = controlClient certificate (fun actual -> observed <- actual.Thumbprint)
            use request = new HttpRequestMessage(HttpMethod.Get, backend + "/health/ready")
            request.Headers.Host <- Uri(origin).Authority
            use! response = probe.SendAsync request

            Expect.equal
                (int response.StatusCode)
                200
                "Replacement process is ready under the retained trust anchor"

            Expect.equal
                observed
                replacement.Thumbprint
                "The actual TLS peer presents the replacement leaf"

            Expect.notEqual
                observed
                certificate.Thumbprint
                "The process no longer presents its original certificate"

            return observed
        }

    member _.WithAdditionalWeb(action: (unit -> unit) * (unit -> unit) -> Task<'Value>) =
        task {
            use additionalPort = FixturePorts.port ()
            let additionalBackend = additionalPort.Https
            let settings = Dictionary<string, string>()

            for pair in webSettings do
                settings[pair.Key] <- pair.Value

            settings["CLAIMGRIND_WEB_LISTEN_PORT"] <- string (Uri(additionalBackend).Port)

            let additional =
                new PublishedProcesses.Web(
                    webBinary,
                    settings,
                    directory,
                    logPrefix = "web-session-peer"
                )

            let primary () = proxy.RouteTo backend
            let secondary () = proxy.RouteTo additionalBackend
            let cleanup = [ primary; (additional :> IDisposable).Dispose ]

            let! outcome =
                task {
                    try
                        secondary ()
                        do! awaitReady http origin (fun () -> additional.HasExited)
                        additional.RequireSharedUserReported()
                        let! result = action (primary, secondary)
                        return Ok result
                    with error ->
                        return Error error
                }

            match outcome with
            | Ok result ->
                FixtureCleanup.finish cleanup
                return result
            | Error error ->
                ClaimGrind.TestSupport.FixtureDisposal.afterFailure error cleanup
                return raise error
        }

    member _.Administration arguments =
        ProcessRunner.dotnet 60_000 admin arguments adminEnvironment None

    member _.ServiceToken() =
        task {
            use identityHttp = controlClient identity.Root ignore

            use form =
                new FormUrlEncodedContent(
                    [
                        KeyValuePair("grant_type", "client_credentials")
                        KeyValuePair("client_id", "service")
                        KeyValuePair("client_secret", identity.ServiceSecret)
                    ]
                )

            use! response =
                identityHttp.PostAsync(identity.Issuer + "/protocol/openid-connect/token", form)

            Expect.equal (int response.StatusCode) 200 "Owned identity issues a service bearer"
            use! body = JsonDocument.ParseAsync(response.Content.ReadAsStreamAsync().Result)
            return body.RootElement.GetProperty("access_token").GetString() |> nonNull
        }

    member this.BackupDatabase(name: string) =
        task {
            Expect.isTrue this.WebHasExited "Backup captures an isolated stopped host"
            let path = "/tmp/" + name + ".sql"
            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.)

            let! result =
                postgres.ExecAsync(
                    [| "pg_dump"; "-U"; "postgres"; "-d"; "postgres"; "--create"; "-f"; path |],
                    deadline.Token
                )

            Expect.equal result.ExitCode (Nullable 0L) "Owned full database backup completed"
            return path
        }

    member this.RestoreDatabase(path: string) =
        task {
            Expect.isTrue this.WebHasExited "Restore traffic remains isolated"

            for arguments in
                [
                    [| "dropdb"; "--force"; "-U"; "postgres"; "postgres" |]
                    [|
                        "psql"
                        "-U"
                        "postgres"
                        "-d"
                        "template1"
                        "-v"
                        "ON_ERROR_STOP=1"
                        "-f"
                        path
                    |]
                ] do
                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
                let! result = postgres.ExecAsync(arguments, deadline.Token)

                if result.ExitCode <> Nullable 0L then
                    FixtureFiles.text directory "restore-database.stderr" result.Stderr |> ignore

                Expect.equal
                    result.ExitCode
                    (Nullable 0L)
                    "Owned full backup restores into an empty database"
        }

    member _.FenceRestore(installation: Guid, transition: Guid) =
        use connection =
            new NpgsqlConnection(
                File.ReadAllText adminEnvironment["CLAIMGRIND_WITNESS_ADMIN_CONNECTION_FILE"]
            )

        connection.Open()

        use command =
            new NpgsqlCommand(
                """SELECT claimgrind_witness.fence($1,generation,$2)
               FROM claimgrind_witness.installation_state($1)""",
                connection
            )

        command.Parameters.Add(NpgsqlParameter(Value = installation)) |> ignore
        command.Parameters.Add(NpgsqlParameter(Value = transition)) |> ignore

        Expect.equal
            (command.ExecuteScalar())
            (box true)
            "The independently stored generation is fenced"

        adminEnvironment["CLAIMGRIND_RESTORE_TRANSITION"] <- transition.ToString("D")

    member _.RecordRestoreGap(installation: Guid, transition: Guid) =
        use connection =
            new NpgsqlConnection(
                File.ReadAllText adminEnvironment["CLAIMGRIND_WITNESS_ADMIN_CONNECTION_FILE"]
            )

        connection.Open()

        use command =
            new NpgsqlCommand(
                "SELECT claimgrind_witness.record_gap($1,$2,'WAL_UNAVAILABLE')",
                connection
            )

        command.Parameters.Add(NpgsqlParameter(Value = installation)) |> ignore
        command.Parameters.Add(NpgsqlParameter(Value = transition)) |> ignore

        Expect.equal (command.ExecuteScalar()) (box true) "The logical backup lacks WAL proof"

    member _.Complete() = completed <- true

    member _.RetainServiceFailureEvidence destination =
        serviceFailureEvidence <- Some destination

    member _.Start() =
        task {
            let timer = System.Diagnostics.Stopwatch.StartNew()
            let cliPayload, serverPayload = PublishedProcesses.fixturePayload directory
            cli <- cliPayload
            webBinary <- serverPayload
            admin <- webBinary

            do!
                startPrerequisites
                    (startOwned postgres "" (fun container -> postgres <- container))
                    (startOwned witness "witness-" (fun container -> witness <- container))
                    identity

            adminEnvironment["CLAIMGRIND_DATA_KEY_FILE"] <- dataKeyFile
            adminEnvironment["CLAIMGRIND_LEDGER_KEY_FILE"] <- ledgerKeyFile

            let! witnessSettings = initializeWitness root directory witness adminEnvironment

            let! runtime = initialize directory postgres identity admin adminEnvironment

            let settings = NpgsqlConnectionStringBuilder(File.ReadAllText runtime)
            let relay = new CommitReplyProxy.Proxy(settings.Host |> nonNull, settings.Port)
            commitProxy <- Some relay
            settings.Host <- "127.0.0.1"
            settings.Port <- relay.Port
            settings.SslMode <- SslMode.Disable
            settings.GssEncryptionMode <- GssEncryptionMode.Disable

            let proxiedRuntime =
                FixtureFiles.text directory "proxied-runtime.connection" settings.ConnectionString

            use server = FixtureFiles.serverCertificate certificate

            let pfx =
                FixtureFiles.write directory "web.pfx" (server.Export(X509ContentType.Pfx))

            webSettings <- webEnvironment directory origin identity proxiedRuntime pfx

            corePermits
            |> Option.iter (fun value ->
                webSettings["CLAIMGRIND_WEB_CORE_PERMITS"] <-
                    value.ToString(Globalization.CultureInfo.InvariantCulture))

            webSettings["CLAIMGRIND_DATA_KEY_FILE"] <- dataKeyFile
            webSettings["CLAIMGRIND_LEDGER_KEY_FILE"] <- ledgerKeyFile
            webSettings["CLAIMGRIND_WITNESS_CONNECTION_FILE"] <- witnessSettings

            webSettings["CLAIMGRIND_AUDITOR_CONNECTION_FILE"] <-
                FixtureFiles.text
                    directory
                    "auditor.connection"
                    (PostgresFixture.auditorConnection postgres)

            webSettings["CLAIMGRIND_WEB_LISTEN_PORT"] <- string (Uri(backend).Port)
            // Each Web instance replaces the socket with its own; one-shot startup checks use this.
            webSettings["CLAIMGRIND_WRITER_SOCKET"] <- Path.Combine(directory, "writer.sock")
            webSettings["CLAIMGRIND_WRITER_HEALTH_SOCKET"] <- Path.Combine(directory, "health.sock")
            webSettings["CLAIMGRIND_WRITER_PEER_UID"] <- string (PublishedProcesses.currentUser ())
            webSettings["CLAIMGRIND_WRITER_PEER_GID"] <- string (PublishedProcesses.currentGroup ())
            let values = webSettings
            let host = new PublishedProcesses.Web(webBinary, values, directory)
            web <- Some host
            do! proxy.Start()
            do! awaitReady http origin (fun () -> host.HasExited)
            host.RequireSharedUserReported()
            serviceEnvironment["CLAIMGRIND_SERVICE_URL"] <- origin + "/"
            serviceEnvironment["CLAIMGRIND_OIDC_ISSUER"] <- identity.Issuer
            serviceEnvironment["CLAIMGRIND_OIDC_CLIENT_ID"] <- "service"
            serviceEnvironment["CLAIMGRIND_CLI_AUTH_MODE"] <- "automation"

            serviceEnvironment["CLAIMGRIND_OIDC_CLIENT_SECRET_FILE"] <-
                FixtureFiles.text directory "service.secret" identity.ServiceSecret

            serviceEnvironment["CLAIMGRIND_CLI_OIDC_TRUST_ROOT_FILE"] <-
                values["CLAIMGRIND_OIDC_CA_CERT_FILE"]

            serviceEnvironment["CLAIMGRIND_CLI_SERVICE_TRUST_ROOT_FILE"] <-
                FixtureFiles.text directory "web.pem" (certificate.ExportCertificatePem())

            FixtureFiles.write directory "credentials.json" identity.Credentials |> ignore

            FixtureFiles.text
                directory
                "principals.json"
                (JsonSerializer.Serialize
                    {|
                        issuer = identity.Issuer
                        ownerSubject = IdentityRealm.ownerSubject
                        stewardSubject = IdentityRealm.stewardSubject
                        replacementSubject = IdentityRealm.replacementSubject
                        serviceClientId = "service"
                    |})
            |> ignore

            Console.WriteLine($"Acceptance fixture start: {timer.Elapsed.TotalSeconds:F2}s")
        }

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    try
                        FixtureCleanup.finish
                            [
                                (fun () ->
                                    web
                                    |> Option.iter (fun value -> (value :> IDisposable).Dispose()))
                                (fun () ->
                                    (proxy :> IAsyncDisposable)
                                        .DisposeAsync()
                                        .AsTask()
                                        .GetAwaiter()
                                        .GetResult())
                                (fun () ->
                                    (identity :> IAsyncDisposable)
                                        .DisposeAsync()
                                        .AsTask()
                                        .GetAwaiter()
                                        .GetResult())
                                (fun () ->
                                    commitProxy
                                    |> Option.iter (fun value -> (value :> IDisposable).Dispose()))
                                (fun () -> witness.DisposeAsync().AsTask().GetAwaiter().GetResult())
                                (fun () ->
                                    postgres.DisposeAsync().AsTask().GetAwaiter().GetResult())
                                http.Dispose
                                certificate.Dispose
                                (backendPort :> IDisposable).Dispose
                                (originPort :> IDisposable).Dispose
                                (fun () ->
                                    if not completed then
                                        serviceFailureEvidence
                                        |> Option.iter (fun destination ->
                                            Directory.CreateDirectory destination |> ignore

                                            for name in
                                                [
                                                    "web.stdout"
                                                    "web.stderr"
                                                    "web.capture.json"
                                                    "web-writer.stdout"
                                                    "web-writer.stderr"
                                                    "web-writer.capture.json"
                                                ] do
                                                let source = Path.Combine(directory, name)

                                                if File.Exists source then
                                                    File.Copy(
                                                        source,
                                                        Path.Combine(destination, name),
                                                        true
                                                    )))
                                (fun () -> ownedDirectory.RemoveGenerated directory)
                            ]
                    with error ->
                        Console.Error.WriteLine(
                            "Synthetic acceptance evidence retained: " + directory
                        )

                        System.Runtime.ExceptionServices.ExceptionDispatchInfo
                            .Capture(error)
                            .Throw()

                    if completed then
                        Directory.Delete(directory, true)
                    else
                        Console.Error.WriteLine(
                            "Synthetic acceptance evidence retained: " + directory
                        )
                }
            )
