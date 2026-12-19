/// The recovery witness anchors the ledger and bounds what the primary reports. A register rolled
/// back behind the anchor (a volume or snapshot restore outside the recorded restore procedure)
/// must be detected, and a stolen witness runtime login must not be able to move the witness's
/// positions backwards or its digest dates into the future.
module ClaimGrind.IntegrationTests.WitnessAnchorTests

open System
open System.Threading.Tasks
open Expecto
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Verification
open ClaimGrind.Domain
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private event =
    {
        ActorId = ActorId.create (Guid.Parse "4b1c0f0e-9a51-4c51-8d2b-3e1f6a7c9d02") |> Option.get
        Kind = DisclosureKind.CaseRead
        CaseId = None
        AttachmentId = None
        Outcome = DisclosureOutcome.Succeeded
        Export = None
        Page = None
    }

let private disclose (witnessed: WitnessedDatabase) =
    task {
        match! witnessed.WitnessedStore.RecordDisclosure(event, token) with
        | Ok() -> ()
        | Error failure -> failtestf "A witnessed disclosure was not recorded: %A" failure
    }

let private scalar<'T> (source: NpgsqlDataSource) statement (parameters: objnull array) =
    task {
        use! connection = source.OpenConnectionAsync()
        let! rows = DatabaseSession.rows connection statement parameters token
        return DatabaseSession.value<'T> 0 rows.Head
    }

/// The enrolled primary's identity, as the witness runtime login passes it.
let private identity (witnessed: WitnessedDatabase) : objnull array =
    [|
        box witnessed.Register.Installation.InstallationId
        box witnessed.Enrolled.Generation
        box witnessed.Enrolled.SystemId
        box witnessed.Enrolled.Timeline
        box witnessed.Enrolled.PrimaryId
    |]

let private recordedLsn (witnessed: WitnessedDatabase) =
    scalar<string>
        witnessed.WitnessOwner
        "SELECT disclosure_lsn::text FROM claimgrind_witness.installations WHERE installation=$1"
        [| box witnessed.Register.Installation.InstallationId |]

let private nextPosition (witnessed: WitnessedDatabase) =
    task {
        let! through =
            scalar<int64>
                witnessed.WitnessOwner
                "SELECT coalesce(max(id),0) FROM claimgrind_witness.disclosures WHERE installation=$1"
                [| box witnessed.Register.Installation.InstallationId |]

        return through + 1L, Security.Cryptography.RandomNumberGenerator.GetBytes 32
    }

/// The writer's ledger anchoring, as its authority check performs it.
let private anchorLedger (witnessed: WitnessedDatabase) =
    ContinuousVerification.anchor
        witnessed.Register.AuditorSource
        witnessed.Register.RuntimeSource
        witnessed.Register.Installation
        witnessed.Evidence
        witnessed.Enrolled
        token

let private anchoredSequence (witnessed: WitnessedDatabase) =
    scalar<int64>
        witnessed.WitnessOwner
        "SELECT ledger_sequence FROM claimgrind_witness.anchor($1,NULL)"
        [| box witnessed.Register.Installation.InstallationId |]

let private lsnRegressionRefused =
    withWitness (fun witnessed ->
        task {
            do! disclose witnessed
            let! recorded = recordedLsn witnessed
            let! id, hash = nextPosition witnessed

            let! accepted =
                scalar<bool>
                    witnessed.Evidence.Source
                    "SELECT claimgrind_witness.acknowledge_disclosure($1,$2,$3,$4,$5,'0/1'::pg_lsn,$6,$7)"
                    (Array.append (identity witnessed) [| box id; box hash |])

            Expect.isFalse accepted "A flushed position below the recorded one is refused"
            let! after = recordedLsn witnessed
            Expect.equal after recorded "The recorded position is unchanged"

            let! held =
                scalar<int64>
                    witnessed.WitnessOwner
                    "SELECT count(*) FROM claimgrind_witness.disclosures WHERE installation=$1 AND id=$2"
                    [| box witnessed.Register.Installation.InstallationId; box id |]

            Expect.equal held 0L "The refused position is not recorded"
        })

