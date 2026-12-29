module internal ClaimGrind.IntegrationTests.VerificationSupport

open ClaimGrind.ValueFormat
open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Threading
open Expecto
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport.StoreFixtures

let token = CancellationToken.None

let run action =
    async {
        let! database = PostgresFixture.create () |> Async.AwaitTask

        try
            do! action database |> Async.AwaitTask
        finally
            database.Fixture.Dispose()
    }

// Schema-only fixtures can inspect storage without claiming to be initialized installations.
let inspectSchemaStatus (database: PostgresFixture.Database) =
    DatabaseSession.read database.OwnerSource token (fun connection ->
        InstallationStatus.readConnection connection database.Installation token)

let sql (database: PostgresFixture.Database) statement parameters =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! _ = DatabaseSession.execute connection statement parameters token
        return ()
    }

/// The instant PostgreSQL stores for `at`: whole microseconds. The host clock may carry finer
/// ticks, as on Linux, and a row signed over them would not match what is stored.
let storedInstant (at: DateTimeOffset) =
    at.AddTicks(-(at.UtcTicks % TimeSpan.TicksPerMicrosecond))

/// Refuses an instant PostgreSQL would not store exactly, so a test that signs one fails on every
/// host rather than only where the clock carries sub-microsecond ticks.
let requireStoredInstant (at: DateTimeOffset) =
    if storedInstant at <> at then
        invalidArg (nameof at) "Sign only instants PostgreSQL stores exactly."

/// Override only digest time inside an owned PostgreSQL fixture.
/// Appends a case-read event recorded at `recordedAt`, signed and chained exactly as the writer
/// appends, through a connection that may insert directly: storage refuses an append outside its
/// time window, so tests build older history this way.
let signedDisclosure
    (connection: NpgsqlConnection)
    installation
    (recordedAt: DateTimeOffset)
    (actor: Guid)
    =
    task {
        requireStoredInstant recordedAt
        let! head = DisclosureStorage.head connection token

        let row: DisclosureStorage.StoredDisclosure =
            {
                EventId = Guid.NewGuid()
                RecordedAt = recordedAt
                ActorId = actor
                Kind = "CASE_READ"
                CaseId = None
                AttachmentId = None
                Outcome = "SUCCEEDED"
                ExportQuery = None
                ExportFiltered = None
                ExportPaged = None
                ExportOrder = None
                ExportGrouping = None
                ExportRowCount = None
                DisclosedCount = None
                DisclosedCases = None
                DisclosedPeople = None
            }

        let digest = DisclosureStorage.DisclosureChain.digest installation row
        let entry = DisclosureStorage.DisclosureChain.link head.Hash digest

        let! _ =
            DatabaseSession.execute
                connection
                "WITH added AS (INSERT INTO claimgrind.disclosure_trail(id,recorded_at,actor_id,kind,outcome,event_id,content_digest,signature,previous_hash,entry_hash) VALUES ($1,$2,$3,'CASE_READ','SUCCEEDED',$4,$5,$6,$7,$8) RETURNING id,entry_hash) UPDATE claimgrind.disclosure_head h SET id=added.id,entry_hash=added.entry_hash FROM added"
                [|
                    box (head.Id + 1L)
                    box recordedAt
                    box actor
                    box row.EventId
                    box digest
                    box (
                        PostgresFixture.ledgerKey.Sign(
                            DisclosureStorage.DisclosureChain.signedLink
                                installation
                                (head.Id + 1L)
                                head.Hash
                                digest
                        )
                    )
                    box head.Hash
                    box entry
                |]
                token

        return ()
    }

