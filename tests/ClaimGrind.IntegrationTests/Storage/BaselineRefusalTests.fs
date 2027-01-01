module ClaimGrind.IntegrationTests.BaselineRefusalTests

open ClaimGrind.CommandLine

open ClaimGrind.TestSupport

open ClaimGrind.Domain
open ClaimGrind.RecordFormat
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading
open Expecto
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application

let private token = CancellationToken.None

let private dump (database: Testcontainers.PostgreSql.PostgreSqlContainer) =
    task {
        let! result =
            database.ExecAsync
                [|
                    "pg_dump"
                    "-U"
                    "postgres"
                    "--restrict-key=ClaimGrindSyntheticFixture"
                    "postgres"
                |]

        Expect.equal result.ExitCode (Nullable 0L) "Owned synthetic installation can be inspected"
        return result.Stdout |> Encoding.UTF8.GetBytes |> SHA256.HashData
    }

let private install identifier format (bytes: byte array) (source: NpgsqlDataSource) =
    task {
        use! connection = source.OpenConnectionAsync()
        use! transaction = connection.BeginTransactionAsync()

        let! _ =
            DatabaseSession.execute connection (Encoding.UTF8.GetString bytes) [||] token

        let! _ =
            DatabaseSession.execute
                connection
                "INSERT INTO claimgrind.baseline_identity(identifier,script_sha256) VALUES ($1,$2)"
                [| box identifier; box (SHA256.HashData bytes) |]
                token

        let! _ =
            DatabaseSession.execute
                connection
                "INSERT INTO claimgrind.installation(installation_id,business_time_zone,installation_format,wrapped_data_key,ledger_public_key) VALUES ('10000000-0000-4000-8000-000000000001', 'Etc/UTC',$1,$2,$3)"
                [|
                    box format
                    box (Array.zeroCreate<byte> 92)
                    box PostgresFixture.ledgerKey.PublicKey
                |]
                token

        do! transaction.CommitAsync()
    }

let private refuses action =
    task {
        let mutable refused = false

        try
            do! action ()
        with :? InvalidOperationException ->
            refused <- true

        Expect.isTrue refused "Altered baseline bytes are refused by the baseline admission"
    }

let private refusedInstallation identifier format load =
    async {
        let! database = PostgresFixture.startEmpty () |> Async.AwaitTask

        try
            use bootstrap = NpgsqlDataSource.Create(database.GetConnectionString())
            do! PostgresFixture.createRoles bootstrap token |> Async.AwaitTask
            use source = NpgsqlDataSource.Create(PostgresFixture.adminConnection database)

            use owner = NpgsqlDataSource.Create(PostgresFixture.ownerTamperConnection database)

            use key = PostgresFixture.newMasterKey ()
            do! install identifier format (load ()) owner |> Async.AwaitTask
            let! before = dump database |> Async.AwaitTask

            do!
                refuses (fun () ->
                    task {
                        let! _ =
                            SchemaAdministration.initialize
                                source
                                key
                                PostgresFixture.ledgerKey
                                "Etc/UTC"
                                (fun _ _ _ -> System.Threading.Tasks.Task.FromResult(()))
                                token in

                        return ()
                    })
                |> Async.AwaitTask

            let settings = NpgsqlConnectionStringBuilder(database.GetConnectionString())
            settings.Username <- "claimgrind_runtime"
            settings.Password <- "synthetic-only"

            let! admission =
                Runtime.openConnection settings.ConnectionString key PostgresFixture.ledgerKey token
                |> Async.AwaitTask

            match admission with
            | Error RuntimeOpenFault.SchemaMismatch -> ()
            | Error _ -> failtest "The incompatible baseline must cause a schema refusal."
            | Ok runtime ->
                runtime.Dispose()
                failtest "The altered baseline was admitted."

            let! after = dump database |> Async.AwaitTask

            Expect.equal
                after
                before
                "Schema, metadata and contents remain untouched after administration and runtime refusals"
        finally
            database.DisposeAsync().AsTask().GetAwaiter().GetResult()
    }

let private alteredBaseline () =
    let baseline =
        File.ReadAllBytes(Path.Combine(RepositoryRoot.find (), "db/baseline.sql"))

    Array.append
        baseline
        (Encoding.UTF8.GetBytes
            "\nCOMMENT ON SCHEMA claimgrind IS 'Synthetic altered baseline refusal control';\n")