let private futureDispatchRefused =
    withWitness (fun witnessed ->
        task {
            do! disclose witnessed
            let! recorded = recordedLsn witnessed
            let today = DateOnly.FromDateTime DateTime.UtcNow
            let far = today.AddDays 30
            let! id, hash = nextPosition witnessed

            let dispatch (scheduled: DateOnly) (authorized: DateOnly) id (hash: byte array) =
                scalar<bool>
                    witnessed.Evidence.Source
                    "SELECT claimgrind_witness.acknowledge_dispatch($1,$2,$3,$4,$5,$6::pg_lsn,$7,$8,$9,$10)"
                    (Array.append
                        (identity witnessed)
                        [| box recorded; box scheduled; box authorized; box id; box hash |])

            let! future = dispatch far far id hash
            Expect.isFalse future "A dispatch authorized a month ahead is refused"

            let! unmoved =
                scalar<bool>
                    witnessed.WitnessOwner
                    "SELECT latest_occurrence IS NULL FROM claimgrind_witness.installations WHERE installation=$1"
                    [| box witnessed.Register.Installation.InstallationId |]

            Expect.isTrue unmoved "The latest occurrence does not move"

            let! opened =
                scalar<bool>
                    witnessed.Evidence.Source
                    "SELECT claimgrind_witness.dispatch_open($1,$2,$3,$4,$5,$6)"
                    (Array.append (identity witnessed) [| box today |])

            Expect.isTrue opened "Today's digest stays open"

            let! current = dispatch today today id hash
            Expect.isTrue current "A dispatch authorized today is acknowledged"
        })

let private ledgerAnchorForwardOnly =
    withWitness (fun witnessed ->
        task {
            do! disclose witnessed

            let! _ =
                grantCaseWork
                    witnessed.Register.Fixture
                    (core witnessed.Register.Fixture witnessed.Register.Fixture.Owner)

            let! anchored = anchorLedger witnessed
            Expect.equal anchored (Ok()) "A consistent register is anchored"
            let! sequence = anchoredSequence witnessed
            let! recorded = recordedLsn witnessed

            let acknowledge (sequence: int64) (hash: byte array) =
                scalar<bool>
                    witnessed.Evidence.Source
                    "SELECT claimgrind_witness.acknowledge_ledger($1,$2,$3,$4,$5,$6::pg_lsn,$7,$8)"
                    (Array.append (identity witnessed) [| box recorded; box sequence; box hash |])

            let other = Security.Cryptography.RandomNumberGenerator.GetBytes 32
            let! lower = acknowledge (sequence - 1L) other
            Expect.isFalse lower "A lower ledger position is refused"
            let! rewritten = acknowledge sequence other
            Expect.isFalse rewritten "Another hash at the anchored position is refused"
            let! after = anchoredSequence witnessed
            Expect.equal after sequence "The anchor does not move backwards"
        })

/// Copies the register database as it is now, as a volume or VM snapshot would.
let private snapshot (database: PostgresFixture.Database) name =
    task {
        let settings =
            NpgsqlConnectionStringBuilder(database.Container.GetConnectionString())

        let! result =
            database.Container.ExecAsync(
                [|
                    "sh"
                    "-c"
                    $"createdb -U {settings.Username} {name} && pg_dump -U {settings.Username} -d {settings.Database} | psql -U {settings.Username} -v ON_ERROR_STOP=1 -q -d {name} && psql -U {settings.Username} -v ON_ERROR_STOP=1 -q -d {name} -c 'ALTER DATABASE {name} OWNER TO claimgrind_owner'"
                |]
            )

        Expect.equal result.ExitCode (Nullable 0L) $"The snapshot was taken: {result.Stderr}"
    }

let private restored (connection: string) name =
    NpgsqlDataSource.Create(
        NpgsqlConnectionStringBuilder(connection, Database = name).ConnectionString
    )

/// The register is snapshotted, then moves on and is anchored there; the snapshot is then
/// brought back as though the volume had been rolled back.
let private rolledBack work =
    withWitness (fun witnessed ->
        task {
            let database = witnessed.Register
            do! snapshot database "rolled_back"

            let! _ =
                grantCaseWork database.Fixture (core database.Fixture database.Fixture.Owner)

            let! anchored = anchorLedger witnessed
            Expect.equal anchored (Ok()) "The register is anchored after it moved on"

            use admin =
                restored (PostgresFixture.adminConnection database.Container) "rolled_back"

            use auditor =
                restored (PostgresFixture.auditorConnection database.Container) "rolled_back"

            use runtime =
                restored (PostgresFixture.runtimeConnection database.Container) "rolled_back"

            do! work witnessed admin auditor runtime
        })