let setDigestClock source (instant: System.DateTimeOffset) =
    task {
        use! connection = (source: NpgsqlDataSource).OpenConnectionAsync token

        let! _ =
            DatabaseSession.execute
                connection
                """CREATE TABLE IF NOT EXISTS claimgrind.digest_test_clock (
                       singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
                       observed_at timestamptz NOT NULL);
                   GRANT SELECT ON claimgrind.digest_test_clock TO claimgrind_runtime;
                   CREATE OR REPLACE FUNCTION claimgrind.digest_observed_at() RETURNS timestamptz
                   LANGUAGE sql VOLATILE SET search_path=pg_catalog AS
                   'SELECT observed_at FROM claimgrind.digest_test_clock';
                   """
                [||]
                token

        let! _ =
            DatabaseSession.execute
                connection
                """INSERT INTO claimgrind.digest_test_clock(observed_at) VALUES ($1)
                   ON CONFLICT (singleton) DO UPDATE SET observed_at=excluded.observed_at"""
                [| box instant |]
                token

        return ()
    }

let enterMaintenance (database: PostgresFixture.Database) =
    task {
        let! mode =
            MaintenanceChanges.change
                database.AdminSource
                database.MasterKey
                (MaintenanceChange.Acquire(
                    0L,
                    System.Guid.Parse "10000000-0000-4000-8000-000000000099"
                ))
                token

        Expect.isTrue mode.State.Active "The owner explicitly pauses register writes"
    }

let position =
    function
    | VerificationResult.Verified(position, _) -> position
    | VerificationResult.Diverged _ -> failtest "Expected verified position"

let verified (database: PostgresFixture.Database) =
    task {
        let! result =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        return
            match result with
            | VerificationResult.Verified(position, _) -> position
            | VerificationResult.Diverged failure ->
                failtestf
                    "Synthetic history must verify before tampering: %A at %A"
                    failure.Finding
                    failure.Sequence
    }

let finding expected (database: PostgresFixture.Database) =
    task {
        let! result =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        match result with
        | VerificationResult.Diverged value ->
            Expect.equal value.Finding expected "Exact typed finding"
        | _ -> failtest "Tampering was not detected"
    }

/// The common fixture opens one case using the independently reviewed all-zero entropy vector.
let populatedReference = "CC-0000-0000-0000-0000-98"

let addPopulatedCase (database: PostgresFixture.Database) actor =
    task {
        let! opened =
            (ApprovedService.executeSubmission
                actor
                (((request
                    (database.Fixture)
                    (10)
                    ("synthetic-a")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))))
                (token))

        accepted opened |> ignore
        let! _ = verified database
        return ()
    }

let populated (database: PostgresFixture.Database) =
    task {
        let! actor = caseWorker database.Fixture

        let store =
            LedgerStore(
                database.RuntimeSource,
                database.Installation,
                database.Cipher,
                PostgresFixture.ledgerKey,
                Transactions.timeouts,
                caseReferenceEntropy = (fun () -> Array.zeroCreate CaseReference.EntropyBytes)
            )
            :> IStore

        do! addPopulatedCase database { actor with Store = store }
        return actor
    }

let guardedSql (database: PostgresFixture.Database) statement parameters =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let mutable refused = false

        try
            let! _ = DatabaseSession.execute connection statement parameters token in ()
        with :? PostgresException as error ->
            refused <- error.SqlState = "CC003"

        Expect.isTrue refused "The owner-level append-only guard rejects the same write"
        // Only the deliberate trigger bypass uses the superuser.
        use! corruptor = database.SuperuserSource.OpenConnectionAsync()
        use! transaction = corruptor.BeginTransactionAsync()

        let! _ =
            DatabaseSession.execute
                corruptor
                "SET LOCAL session_replication_role=replica"
                [||]
                token

        let! _ = DatabaseSession.execute corruptor statement parameters token
        do! transaction.CommitAsync()
    }