let private differentChecksum () =
    let baseline =
        File.ReadAllBytes(Path.Combine(RepositoryRoot.find (), "db/baseline.sql"))

    Array.append baseline (Encoding.UTF8.GetBytes "\n-- Synthetic checksum control.\n")

let private baselineWithIdentity identity =
    let source =
        File.ReadAllText(Path.Combine(RepositoryRoot.find (), "db/baseline.sql"))

    let changed =
        source.Replace(Baseline.identifier, identity, StringComparison.Ordinal)

    Expect.isTrue (changed <> source) "The negative control changes the baseline identity"
    changed

let private historicalBaseline identity format () =
    let replace before after (source: string) =
        let changed = source.Replace(before, after, StringComparison.Ordinal)
        Expect.isTrue (changed <> source) ($"The negative control changes {before}")
        changed

    let current = InstallationFormat.Current

    baselineWithIdentity identity
    |> replace $"CHECK (installation_format = {current})" $"CHECK (installation_format = {format})"
    |> replace $"CHECK (installation_format={current})" $"CHECK (installation_format={format})"
    |> replace $"OR p_format<>{current}\n" $"OR p_format<>{format}\n"
    |> Encoding.UTF8.GetBytes

let private incompatibleWitness identity =
    async {
        let! database = PostgresFixture.createDurableWithOwner () |> Async.AwaitTask
        let earlier = PostgresFixture.createWitness ()

        try
            let oldSql =
                (PostgresFixture.witnessSchema ()).Replace(Baseline.identifier, identity)

            let! runtime, owner =
                PostgresFixture.setupWitnessFrom oldSql earlier token |> Async.AwaitTask

            use oldWitness = NpgsqlDataSource.Create owner

            let! primary =
                DatabaseSession.read database.OwnerSource token (fun connection ->
                    WitnessPrimary.read connection token)
                |> Async.AwaitTask

            let! before = dump earlier.Container |> Async.AwaitTask
            let! mainBefore = dump database.Container |> Async.AwaitTask

            let! opened =
                Runtime.openWitnessedConnection
                    (PostgresFixture.runtimeConnectionString database)
                    runtime
                    database.MasterKey
                    PostgresFixture.ledgerKey
                    token
                |> Async.AwaitTask

            match opened with
            | Error RuntimeOpenFault.WitnessMismatch -> ()
            | Error other -> failtestf "Expected incompatibility, got %A" other
            | Ok runtime ->
                runtime.Dispose()
                failtest "Earlier witness must not be admitted"

            let! enrollRefused =
                task {
                    try
                        let! _ =
                            WitnessEnrollment.enroll
                                database.OwnerSource
                                oldWitness
                                PostgresFixture.ledgerKey
                                database.Installation.InstallationId
                                token

                        return false
                    with :? OperatorFaultException as error ->
                        return
                            error.Fault =
                                ClaimGrind.Application.Contracts.OperatorFault.WitnessMismatch
                }
                |> Async.AwaitTask

            Expect.isTrue enrollRefused "Earlier witness cannot be enrolled"

            let! restoreRefused =
                task {
                    try
                        let! _ =
                            WitnessRestore.fence
                                oldWitness
                                primary.SystemId
                                database.Installation.InstallationId
                                (Guid.NewGuid())
                                token

                        return false
                    with :? OperatorFaultException as error ->
                        return
                            error.Fault =
                                ClaimGrind.Application.Contracts.OperatorFault.WitnessMismatch
                }
                |> Async.AwaitTask

            Expect.isTrue restoreRefused "Earlier witness cannot supply restore evidence"

            let! after = dump earlier.Container |> Async.AwaitTask
            let! mainAfter = dump database.Container |> Async.AwaitTask
            Expect.equal after before "Earlier witness remains byte-identical"
            Expect.equal mainAfter mainBefore "No change to the final primary"
        finally
            earlier.DisposeAsync().AsTask().GetAwaiter().GetResult()
            database.Fixture.Dispose()
    }