let private verifyRolledBack admin (witnessed: WitnessedDatabase) =
    Verification.verify
        admin
        witnessed.Register.MasterKey
        None
        (Some witnessed.WitnessOwner)
        DateTimeOffset.UtcNow
        token

let private rollbackDetectedByVerify =
    rolledBack (fun witnessed admin _ _ ->
        task {
            let! without =
                Verification.verify
                    admin
                    witnessed.Register.MasterKey
                    None
                    None
                    DateTimeOffset.UtcNow
                    token

            match without with
            | VerificationResult.Verified _ -> ()
            | other -> failtestf "The snapshot is a consistent register on its own: %A" other

            let! verification = verifyRolledBack admin witnessed

            match verification with
            | VerificationResult.Diverged found ->
                Expect.equal
                    found.Finding
                    VerificationFinding.LedgerAnchor
                    "verify names the ledger anchor"
            | VerificationResult.Verified _ ->
                failtest "verify accepted a register rolled back behind the witness anchor"
        })

let private rollbackDetectedByAudit =
    rolledBack (fun witnessed _ auditor runtime ->
        task {
            let! checkedAnchor =
                ContinuousVerification.anchor
                    auditor
                    runtime
                    witnessed.Register.Installation
                    witnessed.Evidence
                    witnessed.Enrolled
                    token

            match checkedAnchor with
            | Error found ->
                Expect.equal
                    found.Finding
                    VerificationFinding.LedgerAnchor
                    "The authority check names the ledger anchor"
            | Ok() -> failtest "The authority check anchored a rolled-back register"

            let! sequence = anchoredSequence witnessed

            let! head =
                scalar<int64>
                    witnessed.Register.AdminSource
                    "SELECT sequence FROM claimgrind.ledger_head"
                    [||]

            Expect.equal sequence head "The anchor stays at the register's real head"
        })

let private correctionRecorded =
    rolledBack (fun witnessed admin _ _ ->
        task {
            let installation = witnessed.Register.Installation.InstallationId

            let! sequence, hash =
                task {
                    use! connection = admin.OpenConnectionAsync()

                    let! rows =
                        DatabaseSession.rows
                            connection
                            "SELECT sequence,entry_hash FROM claimgrind.ledger_head"
                            [||]
                            token

                    return
                        DatabaseSession.value<int64> 0 rows.Head,
                        DatabaseSession.value<byte array> 1 rows.Head
                }

            let correct (source: NpgsqlDataSource) =
                scalar<int64>
                    source
                    "SELECT claimgrind_witness.correct_anchor($1,'Synthetic rollback accepted after investigation.',$2,$3)"
                    [| box installation; box sequence; box hash |]

            Expect.throwsT<PostgresException>
                (fun () -> (correct witnessed.Evidence.Source).GetAwaiter().GetResult() |> ignore)
                "The witness runtime login cannot correct the anchor"

            let! recorded = correct witnessed.WitnessOwner
            Expect.isGreaterThan recorded 0L "The correction is recorded"

            let! verification = verifyRolledBack admin witnessed

            match verification with
            | VerificationResult.Verified _ -> ()
            | other -> failtestf "The corrected anchor holds: %A" other

            for statement in
                [
                    "UPDATE claimgrind_witness.corrections SET reason='rewritten'"
                    "DELETE FROM claimgrind_witness.corrections"
                    "TRUNCATE claimgrind_witness.corrections"
                ] do
                Expect.throwsT<PostgresException>
                    (fun () ->
                        task {
                            use! connection = witnessed.WitnessOwner.OpenConnectionAsync()
                            let! _ = DatabaseSession.execute connection statement [||] token
                            return ()
                        }
                        |> fun work -> work.GetAwaiter().GetResult())
                    $"A correction is permanent: {statement}"
        })

let private concurrentDisclosuresAcknowledge =
    withWitness (fun witnessed ->
        task {
            // The witness client admits RecoveryWitness.WorkloadCapacity calls at once; the writer's
            // request gate keeps concurrent disclosures within it.
            for _ in 1..12 do
                let! results =
                    Array.init RecoveryWitness.WorkloadCapacity (fun _ ->
                        witnessed.WitnessedStore.RecordDisclosure(event, token))
                    |> Task.WhenAll

                for result in results do
                    match result with
                    | Ok() -> ()
                    | Error failure ->
                        failtestf
                            "A disclosure racing others for the witness was refused: %A"
                            failure
        })