/// Read the real accepted closure; tests do not reconstruct a parallel ledger-row model.
let row (database: PostgresFixture.Database) (sequence: Sequence) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT operation_id FROM claimgrind.ledger WHERE sequence=$1"
                [| box (Sequence.value sequence) |]
                token

        let identity =
            DatabaseSession.value<Guid> 0 (List.exactlyOne rows)
            |> OperationId.create
            |> Option.get

        let! operation = OperationStorage.find connection database.Cipher identity token

        return operation |> Option.defaultWith (fun () -> failtest "Accepted root is missing")
    }

let private updateRoot =
    "UPDATE claimgrind.ledger SET previous_hash=$2,entry_hash=$3,installation_format=$4,operation_id=$5,actor_id=$6,recorded_at=$7,business_date=$8::text::date,aggregate_kind=$9,task=$10,structure=$11::jsonb WHERE sequence=$1"

let private rootParameters (parameters: (obj | null) array) =
    Array.append [| parameters[1] |] parameters[2..11]

let private attested (root: OperationRoot) =
    LedgerAttestation.digest
        (EntryHash.toBytes root.Hash)
        (match root.Header.Authority with
         | Authority.Actor _ -> LedgerAttestation.applicationLogin
         | Authority.Operator -> LedgerAttestation.operatorLogin)

/// The rewrite holds the ledger signing key too, so it reaches the semantic check it targets.
let private replaceRoot connection cipher (signer: LedgerSigningKey) (root: OperationRoot) =
    task {
        let parameters = OperationStorage.parameters cipher root

        let! _ =
            DatabaseSession.execute connection updateRoot (rootParameters parameters) token

        let! _ =
            DatabaseSession.execute
                connection
                "UPDATE claimgrind.ledger SET signature=$2 WHERE sequence=$1"
                [| parameters[1]; box (signer.Sign(attested root)) |]
                token

        let! _ =
            DatabaseSession.execute
                connection
                "DELETE FROM claimgrind.ledger_effects WHERE operation_sequence=$1"
                [| parameters[1] |]
                token

        let! _ =
            DatabaseSession.execute
                connection
                "DELETE FROM claimgrind.ledger_compartments WHERE operation_sequence=$1"
                [| parameters[1] |]
                token

        let! _ =
            DatabaseSession.execute
                connection
                "INSERT INTO claimgrind.ledger_compartments(operation_sequence,ordinal,owner_kind,owner_id,commitment,nonce,nonce_fingerprint,payload) SELECT $1,(value->>'ordinal')::integer,value#>>'{owner,kind}',(value#>>'{owner,id}')::uuid,decode(value->>'commitment','hex'),decode(value->>'nonce','hex'),decode(value->>'nonceFingerprint','hex'),decode(value->>'payload','hex') FROM jsonb_array_elements($2::jsonb)"
                [| parameters[1]; parameters[13] |]
                token

        let! _ =
            DatabaseSession.execute
                connection
                "INSERT INTO claimgrind.ledger_effects(operation_sequence,effect_index,aggregate_kind,aggregate_id,part_kind,part_id,revision,natural_key,retained,erases_kind,erases_id,compartment) SELECT $1,(ordinal-1)::integer,value#>>'{aggregate,kind}',(value#>>'{aggregate,id}')::uuid,value#>>'{part,kind}',(value#>>'{part,id}')::uuid,(value->>'revision')::bigint,value->>'naturalKey',value->'retained',value#>>'{erases,kind}',(value#>>'{erases,id}')::uuid,(value->>'compartment')::integer FROM jsonb_array_elements($2::jsonb) WITH ORDINALITY AS effect(value,ordinal)"
                [| parameters[1]; parameters[12] |]
                token

        return ()
    }

