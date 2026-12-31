module ClaimGrind.IntegrationTests.OperatorFaultProcessTests

open ClaimGrind.CommandLine

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open Npgsql
open ClaimGrind.Application.Contracts
open ClaimGrind.Server.Administration
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport

let private publishedFaults () =
    async {
        let! database = PostgresFixture.create () |> Async.AwaitTask
        let directory = PrivateTestPaths.newPrivateDirectory "claimgrind-operator-fault-"
        let mutable completed = false

        try
            let configuration =
                typeof<DatabaseSuccess>
                    .Assembly.GetCustomAttributes(
                        typeof<System.Reflection.AssemblyConfigurationAttribute>,
                        false
                    )
                |> Array.exactlyOne
                |> unbox<System.Reflection.AssemblyConfigurationAttribute>
                |> _.Configuration

            let! binary =
                AdministrationProcess.publishConfiguration
                    configuration
                    (Path.Combine(directory, "published"))
                |> Async.AwaitTask

            let privateText name value =
                AdministrationProcess.privateText directory name value

            let connection =
                privateText "connection" (PostgresFixture.adminConnectionString database)

            let restoreTransition = Guid.NewGuid()

            let distinctEndpoint =
                NpgsqlConnectionStringBuilder(
                    PostgresFixture.adminConnectionString database,
                    Port = 1
                )

            let witnessFile =
                privateText "unused-witness.connection" distinctEndpoint.ConnectionString

            let fault connectionFile arguments expected exit =
                let configure =
                    if List.tryHead arguments = Some "admit-restored-installation" then
                        AdministrationProcess.configureRestore witnessFile restoreTransition
                    else
                        ignore

                async {
                    let! reply =
                        AdministrationProcess.invokeWith
                            configure
                            binary
                            connectionFile
                            database.DataKeyFile
                            arguments
                            (ExitCode.value exit)
                        |> Async.AwaitTask

                    Expect.equal
                        (reply.GetProperty("kind").GetString())
                        "OPERATOR_FAULT"
                        "Dedicated owner error envelope"

                    Expect.equal
                        (reply.GetProperty("fault").GetString())
                        expected
                        "Specific safe operator code"

                    Expect.equal
                        (reply.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq)
                        (if exit = ExitCode.Configuration then
                             set [ "kind"; "fault"; "configuration" ]
                         else
                             set [ "kind"; "fault" ])
                        "No raw arguments, exceptions or provider details"

                    let body = reply.GetRawText()

                    for secret in
                        [ directory; "private-secret-sentinel"; "Password="; "synthetic-only" ] do
                        Expect.isFalse (body.Contains secret) "Private values are excluded"
                }

            let invokeWithoutConnection arguments =
                async {
                    let config = AdministrationProcess.start (binary :: arguments)

                    let! exit, body, errors =
                        AdministrationProcess.execute config |> Async.AwaitTask

                    Expect.equal
                        exit
                        (ExitCode.value ExitCode.Configuration)
                        "Missing configuration is refused"

                    Expect.equal errors "" "No private stderr detail"
                    use reply = JsonDocument.Parse body

                    Expect.equal
                        (reply.RootElement.GetProperty("fault").GetString())
                        "CONNECTION_FILE_REQUIRED"
                        "Missing file is distinct from bad database"

                    let diagnosis = reply.RootElement.GetProperty("configuration")

                    Expect.equal
                        (diagnosis.GetProperty("setting").GetString())
                        "CLAIMGRIND_ADMIN_CONNECTION_FILE"
                        "The configuration fault names the setting"

                    Expect.stringContains
                        (diagnosis.GetProperty("guidance").GetString() |> nonNull)
                        "private administration connection file"
                        "The reply says what to supply"
                }

            let emptyInvocation = AdministrationProcess.start [ binary ]

            let! emptyExit, emptyBody, emptyErrors =
                AdministrationProcess.execute emptyInvocation |> Async.AwaitTask

            Expect.equal emptyExit 64 "A server invocation requires a subcommand"
            Expect.equal emptyErrors "" "Usage has no exception detail"
            use emptyReply = JsonDocument.Parse emptyBody

            Expect.equal
                (emptyReply.RootElement.GetProperty("kind").GetString())
                "USAGE_ERROR"
                "No command prints usage"

            Expect.stringContains emptyBody "serve" "Usage includes serving"

            do! invokeWithoutConnection [ "status" ]

            do!
                invokeWithoutConnection
                    [
                        "initialize"
                        "Etc/UTC"
                        "--owner-issuer"
                        "https://issuer.example/"
                        "--owner-subject"
                        "synthetic-owner"
                        "--owner-name"
                        "Synthetic owner"
                    ]

            do!
                fault
                    (Path.Combine(directory, "private-secret-sentinel"))
                    [ "status" ]
                    "CONNECTION_FILE_REFUSED"
                    ExitCode.Configuration

            let empty = privateText "empty" "  "
            do! fault empty [ "status" ] "CONNECTION_FILE_INVALID" ExitCode.Configuration

            let malformed =
                privateText
                    "malformed"
                    "Host=private-secret-sentinel;UnknownPrivateKey=private-secret-sentinel"

            do! fault malformed [ "status" ] "CONNECTION_INVALID" ExitCode.Rejected

            let remote =
                privateText
                    "unsafe-transport"
                    "Host=private-secret-sentinel.example;SSL Mode=Require"

            do! fault remote [ "status" ] "UNSAFE_TRANSPORT" ExitCode.Rejected
            let utf8 = privateText "invalid-utf8" "placeholder"
            File.WriteAllBytes(utf8, [| 0xffuy; 0xfeuy |])
            do! fault utf8 [ "status" ] "CONNECTION_FILE_INVALID" ExitCode.Configuration

            let owner =
                [
                    "--owner-issuer"
                    "https://issuer.example/"
                    "--owner-subject"
                    "owner"
                    "--owner-name"
                    "Owner"
                ]

            do!
                fault
                    connection
                    ([ "initialize"; "private-secret-sentinel" ] @ owner)
                    "TIME_ZONE_INVALID"
                    ExitCode.Rejected

            do!
                fault
                    connection
                    ([ "initialize"; "Etc/UTC" ] @ owner)
                    "ALREADY_INITIALIZED"
                    ExitCode.Rejected

            do!
                fault
                    connection
                    [
                        "initialize"
                        "Etc/UTC"
                        "--owner-issuer"
                        "private-secret-sentinel"
                        "--owner-subject"
                        "owner"
                        "--owner-name"
                        "Owner"
                    ]
                    "OWNER_ISSUER_ABSOLUTE_HTTPS_REQUIRED"
                    ExitCode.Rejected

            for command in [ [ "initialize"; "Etc/UTC" ]; [ "recover-owner" ] ] do
                for issuer, subject, expected in
                    [
                        "https://issuer.example", "owner", "OWNER_ISSUER_ORIGIN_SLASH_REQUIRED"
                        "http://issuer.example/", "owner", "OWNER_ISSUER_ABSOLUTE_HTTPS_REQUIRED"
                        "https://issuer.example/?q=a",
                        "owner",
                        "OWNER_ISSUER_USER_INFORMATION_QUERY_OR_FRAGMENT"
                        "https://ISSUER.example/", "owner", "OWNER_ISSUER_NON_CANONICAL"
                        "https://issuer.example/", "owner\t", "OWNER_SIGN_IN_ID_INVALID"
                    ] do
                    do!
                        fault
                            connection
                            (command
                             @ [
                                 "--owner-issuer"
                                 issuer
                                 "--owner-subject"
                                 subject
                                 "--owner-name"
                                 "Owner"
                             ])
                            expected
                            ExitCode.Rejected

            let! unknown =
                AdministrationProcess.invoke
                    binary
                    connection
                    database.DataKeyFile
                    [ "frob"; "private-secret-sentinel" ]
                    (ExitCode.value ExitCode.Usage)
                |> Async.AwaitTask

            Expect.equal
                (unknown.GetProperty("kind").GetString())
                "USAGE_ERROR"
                "Unknown verb is usage"

            let issue = unknown.GetProperty("issue")

            Expect.equal
                (issue.GetProperty("kind").GetString())
                "UNKNOWN_COMMAND"
                "The issue is typed"

            Expect.equal
                (issue.GetProperty("command").GetString())
                "frob"
                "Only the command token is needed"

            Expect.isFalse
                (unknown.GetRawText().Contains "private-secret-sentinel")
                "Unknown trailing data stays private"

            let! undeclared =
                AdministrationProcess.invoke
                    binary
                    connection
                    database.DataKeyFile
                    [ "initialize"; "Etc/UTC"; "--private-secret-sentinel" ]
                    (ExitCode.value ExitCode.Usage)
                |> Async.AwaitTask

            Expect.equal
                (undeclared.GetProperty("kind").GetString())
                "USAGE_ERROR"
                "An option that is not declared is usage"

            Expect.isFalse
                (undeclared.GetRawText().Contains "private-secret-sentinel")
                "Text in the place of an option stays private"

            let sql statement parameters =
                async {
                    use connection = database.OwnerSource.OpenConnection()

                    let! _ =
                        DatabaseSession.execute
                            connection
                            statement
                            parameters
                            CancellationToken.None
                        |> Async.AwaitTask

                    return ()
                }

            do!
                sql
                    "UPDATE claimgrind.baseline_identity SET script_sha256=decode(repeat('00',32),'hex')"
                    [||]

            do! fault connection [ "status" ] "SCHEMA_MISMATCH" ExitCode.Rejected

            do!
                sql
                    "UPDATE claimgrind.baseline_identity SET script_sha256=$1"
                    [| box Baseline.digest |]

            let recovery =
                [
                    "recover-owner"
                    "--owner-issuer"
                    "https://issuer.example/"
                    "--owner-subject"
                    "recovered-owner"
                ]

            let! proof =
                AdministrationProcess.invoke binary connection database.DataKeyFile [ "head" ] 0
                |> Async.AwaitTask

            let proofPath = privateText "checkpoint.json" (proof.GetRawText())

            let restored =
                [
                    "--checkpoint"
                    proofPath
                    "--pause-generation"
                    "1"
                    "--pause-id"
                    "10000000-0000-4000-8000-000000000099"
                ]

            // What releases 0.3.0 and 0.4.0 write, and a schema that is no ClaimGrind schema.
            for comment, code in
                [
                    "claimgrind-format-9-witness-administration", "FORMAT_MISMATCH"
                    "synthetic", "SCHEMA_MISMATCH"
                ] do
                do! sql $"COMMENT ON SCHEMA claimgrind IS '{comment}'" [||]

                for arguments in [ [ "status" ]; [ "verify" ]; [ "initialize"; "Etc/UTC" ] @ owner ] do
                    do! fault connection arguments code ExitCode.Rejected

            do! sql $"COMMENT ON SCHEMA claimgrind IS '{InstallationFormat.Identity}'" [||]

            // Deliberately bypass the schema CHECK in this owned fixture to exercise stored-format admission.
            do!
                sql
                    "ALTER TABLE claimgrind.installation DROP CONSTRAINT installation_installation_format_check; UPDATE claimgrind.installation SET installation_format=9"
                    [||]

            for arguments in
                [
                    [ "status" ]
                    [ "head" ]
                    [ "verify" ]
                    [ "maintenance"; "acquire"; "0"; "10000000-0000-4000-8000-000000000099" ]
                    [ "initialize"; "Etc/UTC" ] @ owner
                    "rebuild" :: restored
                    "admit-restored-installation" :: restored
                    recovery @ [ "--owner-name"; "New Owner" ]
                ] do
                do! fault connection arguments "FORMAT_MISMATCH" ExitCode.Rejected

            do!
                sql
                    "UPDATE claimgrind.installation SET installation_format=$1"
                    [| box (int16 InstallationFormat.Current) |]

            do!
                sql
                    $"ALTER TABLE claimgrind.installation ADD CONSTRAINT installation_installation_format_check CHECK(installation_format={InstallationFormat.Current})"
                    [||]

            let! wrapped =
                async {
                    use ownerConnection = database.OwnerSource.OpenConnection()

                    let! rows =
                        DatabaseSession.rows
                            ownerConnection
                            "SELECT wrapped_data_key FROM claimgrind.installation WHERE singleton"
                            [||]
                            CancellationToken.None
                        |> Async.AwaitTask

                    return DatabaseSession.value<byte array> 0 (List.exactlyOne rows)
                }

            do! sql "DELETE FROM claimgrind.installation" [||]
            do! fault connection [ "status" ] "INSTALLATION_INVALID" ExitCode.Rejected

            do!
                sql
                    "INSERT INTO claimgrind.installation(installation_format,installation_id,business_time_zone,wrapped_data_key,ledger_public_key) VALUES($1,$2,'Etc/UTC',$3,$4)"
                    [|
                        box (int16 InstallationFormat.Current)
                        box database.Fixture.InstallationId
                        box wrapped
                        box database.LedgerKey.PublicKey
                    |]

            do! sql "DELETE FROM claimgrind.ledger_head" [||]
            do! fault connection [ "head" ] "INTEGRITY_FAILURE" ExitCode.Failed

            do!
                sql
                    "INSERT INTO claimgrind.ledger_head(sequence,entry_hash) VALUES(0,decode(repeat('00',32),'hex'))"
                    [||]

            // Provision a login that may connect but cannot act as the installation owner.
            use! bootstrap =
                database.SuperuserSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask

            let! _ =
                DatabaseSession.execute
                    bootstrap
                    "CREATE ROLE operator_no_access LOGIN PASSWORD 'synthetic-only'; GRANT CONNECT ON DATABASE postgres TO operator_no_access"
                    [||]
                    CancellationToken.None
                |> Async.AwaitTask

            let settings =
                NpgsqlConnectionStringBuilder(PostgresFixture.adminConnectionString database)

            settings.Username <- "operator_no_access"
            settings.Password <- "synthetic-only"
            let denied = privateText "denied" settings.ConnectionString
            do! fault denied [ "status" ] "PERMISSION_DENIED" ExitCode.Rejected
            settings.Password <- "private-secret-sentinel"
            let authentication = privateText "authentication" settings.ConnectionString
            do! fault authentication [ "status" ] "CONNECTION_REJECTED" ExitCode.Rejected

            let probe = AdministrationProcess.start [ binary; "status" ]
            AdministrationProcess.configure probe authentication database.DataKeyFile

            let! diagnosticExit, diagnosticReply, diagnosticErrors =
                AdministrationProcess.execute probe |> Async.AwaitTask

            Expect.equal
                diagnosticExit
                (ExitCode.value ExitCode.Rejected)
                "Published startup refusal exit"

            AdministrationProcess.requireDiagnostics diagnosticErrors
            let lines = diagnosticErrors.Split('\n', StringSplitOptions.RemoveEmptyEntries)

            Expect.hasLength
                lines
                1
                "Production owner sink emits the actual startup failure exactly once"

            use diagnostic = JsonDocument.Parse lines[0]

            Expect.equal
                (diagnostic.RootElement.GetProperty("phase").GetString())
                "Open"
                "Original startup phase"

            Expect.equal
                (diagnostic.RootElement.GetProperty("classification").GetString())
                "Provider"
                "Original provider class"

            for secret in [ "private-secret-sentinel"; directory; settings.ConnectionString ] do
                Expect.isFalse
                    ((diagnosticErrors + diagnosticReply).Contains secret)
                    "Closed production fields exclude credentials paths and provider detail"

            use waiting = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
            waiting.Start()
            let port = (waiting.LocalEndpoint :?> System.Net.IPEndPoint).Port

            let unavailable =
                privateText "unavailable" ($"Host=127.0.0.1;Port={port};Timeout=1;SSL Mode=Disable")

            do! fault unavailable [ "status" ] "UNAVAILABLE" ExitCode.Failed

            do!
                fault
                    unavailable
                    ([ "initialize"; "Etc/UTC"; "--skip-existing" ] @ owner)
                    "UNAVAILABLE"
                    ExitCode.Failed

            waiting.Stop()

            do! fault connection [ "status" ] "INSTALLATION_INVALID" ExitCode.Rejected

            do!
                fault
                    connection
                    (recovery @ [ "--owner-name"; "New Owner" ])
                    "OWNER_RECOVERY_REFUSED"
                    ExitCode.Rejected

            let! _ =
                ClaimGrind.TestSupport.StoreFixtures.bootstrap database.Fixture
                |> Async.AwaitTask

            let! result =
                AdministrationProcess.invoke binary connection database.DataKeyFile [ "status" ] 0
                |> Async.AwaitTask

            Expect.equal
                (result.GetProperty("kind").GetString())
                "STATUS"
                "Valid source still works after negative controls"

            do! fault connection recovery "OWNER_RECOVERY_NAME_REQUIRED" ExitCode.Rejected

            let endAccess subject =
                [ "end-access"; "--issuer"; "https://issuer.example/"; "--subject"; subject ]

            do! fault connection (endAccess "nobody") "PERSON_NOT_FOUND" ExitCode.Rejected

            for arguments in
                [
                    []
                    [ "--actor-id" ]
                    [ "--actor-id"; "not-an-id" ]
                    [ "--issuer"; "https://issuer.example/" ]
                    [ "--issuer"; "http://issuer.example/"; "--subject"; "recovered-owner" ]
                    [
                        "--actor-id"
                        string (Guid.NewGuid())
                        "--issuer"
                        "https://issuer.example/"
                        "--subject"
                        "recovered-owner"
                    ]
                ] do
                let! usage =
                    AdministrationProcess.invoke
                        binary
                        connection
                        database.DataKeyFile
                        ("end-access" :: arguments)
                        (ExitCode.value ExitCode.Usage)
                    |> Async.AwaitTask

                Expect.equal
                    (usage.GetProperty("kind").GetString())
                    "USAGE_ERROR"
                    "It names whose access to end"

            let! recovered =
                AdministrationProcess.invoke
                    binary
                    connection
                    database.DataKeyFile
                    (recovery @ [ "--owner-name"; "New Owner" ])
                    0
                |> Async.AwaitTask

            Expect.equal
                (recovered.GetProperty("kind").GetString())
                "OWNER_RECOVERED"
                "Published command registers a new Owner"

            let actorId = recovered.GetProperty("actorId").GetGuid()

            let! unchanged =
                AdministrationProcess.invoke binary connection database.DataKeyFile recovery 0
                |> Async.AwaitTask

            Expect.equal
                (unchanged.GetProperty("kind").GetString())
                "OWNER_UNCHANGED"
                "Repeated recovery reports unchanged"

            Expect.equal (unchanged.GetProperty("actorId").GetGuid()) actorId "Same account"

            for command in
                [ endAccess "recovered-owner"; [ "end-access"; "--actor-id"; string actorId ] ] do
                let! ended =
                    AdministrationProcess.invoke binary connection database.DataKeyFile command 0
                    |> Async.AwaitTask

                Expect.equal
                    (ended.GetProperty("kind").GetString(), ended.GetProperty("actorId").GetGuid())
                    ("ACCESS_ENDED", actorId)
                    "The published command ends access by identity and by account"

            let proxySettings =
                NpgsqlConnectionStringBuilder(PostgresFixture.adminConnectionString database)

            let terminate backend =
                task {
                    use! owner = database.SuperuserSource.OpenConnectionAsync()

                    let! _ =
                        DatabaseSession.execute
                            owner
                            "SELECT pg_terminate_backend($1)"
                            [| box backend |]
                            CancellationToken.None

                    return ()
                }

            use proxy =
                new CommitProxy.Proxy(
                    nonNull proxySettings.Host,
                    proxySettings.Port,
                    CommitProxy.Drop.AfterCommitFatal,
                    terminate = terminate
                )

            proxySettings.Host <- "127.0.0.1"
            proxySettings.Port <- proxy.Port
            proxySettings.SslMode <- SslMode.Disable
            proxySettings.GssEncryptionMode <- GssEncryptionMode.Disable
            proxySettings.Pooling <- false
            let lostCommit = privateText "lost-commit" proxySettings.ConnectionString

            let command =
                AdministrationProcess.start
                    [
                        binary
                        "maintenance"
                        "acquire"
                        "0"
                        "10000000-0000-4000-8000-000000000099"
                    ]

            AdministrationProcess.configure command lostCommit database.DataKeyFile

            let! commitExit, commitReply, commitErrors =
                AdministrationProcess.execute command |> Async.AwaitTask

            Expect.equal
                commitExit
                (ExitCode.value ExitCode.OutcomeUnknown)
                "Published owner preserves lost COMMIT acknowledgement"

            Expect.equal
                (commitReply.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length)
                1
                "Exactly one public owner reply"

            use unknown = JsonDocument.Parse commitReply

            Expect.equal
                (unknown.RootElement.GetProperty("kind").GetString())
                "OUTCOME_UNKNOWN"
                "The published reply cannot claim definite failure"

            AdministrationProcess.requireDiagnostics commitErrors

            let events =
                commitErrors.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                |> Array.map JsonDocument.Parse

            try
                let primary =
                    events
                    |> Array.filter (fun value ->
                        value.RootElement.GetProperty("phase").GetString() <> "Cleanup")

                Expect.hasLength primary 1 "One original published primary event"

                Expect.equal
                    (primary[0].RootElement.GetProperty("phase").GetString())
                    "Commit"
                    "COMMIT phase survives public uncertainty wrapping"

                Expect.equal
                    (primary[0].RootElement.GetProperty("classification").GetString())
                    "Provider"
                    "Original provider classification survives"

                let! current =
                    InstallationStatus.read
                        database.AdminSource
                        database.MasterKey
                        CancellationToken.None
                    |> Async.AwaitTask

                Expect.isTrue
                    current.Maintenance.Active
                    "Independent state proves the mutation committed despite the missing reply"

                Expect.equal
                    proxy.FatalSqlState
                    (Some "57P01")
                    "A real provider fatal response was observed after COMMIT"
            finally
                events |> Array.iter _.Dispose()

            completed <- true
        finally
            database.Fixture.Dispose()

            if completed then
                Directory.Delete(directory, true)
            else
                printfn "Private operator failure evidence retained: %s" directory
    }

[<Tests>]
let tests =
    testCaseAsync
        "published owner faults distinguish setup and provider failures without private values"
        (publishedFaults ())