let private freshPositionRetried =
    task {
        let primary flushed =
            {
                Generation = Guid.Parse "a4f0c6a2-2b51-4f1e-9f6d-0e6c8e1f2a10"
                PrimaryId = Guid.Parse "b5e1d7b3-3c62-4a2f-8a7e-1f7d9f2a3b21"
                SystemId = 7L
                Timeline = "00000001"
                Flushed = flushed
                CredentialFloor = None
            }

        let admitted = primary "0/10"
        let mutable seen = []

        let attempt (candidate: WitnessPrimary) =
            seen <- seen @ [ candidate.Flushed ]

            Task.FromResult(
                if candidate.Flushed = "0/30" then
                    WitnessAdmission.Active
                else
                    WitnessAdmission.Inactive
            )

        let! fresh =
            WitnessAcknowledgement.withFreshPosition
                (fun () -> Task.FromResult(primary "0/30"))
                admitted
                (primary "0/20")
                attempt

        Expect.equal fresh WitnessAdmission.Active "A refusal is retried at a fresh position"
        Expect.equal seen [ "0/20"; "0/30" ] "The retry uses the fresh read"
        seen <- []

        let! never =
            WitnessAcknowledgement.withFreshPosition
                (fun () -> Task.FromResult(primary "0/20"))
                admitted
                (primary "0/20")
                attempt

        Expect.equal never WitnessAdmission.Inactive "A primary still behind stays refused"
        Expect.equal seen.Length 3 "Retries are bounded"
        seen <- []

        let! moved =
            WitnessAcknowledgement.withFreshPosition
                (fun () ->
                    Task.FromResult
                        { primary "0/30" with
                            Timeline = "00000002"
                        })
                admitted
                (primary "0/20")
                attempt

        Expect.equal moved WitnessAdmission.Inactive "Another primary is never acknowledged"
        Expect.equal seen [ "0/20" ] "Another primary is not attempted"
    }

/// Witness functions pin pg_temp last, and a function the witness owner creates later carries no
/// PUBLIC EXECUTE, so the witness runtime login cannot call it.
let private functionHygiene =
    withWitness (fun witnessed ->
        task {
            let! unpinned =
                scalar<int64>
                    witnessed.WitnessOwner
                    "SELECT count(*) FROM pg_catalog.pg_proc p WHERE p.pronamespace='claimgrind_witness'::regnamespace AND NOT COALESCE('search_path=pg_catalog, pg_temp' = ANY(p.proconfig), false)"
                    [||]

            Expect.equal
                unpinned
                0L
                "Every witness function pins search_path to pg_catalog, pg_temp"

            use! connection = witnessed.WitnessOwner.OpenConnectionAsync()

            let! _ =
                DatabaseSession.execute
                    connection
                    "CREATE FUNCTION claimgrind_witness.scratch_probe() RETURNS integer LANGUAGE sql SET search_path=pg_catalog, pg_temp AS 'SELECT 1'"
                    [||]
                    token

            let! callable =
                scalar<bool>
                    witnessed.WitnessOwner
                    "SELECT has_function_privilege('claimgrind_witness_runtime','claimgrind_witness.scratch_probe()','EXECUTE')"
                    [||]

            Expect.isFalse
                callable
                "A later owner function grants the runtime nothing through PUBLIC"
        })

[<Tests>]
let tests =
    testSequenced
    <| testList
        "recovery witness anchoring"
        [
            testCaseAsync
                "an acknowledged flushed position below the recorded one is refused"
                lsnRegressionRefused
            testCaseAsync
                "a digest dispatch authorized far in the future is refused"
                futureDispatchRefused
            testCaseAsync "the ledger anchor moves forward only" ledgerAnchorForwardOnly
            testCaseAsync
                "verify detects a register rolled back behind the ledger anchor"
                rollbackDetectedByVerify
            testCaseAsync
                "the authority check detects a register rolled back behind the ledger anchor"
                rollbackDetectedByAudit
            testCaseAsync
                "an owner correction re-anchors, is recorded and is permanent"
                correctionRecorded
            testCaseAsync
                "disclosures racing for the witness are all acknowledged"
                concurrentDisclosuresAcknowledge
            testCaseAsync
                "witness functions pin pg_temp and later functions grant PUBLIC nothing"
                functionHygiene
            testCaseTask
                "a refused acknowledgement is retried at a fresh position, boundedly"
                (fun () -> freshPositionRetried)
        ]