/// Rehash restorable public closure, including deliberately unavailable private contents.
/// Independent expected hash vectors remain with the RecordFormat owner tests.
let rehashed
    (header: OperationHeader)
    task
    binding
    retained
    (effects: RecordedPart list)
    (compartments: Compartment list)
    =
    let u32 value =
        let bytes = Array.zeroCreate<byte> 4
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, uint32 value)
        bytes

    let i64 value =
        let bytes = Array.zeroCreate<byte> 8
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes, value)
        bytes

    let frame (bytes: byte array) = Array.append (u32 bytes.Length) bytes

    let text (value: string) =
        System.Text.Encoding.UTF8.GetBytes value |> frame

    let canonical value =
        ClaimGrind.Json.CanonicalWriter.bytes value

    let effectRows =
        effects
        |> List.mapi (fun index effect ->
            index, (OperationPublicCodecs.effect header index).Write effect |> canonical)

    let publicBytes =
        OperationPublicCodecs.structure.Write(binding, retained) |> canonical

    let bytes =
        Array.concat
            [
                text "ClaimGrind.Operation"
                u32 InstallationFormat.Current
                text InstallationFormat.Identity
                header.InstallationId.ToByteArray(true)
                i64 (Sequence.value header.Sequence)
                EntryHash.toBytes header.PreviousHash
                (OperationId.value header.OperationId).ToByteArray(true)
                (match header.Authority with
                 | Authority.Actor actor ->
                     Array.append [| 1uy |] ((ActorId.value actor).ToByteArray(true))
                 | Authority.Operator -> [| 2uy |])
                i64 header.RecordedAt.UtcTicks
                (match header.BusinessDate with
                 | None -> [| 0uy |]
                 | Some date -> Array.append [| 1uy |] (u32 date.DayNumber))
                text (TaskId.token task)
                BindingCodecs.binding.Write binding |> canonical |> frame
                InputMapCodecs.stored.Write retained |> canonical |> frame
                u32 effects.Length
                effectRows
                |> List.map (fun (index, bytes) -> Array.append (u32 index) (frame bytes))
                |> Array.concat
                u32 compartments.Length
                compartments
                |> List.map (fun (value: Compartment) ->
                    Array.append
                        (CompartmentDescriptor.value value.Descriptor |> canonical |> frame)
                        value.Commitment)
                |> Array.concat
            ]

    let hash =
        System.Security.Cryptography.SHA256.HashData bytes
        |> EntryHash.ofBytes
        |> Option.get

    OperationRoot.restore header (TaskId.token task) publicBytes effectRows compartments hash
    |> Result.defaultWith (fun error -> failtestf "Restorable root rehash: %A" error)

/// Tamper only an owned fixture, proving the live guard first. Rehash subsequent roots so
/// a broken link cannot conceal the independently expected semantic replay failure.
let rewrite
    (database: PostgresFixture.Database)
    sequence
    (mutate: RetainedOperation -> OperationRoot)
    =
    task {
        let! original = row database sequence
        let changed = mutate original
        use! connection = database.OwnerSource.OpenConnectionAsync()
        use! cipher = PostgresFixture.reserveCipher database token
        let mutable refused = false

        try
            let! _ =
                DatabaseSession.execute
                    connection
                    updateRoot
                    (OperationStorage.parameters cipher changed |> rootParameters)
                    token

            ()
        with :? PostgresException as error ->
            refused <- error.SqlState = "CC003"

        Expect.isTrue refused "The real append-only guard refuses the intended root rewrite"

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT operation_id FROM claimgrind.ledger WHERE sequence>=$1 ORDER BY sequence"
                [| box (Sequence.value sequence) |]
                token

        let originals = ResizeArray<RetainedOperation>()

        for raw in rows do
            let identity = DatabaseSession.value<Guid> 0 raw |> OperationId.create |> Option.get

            let! value = OperationStorage.find connection database.Cipher identity token

            originals.Add(Option.get value)

        use! rewriteCipher = PostgresFixture.reserveCipherFor database originals.Count token

        // Only the deliberate trigger bypass uses the superuser.
        use! corruptor = database.SuperuserSource.OpenConnectionAsync()
        use! transaction = corruptor.BeginTransactionAsync()

        let! _ =
            DatabaseSession.execute
                corruptor
                "SET LOCAL session_replication_role=replica"
                [||]
                token

        let mutable previous = None

        for original in originals do
            let root =
                if original.Root.Header.Sequence = sequence then
                    changed
                else
                    original.Root

            let header =
                { root.Header with
                    PreviousHash = previous |> Option.defaultValue root.Header.PreviousHash
                }

            let rewritten =
                rehashed
                    header
                    root.Structure.Task
                    root.Structure.Binding
                    root.Structure.Retained
                    root.Structure.Effects
                    root.Structure.Compartments

            do! replaceRoot corruptor rewriteCipher database.LedgerKey rewritten
            previous <- Some rewritten.Hash

        let! _ =
            DatabaseSession.execute
                corruptor
                "UPDATE claimgrind.ledger_head SET entry_hash=$1"
                [| box (EntryHash.toBytes (Option.get previous)) |]
                token

        do! transaction.CommitAsync()
    }