[<Tests>]
let tests =
    testList
        "baseline admission preserves incompatible installations"
        [
            for identity in
                [
                    "claimgrind-format-12-payment-corrections"
                    "claimgrind-format-13-work-digest-authorization"
                    "claimgrind-format-13-typed-case-selection"
                    "claimgrind-format-14-field-admission"
                    // The development identity whose ledger signatures and witness functions the
                    // current format replaced.
                    "claimgrind-format-5-witness-anchor"
                    // The development identity whose disclosure signatures covered only content.
                    "claimgrind-format-6-attributed-anchor"
                    // The development identity whose witness took unauthenticated acknowledgements.
                    "claimgrind-format-7-signed-disclosure-link"
                    // The development identity whose witness administration was the owner's login.
                    "claimgrind-format-8-keyed-witness"
                    // Releases 0.3.0 and 0.4.0, which cannot read the record of ended access.
                    "claimgrind-format-9-witness-administration"
                    // Release 0.5.0, whose witness stores correction reasons that verify cannot read.
                    "claimgrind-format-10-ended-access"
                ] do
                testCaseAsync
                    ($"witness identity {identity} refuses runtime enrollment and restore without mutation")
                    (incompatibleWitness identity)
            testCaseAsync
                "a synthetic baseline differing by one SQL statement is refused untouched"
                (refusedInstallation
                    Baseline.identifier
                    (int16 InstallationFormat.Current)
                    alteredBaseline)
            testCaseAsync
                "the previous canonical-scalar format 1 refuses without mutation"
                (let identity = "claimgrind-format-1-canonical-scalars"
                 refusedInstallation identity 1s (historicalBaseline identity 1s))
            testCaseAsync
                "format 12 refuses without mutation"
                (let identity = "claimgrind-format-12-payment-corrections"
                 refusedInstallation identity 12s (historicalBaseline identity 12s))
            for identity in
                [
                    "claimgrind-format-13-case-identity"
                    "claimgrind-format-13-work-digest-authorization"
                    "claimgrind-format-13-typed-case-selection"
                ] do
                testCaseAsync
                    ($"register identity {identity} refuses without mutation")
                    (refusedInstallation identity 13s (historicalBaseline identity 13s))
            testCaseAsync
                "the earlier development identity format-5-witness-anchor refuses without mutation"
                (let identity = "claimgrind-format-5-witness-anchor"

                 refusedInstallation identity (int16 InstallationFormat.Current) (fun () ->
                     baselineWithIdentity identity |> Encoding.UTF8.GetBytes))
            testCaseAsync
                "the earlier development identity format-6-attributed-anchor refuses without mutation"
                (let identity = "claimgrind-format-6-attributed-anchor"

                 refusedInstallation identity (int16 InstallationFormat.Current) (fun () ->
                     baselineWithIdentity identity |> Encoding.UTF8.GetBytes))
            testCaseAsync
                "the earlier development identity format-7-signed-disclosure-link refuses without mutation"
                (let identity = "claimgrind-format-7-signed-disclosure-link"

                 refusedInstallation identity (int16 InstallationFormat.Current) (fun () ->
                     baselineWithIdentity identity |> Encoding.UTF8.GetBytes))
            testCaseAsync
                "the earlier development identity format-8-keyed-witness refuses without mutation"
                (let identity = "claimgrind-format-8-keyed-witness"

                 refusedInstallation identity (int16 InstallationFormat.Current) (fun () ->
                     baselineWithIdentity identity |> Encoding.UTF8.GetBytes))
            testCaseAsync
                "format 3 of releases 0.3.0 and 0.4.0 refuses without mutation"
                (let identity = "claimgrind-format-9-witness-administration"
                 refusedInstallation identity 3s (historicalBaseline identity 3s))
            testCaseAsync
                "format 4 of release 0.5.0 refuses without mutation"
                (let identity = "claimgrind-format-10-ended-access"
                 refusedInstallation identity 4s (historicalBaseline identity 4s))
            testCaseAsync
                "the earlier attachment-preview format 14 identity refuses without mutation"
                (let identity = "claimgrind-format-14-attachment-preview-projection"
                 refusedInstallation identity 14s (historicalBaseline identity 14s))
            testCaseAsync
                "the current format with a different installation identity refuses without mutation"
                (let format = InstallationFormat.Current
                 let incompatible = $"claimgrind-format-{format}-incompatible-grammar"

                 refusedInstallation incompatible (int16 format) (fun () ->
                     baselineWithIdentity incompatible |> Encoding.UTF8.GetBytes))
            testCaseAsync
                "an earlier development baseline with the same format and a different checksum refuses untouched"
                (refusedInstallation
                    Baseline.identifier
                    (int16 InstallationFormat.Current)
                    differentChecksum)
        ]