let recreate header task binding inputs changes nonce =
    RetainedOperation.create header task binding inputs changes (fun () -> nonce)
    |> Result.defaultWith (fun error -> failtestf "Synthetic retained values: %A" error)
    |> _.Root

/// Capture the installation/frontier checkpoint through the actual owner API after verification.
let checkpoint (database: PostgresFixture.Database) =
    task {
        let! expected = verified database

        let! current =
            LedgerAdministration.head database.AdminSource database.MasterKey token

        Expect.equal current.Position expected "Checkpoint captures the independently verified root"
        return current
    }

/// A durable database enrolled with its own recovery witness, and a store that acknowledges
/// every disclosure there, as the writer does.
[<NoComparison; NoEquality>]
type internal WitnessedDatabase =
    {
        Register: PostgresFixture.Database
        WitnessedStore: IStore
        /// The witness administration login, which administration uses.
        WitnessAdmin: NpgsqlDataSource
        /// The witness database's superuser, for tests that inspect or tamper with its tables.
        WitnessInspector: NpgsqlDataSource
        /// The writer's witness client, with the witness runtime login.
        Evidence: RecoveryWitness
        /// The connection string of that login, for tests that open their own client.
        RuntimeWitness: string
        Enrolled: WitnessPrimary
    }

let withWitness (work: WitnessedDatabase -> System.Threading.Tasks.Task<unit>) =
    async {
        let! database = PostgresFixture.createDurable () |> Async.AwaitTask
        let witness = PostgresFixture.createWitness ()

        try
            let! _ = bootstrap database.Fixture |> Async.AwaitTask

            let! runtimeWitness, witnessAdmin =
                PostgresFixture.setupWitness witness token |> Async.AwaitTask

            use owner = NpgsqlDataSource.Create witnessAdmin
            use inspector = NpgsqlDataSource.Create(witness.Container.GetConnectionString())

            let! enrolled =
                WitnessEnrollment.enroll
                    database.OwnerSource
                    owner
                    PostgresFixture.ledgerKey
                    database.Installation.InstallationId
                    token
                |> Async.AwaitTask

            use evidence =
                new RecoveryWitness(
                    NpgsqlDataSource.Create runtimeWitness,
                    database.Installation.InstallationId,
                    PostgresFixture.ledgerKey
                )

            let store =
                LedgerStore(
                    database.RuntimeSource,
                    database.Installation,
                    database.Cipher,
                    PostgresFixture.ledgerKey,
                    Transactions.timeouts,
                    witness = (evidence, enrolled)
                )
                :> IStore

            do!
                work
                    {
                        Register = database
                        WitnessedStore = store
                        WitnessAdmin = owner
                        WitnessInspector = inspector
                        Evidence = evidence
                        RuntimeWitness = runtimeWitness
                        Enrolled = enrolled
                    }
                |> Async.AwaitTask
        finally
            witness.DisposeAsync().AsTask().GetAwaiter().GetResult()
            database.Fixture.Dispose()
    }
