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

/// The HMAC the writer sends with an acknowledgement, under the test ledger key.
let private mac (witnessed: WitnessedDatabase) kind (flushed: string) fields : objnull =
    box (
        PostgresFixture.ledgerKey.AcknowledgeWitness(
            AcknowledgementMessage.message
                kind
                witnessed.Register.Installation.InstallationId
                { witnessed.Enrolled with
                    Flushed = flushed
                }
                fields
        )
    )

let private ledgerFields (head: objnull array) =
    [
        AcknowledgementMessage.int64 (unbox<int64> head[0])
        AcknowledgementMessage.field (unbox<byte array> head[1])
    ]

let private disclosureFields (id: int64) (hash: byte array) head =
    AcknowledgementMessage.int64 id
    :: AcknowledgementMessage.field hash
    :: ledgerFields head

let private recordedLsn (witnessed: WitnessedDatabase) =
    scalar<string>
        witnessed.WitnessInspector
        "SELECT disclosure_lsn::text FROM claimgrind_witness.installations WHERE installation=$1"
        [| box witnessed.Register.Installation.InstallationId |]

let private nextPosition (witnessed: WitnessedDatabase) =
    task {
        let! through =
            scalar<int64>
                witnessed.WitnessInspector
                "SELECT coalesce(max(id),0) FROM claimgrind_witness.disclosures WHERE installation=$1"
                [| box witnessed.Register.Installation.InstallationId |]

        return through + 1L, Security.Cryptography.RandomNumberGenerator.GetBytes 32
    }

/// The ledger head the witness anchors now; acknowledging it again is accepted.
let private witnessedHead (witnessed: WitnessedDatabase) : objnull array =
    task {
        use! connection = witnessed.WitnessAdmin.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT ledger_sequence,ledger_hash FROM claimgrind_witness.anchor($1)"
                [| box witnessed.Register.Installation.InstallationId |]
                token

        return [| rows.Head[0]; rows.Head[1] |]
    }
    |> fun work -> work.GetAwaiter().GetResult()

/// The writer's ledger anchoring, as its authority check performs it.
let private anchorLedger (witnessed: WitnessedDatabase) =
    ContinuousVerification.anchor
        witnessed.Register.AuditorSource
        witnessed.Register.RuntimeSource
        witnessed.Register.Installation
        witnessed.Register.Cipher.Ledger
        witnessed.Evidence
        witnessed.Enrolled
        DateTimeOffset.UtcNow
        token

let private anchoredSequence (witnessed: WitnessedDatabase) =
    scalar<int64>
        witnessed.WitnessAdmin
        "SELECT ledger_sequence FROM claimgrind_witness.anchor($1)"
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
                    "SELECT claimgrind_witness.acknowledge_disclosure($1,$2,$3,$4,$5,'0/1'::pg_lsn,$6,$7,$8,$9,$10)"
                    (Array.concat
                        [
                            identity witnessed
                            [| box id; box hash |]
                            witnessedHead witnessed
                            [|
                                mac
                                    witnessed
                                    "acknowledge_disclosure"
                                    "0/1"
                                    (disclosureFields id hash (witnessedHead witnessed))
                            |]
                        ])

            Expect.isFalse accepted "A flushed position below the recorded one is refused"
            let! after = recordedLsn witnessed
            Expect.equal after recorded "The recorded position is unchanged"

            let! held =
                scalar<int64>
                    witnessed.WitnessInspector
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
                    "SELECT claimgrind_witness.acknowledge_dispatch($1,$2,$3,$4,$5,$6::pg_lsn,$7,$8,$9,$10,$11,$12,$13)"
                    (Array.concat
                        [
                            identity witnessed
                            [| box recorded; box scheduled; box authorized; box id; box hash |]
                            witnessedHead witnessed
                            [|
                                mac
                                    witnessed
                                    "acknowledge_dispatch"
                                    recorded
                                    (AcknowledgementMessage.date scheduled
                                     :: AcknowledgementMessage.date authorized
                                     :: disclosureFields id hash (witnessedHead witnessed))
                            |]
                        ])

            let! future = dispatch far far id hash
            Expect.isFalse future "A dispatch authorized a month ahead is refused"

            let! unmoved =
                scalar<bool>
                    witnessed.WitnessInspector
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
                    "SELECT claimgrind_witness.acknowledge_ledger($1,$2,$3,$4,$5,$6::pg_lsn,$7,$8,$9)"
                    (Array.append
                        (identity witnessed)
                        [|
                            box recorded
                            box sequence
                            box hash
                            mac
                                witnessed
                                "acknowledge_ledger"
                                recorded
                                (ledgerFields [| box sequence; box hash |])
                        |])

            let other = Security.Cryptography.RandomNumberGenerator.GetBytes 32
            let! lower = acknowledge (sequence - 1L) other
            Expect.isFalse lower "A lower ledger position is refused"
            let! rewritten = acknowledge sequence other
            Expect.isFalse rewritten "Another hash at the anchored position is refused"
            let! after = anchoredSequence witnessed
            Expect.equal after sequence "The anchor does not move backwards"
        })

/// A witness login without the ledger key cannot acknowledge: an acknowledgement whose HMAC is not
/// under the key the witness holds changes nothing, even one that would raise the flushed position.
let private forgedAcknowledgementRefused =
    withWitness (fun witnessed ->
        task {
            do! disclose witnessed
            let! recorded = recordedLsn witnessed
            let! id, hash = nextPosition witnessed
            let raised = "FFFFFFFF/FFFFFFFF"

            let acknowledge (signature: objnull) =
                scalar<bool>
                    witnessed.Evidence.Source
                    "SELECT claimgrind_witness.acknowledge_disclosure($1,$2,$3,$4,$5,$6::pg_lsn,$7,$8,$9,$10,$11)"
                    (Array.concat
                        [
                            identity witnessed
                            [| box raised; box id; box hash |]
                            witnessedHead witnessed
                            [| signature |]
                        ])

            let fields = disclosureFields id hash (witnessedHead witnessed)

            let message =
                AcknowledgementMessage.message
                    "acknowledge_disclosure"
                    witnessed.Register.Installation.InstallationId
                    { witnessed.Enrolled with
                        Flushed = raised
                    }
                    fields

            let forged =
                Security.Cryptography.HMACSHA256.HashData(
                    Security.Cryptography.RandomNumberGenerator.GetBytes 32,
                    message
                )

            let! accepted = acknowledge (box forged)
            Expect.isFalse accepted "An acknowledgement under another key is refused"
            let! missing = acknowledge (DatabaseSession.parameter (None: byte array option))
            Expect.isFalse missing "An acknowledgement without an HMAC is refused"
            let! after = recordedLsn witnessed
            Expect.equal after recorded "The flushed position does not move"

            let! held =
                scalar<int64>
                    witnessed.WitnessInspector
                    "SELECT count(*) FROM claimgrind_witness.disclosures WHERE installation=$1 AND id=$2"
                    [| box witnessed.Register.Installation.InstallationId; box id |]

            Expect.equal held 0L "The forged position is not recorded"

            let! anchoredBefore = anchoredSequence witnessed
            let ahead = anchoredBefore + 1000L
            let aheadHash = Security.Cryptography.RandomNumberGenerator.GetBytes 32

            let! ledger =
                scalar<bool>
                    witnessed.Evidence.Source
                    "SELECT claimgrind_witness.acknowledge_ledger($1,$2,$3,$4,$5,$6::pg_lsn,$7,$8,$9)"
                    (Array.append
                        (identity witnessed)
                        [| box recorded; box ahead; box aheadHash; box forged |])

            Expect.isFalse ledger "A ledger acknowledgement under another key is refused"
            let! anchoredAfter = anchoredSequence witnessed
            Expect.equal anchoredAfter anchoredBefore "The ledger anchor does not move"
            let today = DateOnly.FromDateTime DateTime.UtcNow

            let! dispatch =
                scalar<bool>
                    witnessed.Evidence.Source
                    "SELECT claimgrind_witness.acknowledge_dispatch($1,$2,$3,$4,$5,$6::pg_lsn,$7,$8,$9,$10,$11,$12,$13)"
                    (Array.concat
                        [
                            identity witnessed
                            [| box recorded; box today; box today; box id; box hash |]
                            witnessedHead witnessed
                            [| box forged |]
                        ])

            Expect.isFalse dispatch "A dispatch acknowledgement under another key is refused"

            // The same acknowledgement under the ledger key is accepted, so only the HMAC differed.
            let! signed = acknowledge (mac witnessed "acknowledge_disclosure" raised fields)
            Expect.isTrue signed "The acknowledgement under the ledger key is accepted"
        })

/// The witness pins the ledger public key the register enrolled with; a register checked against a
/// witness that pinned another key is not the one the witness anchored.
let private pinnedLedgerKey =
    withWitness (fun witnessed ->
        task {
            do! disclose witnessed

            let! pinned =
                scalar<byte array>
                    witnessed.WitnessInspector
                    "SELECT ledger_public_key FROM claimgrind_witness.installations WHERE installation=$1"
                    [| box witnessed.Register.Installation.InstallationId |]

            Expect.equal
                pinned
                PostgresFixture.ledgerKey.PublicKey
                "Enrollment pins the register's ledger public key"

            let! anchored = anchorLedger witnessed
            Expect.equal anchored (Ok()) "The register matches the key it enrolled with"

            use other =
                Security.Cryptography.ECDsa.Create(
                    Security.Cryptography.ECCurve.NamedCurves.nistP256
                )

            let! _ =
                scalar<int>
                    witnessed.WitnessInspector
                    "WITH moved AS (UPDATE claimgrind_witness.installations SET ledger_public_key=$2 WHERE installation=$1 RETURNING 1) SELECT count(*)::int FROM moved"
                    [|
                        box witnessed.Register.Installation.InstallationId
                        box (other.ExportSubjectPublicKeyInfo())
                    |]

            let! repinned = anchorLedger witnessed

            match repinned with
            | Error(found, breach) ->
                Expect.equal found.Finding VerificationFinding.LedgerAnchor "Another pinned key"
                Expect.equal breach (Some LedgerAnchorBreach.OtherLedgerKey) "The key is named"
            | Ok() -> failtest "A register under another pinned key was anchored"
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
        (Some witnessed.WitnessAdmin)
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

/// The field case: a witness login records a flushed position far beyond the primary's, which
/// refuses every request until an operator corrects it. The register itself still verifies, so
/// verify must name the witness's disagreement instead of reporting it as verified.
/// A fenced restore stands in for the witness comparison only for the transition the operator named.
let private fencedRestoreNamedOnly =
    withWitness (fun witnessed ->
        task {
            let database = witnessed.Register
            let! anchored = anchorLedger witnessed
            Expect.equal anchored (Ok()) "The register is anchored"
            let transition = Guid.NewGuid()

            let! installation, primary =
                DatabaseSession.read database.AdminSource token (fun connection ->
                    task {
                        let! installation = Baseline.require connection token
                        let! primary = WitnessPrimary.read connection token
                        return installation.InstallationId, primary
                    })

            let! fenced =
                scalar<bool>
                    witnessed.WitnessAdmin
                    "SELECT claimgrind_witness.fence($1,$2,$3)"
                    [| box installation; box primary.Generation; box transition |]

            Expect.isTrue fenced "The owner fenced the current generation"

            let agreement named =
                Verification.witnessAgreement
                    database.AdminSource
                    witnessed.WitnessAdmin
                    named
                    token

            let! own = agreement (Some transition)

            Expect.equal
                own
                WitnessAgreement.RestoreFenced
                "The operator's own fence stands in for the comparison"

            let! unnamed = agreement None

            Expect.equal
                unnamed
                WitnessAgreement.Unanchored
                "An unnamed open transition compares nothing"

            let! other = agreement (Some(Guid.NewGuid()))
            Expect.equal other WitnessAgreement.Unanchored "Another transition compares nothing"
        })

let private forgedPositionNotVerified =
    withWitness (fun witnessed ->
        task {
            let database = witnessed.Register
            let! anchored = anchorLedger witnessed
            Expect.equal anchored (Ok()) "The register is anchored"

            let verify () =
                Verification.verify
                    database.AdminSource
                    database.MasterKey
                    None
                    (Some witnessed.WitnessAdmin)
                    DateTimeOffset.UtcNow
                    token

            let agreement () =
                Verification.witnessAgreement
                    database.AdminSource
                    witnessed.WitnessAdmin
                    None
                    token

            let! before = agreement ()
            Expect.equal before WitnessAgreement.Agrees "An honest witness agrees"

            let! _ =
                scalar<int>
                    witnessed.WitnessInspector
                    "WITH changed AS (UPDATE claimgrind_witness.installations SET disclosure_lsn='FFFFFFFF/FFFFFFFF' RETURNING 1) SELECT count(*)::int FROM changed"
                    [||]

            let! verified = verify ()

            match verified with
            | VerificationResult.Verified _ -> ()
            | other -> failtestf "The register itself is unchanged: %A" other

            let! forged = agreement ()

            Expect.equal
                forged
                WitnessAgreement.WitnessDiverged
                "A witness ahead of the primary's flushed position is no verified register"

            let! _ =
                scalar<int>
                    witnessed.WitnessInspector
                    "WITH changed AS (UPDATE claimgrind_witness.installations SET disclosure_lsn=NULL, primary_id=gen_random_uuid() RETURNING 1) SELECT count(*)::int FROM changed"
                    [||]

            let! other = agreement ()

            Expect.equal
                other
                WitnessAgreement.Unanchored
                "A witness holding another primary anchors none of this one's history"
        })

/// Writers acknowledge flushed positions while verify asks the witness; an honest witness is
/// never reported ahead of the primary, however the two interleave.
let private concurrentWritesNotDiverged =
    withWitness (fun witnessed ->
        task {
            let database = witnessed.Register
            use stop = new System.Threading.CancellationTokenSource()

            let writer () =
                task {
                    let mutable written = 0

                    while not stop.IsCancellationRequested do
                        // On a busy computer an acknowledgement can miss its budget. It is refused
                        // then, as the outage tests show, and does not count as written here.
                        match! witnessed.WitnessedStore.RecordDisclosure(event, token) with
                        | Ok() -> written <- written + 1
                        | Error StoreFailure.Unavailable -> ()
                        | Error failure -> failtestf "A disclosure was refused: %A" failure

                    return written
                }

            let writers =
                [ for _ in 1..4 -> System.Threading.Tasks.Task.Run<int>(fun () -> writer ()) ]

            let! agreements =
                task {
                    let results = ResizeArray()

                    for _ in 1..150 do
                        let! agreement =
                            Verification.witnessAgreement
                                database.AdminSource
                                witnessed.WitnessAdmin
                                None
                                token

                        results.Add agreement

                    return List.ofSeq results
                }

            stop.Cancel()
            let! written = System.Threading.Tasks.Task.WhenAll writers

            Expect.isGreaterThan
                (Array.sum written)
                100
                "Writers acknowledged positions throughout"

            Expect.all
                agreements
                ((=) WitnessAgreement.Agrees)
                "An honest witness always agrees with a primary that keeps flushing"
        })

/// A position acknowledged while the writer's authority check stands between the witness and the
/// primary, whichever it reads first, does not make the primary look rolled back. Each source holds
/// one connection, handed out in the order it was asked for, so the check stands still exactly there.
let private acknowledgedDuringAuditPasses =
    withWitness (fun witnessed ->
        task {
            let single (connection: string) =
                let settings = NpgsqlConnectionStringBuilder connection
                settings.MaxPoolSize <- 1
                settings.Timeout <- 60
                NpgsqlDataSource.Create settings.ConnectionString

            use runtime =
                single (PostgresFixture.runtimeConnection witnessed.Register.Container)

            let witnessSource = single witnessed.RuntimeWitness

            use evidence =
                new RecoveryWitness(
                    witnessSource,
                    witnessed.Register.Installation.InstallationId,
                    PostgresFixture.ledgerKey
                )

            do! disclose witnessed
            let! primaryHeld = runtime.OpenConnectionAsync()
            let! witnessHeld = witnessSource.OpenConnectionAsync()

            let checking =
                ContinuousVerification.anchor
                    witnessed.Register.AuditorSource
                    runtime
                    witnessed.Register.Installation
                    witnessed.Register.Cipher.Ledger
                    evidence
                    witnessed.Enrolled
                    DateTimeOffset.UtcNow
                    token

            // A check that asks the primary first has read it once this connection comes back.
            do! primaryHeld.DisposeAsync()
            let! primaryAgain = runtime.OpenConnectionAsync()
            let! before = recordedLsn witnessed
            do! disclose witnessed
            let! after = recordedLsn witnessed
            Expect.notEqual after before "The witness recorded a later position"
            Expect.isFalse checking.IsCompleted "The check waits for the witness"

            do! witnessHeld.DisposeAsync()
            do! primaryAgain.DisposeAsync()
            let! checkedAnchor = checking

            let! head =
                scalar<byte array>
                    witnessed.Register.AdminSource
                    "SELECT entry_hash FROM claimgrind.ledger_head"
                    [||]

            let anchored = witnessedHead witnessed

            Expect.equal
                (unbox<byte array> anchored[1])
                head
                "The witness anchors the entry the register holds"

            Expect.equal checkedAnchor (Ok()) "A primary that was not rolled back passes"
        })

let private rollbackDetectedByAudit =
    rolledBack (fun witnessed _ auditor runtime ->
        task {
            let! checkedAnchor =
                ContinuousVerification.anchor
                    auditor
                    runtime
                    witnessed.Register.Installation
                    witnessed.Register.Cipher.Ledger
                    witnessed.Evidence
                    witnessed.Enrolled
                    DateTimeOffset.UtcNow
                    token

            match checkedAnchor with
            | Error(found, breach) ->
                Expect.equal
                    found.Finding
                    VerificationFinding.LedgerAnchor
                    "The authority check names the ledger anchor"

                Expect.equal
                    breach
                    (Some LedgerAnchorBreach.EntryMissing)
                    "The register lacks the anchored entry"
            | Ok() -> failtest "The authority check anchored a rolled-back register"

            let! sequence = anchoredSequence witnessed

            let! head =
                scalar<int64>
                    witnessed.Register.AdminSource
                    "SELECT sequence FROM claimgrind.ledger_head"
                    [||]

            Expect.equal sequence head "The anchor stays at the register's real head"
        })

/// The register is snapshotted, then writes a ledger entry that only a disclosure acknowledgement
/// follows, with no authority check in between; the snapshot is then brought back. The restored
/// database shares the cluster's WAL, so its flushed position is already past every acknowledged
/// one, and the superuser generates more WAL before the check, as after R3.
let private rolledBackAfterDisclosure work =
    withWitness (fun witnessed ->
        task {
            let database = witnessed.Register
            do! snapshot database "rolled_back_disclosed"

            let! _ =
                grantCaseWork database.Fixture (core database.Fixture database.Fixture.Owner)

            do! disclose witnessed
            let restoredName = "rolled_back_disclosed"

            use superuser = restored (database.Container.GetConnectionString()) restoredName

            use! churn = superuser.OpenConnectionAsync()

            for statement in
                [
                    "CREATE TABLE public.churn AS SELECT g AS n, repeat('x',200) AS t FROM generate_series(1,20000) g"
                    "DROP TABLE public.churn"
                    "CHECKPOINT"
                ] do
                let! _ = DatabaseSession.execute churn statement [||] token
                ()

            use admin =
                restored (PostgresFixture.adminConnection database.Container) restoredName

            use auditor =
                restored (PostgresFixture.auditorConnection database.Container) restoredName

            use runtime =
                restored (PostgresFixture.runtimeConnection database.Container) restoredName

            do! work witnessed superuser admin auditor runtime
        })

let private authorityCheck (witnessed: WitnessedDatabase) auditor runtime =
    ContinuousVerification.anchor
        auditor
        runtime
        witnessed.Register.Installation
        witnessed.Register.Cipher.Ledger
        witnessed.Evidence
        witnessed.Enrolled
        DateTimeOffset.UtcNow
        token

let private expectLedgerAnchor expected what result =
    match result with
    | Error(found: VerificationDivergence, breach) ->
        Expect.equal found.Finding VerificationFinding.LedgerAnchor what
        Expect.equal breach (Some expected) what
    | Ok() -> failtestf "%s: the rolled-back register was anchored" what

let private disclosureAnchorsHead =
    rolledBackAfterDisclosure (fun witnessed _ admin auditor runtime ->
        task {
            let! head =
                scalar<int64>
                    witnessed.Register.AdminSource
                    "SELECT sequence FROM claimgrind.ledger_head"
                    [||]

            let! anchored = anchoredSequence witnessed
            Expect.equal anchored head "A disclosure acknowledgement anchors the committed head"
            let! checkedAnchor = authorityCheck witnessed auditor runtime

            expectLedgerAnchor
                LedgerAnchorBreach.EntryMissing
                "The authority check names the ledger anchor"
                checkedAnchor

            let! verification = verifyRolledBack admin witnessed

            match verification with
            | VerificationResult.Diverged found ->
                Expect.equal
                    found.Finding
                    VerificationFinding.LedgerAnchor
                    "verify names the ledger anchor"
            | VerificationResult.Verified _ ->
                failtest "verify accepted a register that lost a disclosure-acknowledged write"
        })

/// A primary behind a position it acknowledged is a finding even when it still holds the anchored
/// ledger entry: the witness then recorded a position this primary never flushed.
let private behindWithMatchingEntryDetected =
    withWitness (fun witnessed ->
        task {
            do! disclose witnessed
            let! healthy = anchorLedger witnessed
            Expect.equal healthy (Ok()) "The primary passes before"

            let! _ =
                scalar<int>
                    witnessed.WitnessInspector
                    "WITH changed AS (UPDATE claimgrind_witness.installations SET disclosure_lsn='FFFFFFFF/FFFFFFFF' RETURNING 1) SELECT count(*)::int FROM changed"
                    [||]

            let! checkedAnchor = anchorLedger witnessed

            expectLedgerAnchor
                LedgerAnchorBreach.PrimaryBehind
                "A primary behind a recorded position is named although its entry matches"
                checkedAnchor
        })

/// A detected rollback pauses the register: no case is served, and every later start re-detects
/// it from the witness, even after someone clears the stored pause. Each "start" opens a new
/// witnessed store and runs the writer's authority check and divergence record, as the writer's
/// startup check does.
let private rollbackRefusesReads =
    rolledBackAfterDisclosure (fun witnessed superuser _ auditor runtime ->
        task {
            let database = witnessed.Register

            let start () =
                task {
                    let fixture =
                        { database.Fixture with
                            Store =
                                LedgerStore(
                                    runtime,
                                    database.Installation,
                                    database.Cipher,
                                    PostgresFixture.ledgerKey,
                                    Transactions.timeouts,
                                    witness = (witnessed.Evidence, witnessed.Enrolled)
                                )
                        }

                    let! checkedAnchor = authorityCheck witnessed auditor runtime

                    match checkedAnchor with
                    | Error(found, _) ->
                        let! _ =
                            ContinuousVerification.record auditor AuditCheck.Authority found token

                        ()
                    | Ok() -> failtest "A start anchored the rolled-back register"

                    return core fixture database.Fixture.Owner
                }

            let listed (service: _) =
                Service.list
                    service
                    {
                        Traversal = None
                        Page = { AfterCursor = None; Limit = 50 }
                        Filter = CaseListFilter.empty<string>
                    }
                    token

            let expectRefused what outcome =
                match outcome with
                | Outcome.Failed CoreFault.StoreUnavailable -> ()
                | other -> failtestf "%s: expected the declared refusal, got %A" what other

            let! first = start ()
            let! read = listed first
            expectRefused "After detection no case is served" read
            let! second = start ()
            let! read = listed second
            expectRefused "A restart keeps the refusal" read

            let! _ =
                scalar<int64>
                    superuser
                    "WITH cleared AS (UPDATE claimgrind.register_maintenance SET pause_id=NULL RETURNING 1) SELECT count(*) FROM cleared"
                    [||]

            let! third = start ()
            let! read = listed third
            expectRefused "A start after the stored pause was cleared re-detects the rollback" read
        })

/// After the rollback the superuser appends entries of its own up to the anchored sequence, with
/// triggers off. The entry there carries another hash, so the anchor still does not hold.
let private forgedAppendDetected =
    rolledBackAfterDisclosure (fun witnessed superuser _ auditor runtime ->
        task {
            let! anchored = anchoredSequence witnessed
            use! connection = superuser.OpenConnectionAsync()
            use! transaction = connection.BeginTransactionAsync()

            let! _ =
                DatabaseSession.execute
                    connection
                    "SET LOCAL session_replication_role=replica"
                    [||]
                    token

            let! _ =
                DatabaseSession.execute
                    connection
                    """WITH RECURSIVE head AS (SELECT * FROM claimgrind.ledger ORDER BY sequence DESC LIMIT 1)
                       INSERT INTO claimgrind.ledger
                       SELECT (jsonb_populate_record(NULL::claimgrind.ledger,
                                 to_jsonb(head) || jsonb_build_object(
                                     'sequence', n,
                                     'previous_hash', '\x' || encode(sha256(int8send(n-1)),'hex'),
                                     'entry_hash', '\x' || encode(sha256(int8send(n)),'hex'),
                                     'operation_id', gen_random_uuid()))).*
                       FROM head, generate_series(head.sequence+1,$1) n"""
                    [| box anchored |]
                    token

            let! _ =
                DatabaseSession.execute
                    connection
                    "UPDATE claimgrind.ledger_head SET sequence=l.sequence,entry_hash=l.entry_hash FROM claimgrind.ledger l WHERE l.sequence=$1"
                    [| box anchored |]
                    token

            do! transaction.CommitAsync()

            let! held =
                scalar<int64> superuser "SELECT max(sequence) FROM claimgrind.ledger" [||]

            Expect.equal held anchored "The forged entries reach the anchored sequence"
            let! checkedAnchor = authorityCheck witnessed auditor runtime

            expectLedgerAnchor
                LedgerAnchorBreach.EntryDiffers
                "A forged entry at the anchored sequence does not hold the anchor"
                checkedAnchor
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
                    "SELECT claimgrind_witness.correct_anchor($1,'Synthetic rollback accepted after investigation.',$2,$3,$4)"
                    [| box installation; box sequence; box hash; box 0L |]

            Expect.throwsT<PostgresException>
                (fun () -> (correct witnessed.Evidence.Source).GetAwaiter().GetResult() |> ignore)
                "The witness runtime login cannot correct the anchor"

            let withReason (reason: string) =
                scalar<int64>
                    witnessed.WitnessAdmin
                    "SELECT claimgrind_witness.correct_anchor($1,$2,$3,$4,$5)"
                    [| box installation; box reason; box sequence; box hash; box 0L |]

            // verify repeats a permanent reason in every later reply, so none may be recorded that
            // the reply cannot carry.
            for label, reason in
                [
                    "blank", "   "
                    "longer than 500 characters only by its padding",
                    String('a', 490) + String(' ', 11)
                    "with a noncharacter", "Accepted \uFFFF"
                    "with a noncharacter of another plane", "Accepted \U0001FFFE"
                ] do
                Expect.throwsT<PostgresException>
                    (fun () -> (withReason reason).GetAwaiter().GetResult() |> ignore)
                    $"A reason {label} is refused"

            let! longest = withReason (String.replicate 500 "\U0001F4C4")
            Expect.isGreaterThan longest 0L "500 characters outside the basic plane are admitted"

            let! recorded = correct witnessed.WitnessAdmin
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
                            use! connection = witnessed.WitnessInspector.OpenConnectionAsync()
                            let! _ = DatabaseSession.execute connection statement [||] token
                            return ()
                        }
                        |> fun work -> work.GetAwaiter().GetResult())
                    $"A correction is permanent: {statement}"
        })

/// An activation, like a correction, is a permanent record: even the witness's owner cannot change,
/// delete or truncate it.
let private activationsArePermanent =
    withWitness (fun witnessed ->
        task {
            use! connection = witnessed.WitnessInspector.OpenConnectionAsync()

            let run statement =
                task {
                    let! _ = DatabaseSession.execute connection statement [||] token
                    return ()
                }

            // A row without its preparation: replication mode skips the foreign key's triggers.
            do! run "SET session_replication_role = replica"

            do!
                run
                    "INSERT INTO claimgrind_witness.activations(installation,generation,system_id,timeline,admitted_lsn,suppress_through,prior_trail_generation,kept_through) VALUES (gen_random_uuid(),gen_random_uuid(),1,'1','0/0','2026-12-22',1,0)"

            do! run "SET session_replication_role = origin"
            do! run "SET ROLE claimgrind_witness_owner"

            for statement in
                [
                    "UPDATE claimgrind_witness.activations SET kept_through=1"
                    "DELETE FROM claimgrind_witness.activations"
                    "TRUNCATE claimgrind_witness.activations"
                ] do
                let! refusal =
                    task {
                        try
                            do! run statement
                            return None
                        with :? PostgresException as error ->
                            return Some error.MessageText
                    }

                Expect.equal
                    refusal
                    (Some "witness activations are permanent")
                    $"An activation is permanent: {statement}"
        })

/// The register discloses twice and is snapshotted, then discloses once more, which the witness
/// acknowledges; the snapshot is then brought back, so its trail lacks the newest witnessed position.
let private rolledBackTrail work =
    withWitness (fun witnessed ->
        task {
            let database = witnessed.Register
            do! disclose witnessed
            do! disclose witnessed
            do! snapshot database "rolled_back_trail"
            do! disclose witnessed

            use superuser =
                restored (database.Container.GetConnectionString()) "rolled_back_trail"

            use admin =
                restored (PostgresFixture.adminConnection database.Container) "rolled_back_trail"

            do! work witnessed superuser admin
        })

/// The authority check, which runs before the writer is ready, refuses a register whose disclosure
/// trail lacks the newest position the witness anchored, while its ledger anchor still agrees.
let private trailRollbackRefusedBeforeReady =
    async {
        do!
            withWitness (fun witnessed ->
                task {
                    do! disclose witnessed
                    let! intact = anchorLedger witnessed
                    Expect.isOk intact "An intact trail passes the authority check"
                })

        do!
            rolledBackTrail (fun witnessed _ _ ->
                task {
                    let container = witnessed.Register.Container

                    use auditor =
                        restored (PostgresFixture.auditorConnection container) "rolled_back_trail"

                    use runtime =
                        restored (PostgresFixture.runtimeConnection container) "rolled_back_trail"

                    let! checkedTrail =
                        ContinuousVerification.anchor
                            auditor
                            runtime
                            witnessed.Register.Installation
                            witnessed.Register.Cipher.Ledger
                            witnessed.Evidence
                            witnessed.Enrolled
                            DateTimeOffset.UtcNow
                            token

                    match checkedTrail with
                    | Error(found, _) ->
                        Expect.equal
                            found.Finding
                            VerificationFinding.DisclosureAnchor
                            "The rolled-back trail is named"
                    | Ok() ->
                        failtest "A trail behind its witness anchor passed the authority check"
                })
    }

/// Appends one disclosure row recorded at `recordedAt`, signed by the test ledger key over the
/// content as recorded at `signedAt`: equal instants give an authentic row, different ones a row
/// whose time was rewritten with its digests recomputed but without the ledger key.
let private appendRecorded
    (witnessed: WitnessedDatabase)
    (recordedAt: DateTimeOffset)
    (signedAt: DateTimeOffset)
    =
    task {
        VerificationSupport.requireStoredInstant recordedAt
        VerificationSupport.requireStoredInstant signedAt
        let installation = witnessed.Register.Installation.InstallationId
        use! connection = witnessed.Register.OwnerSource.OpenConnectionAsync()
        let! head = DisclosureStorage.head connection token

        let stored (at: DateTimeOffset) : DisclosureStorage.StoredDisclosure =
            {
                EventId = Guid.Parse "b0a4da77-0000-4000-8000-000000000001"
                RecordedAt = at
                ActorId = Guid.Parse "b0a4da77-0000-4000-8000-000000000002"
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

        let row = stored recordedAt
        let digest = DisclosureStorage.DisclosureChain.digest installation row
        let entry = DisclosureStorage.DisclosureChain.link head.Hash digest
        let id = head.Id + 1L

        let signedLink =
            DisclosureStorage.DisclosureChain.signedLink
                installation
                id
                head.Hash
                (DisclosureStorage.DisclosureChain.digest installation (stored signedAt))

        let signature = PostgresFixture.ledgerKey.Sign signedLink

        let! _ =
            DatabaseSession.execute
                connection
                "WITH added AS (INSERT INTO claimgrind.disclosure_trail(id,recorded_at,actor_id,kind,outcome,event_id,content_digest,signature,previous_hash,entry_hash) VALUES ($1,$2,$3,'CASE_READ','SUCCEEDED',$4,$5,$6,$7,$8) RETURNING id,entry_hash) UPDATE claimgrind.disclosure_head h SET id=added.id,entry_hash=added.entry_hash FROM added"
                [|
                    box id
                    box recordedAt
                    box row.ActorId
                    box row.EventId
                    box digest
                    box signature
                    box head.Hash
                    box entry
                |]
                token

        // The stored digest and link are consistent with the stored row; only the signature can
        // tell a rewritten time.
        let verifies =
            witnessed.Register.Cipher.Ledger.Verifies(
                DisclosureStorage.DisclosureChain.signedLink installation id head.Hash digest,
                signature
            )

        return verifies
    }

/// Removes trail rows through `id` as the superuser with triggers off: what pruning would remove,
/// or a deletion that bypasses it.
let private removeThrough (witnessed: WitnessedDatabase) (id: int64) =
    task {
        use! superuser = witnessed.Register.SuperuserSource.OpenConnectionAsync()

        let! _ =
            DatabaseSession.execute superuser "SET session_replication_role=replica" [||] token

        let! _ =
            DatabaseSession.execute
                superuser
                "DELETE FROM claimgrind.disclosure_trail WHERE id<=$1"
                [| box id |]
                token

        return ()
    }

/// One witnessed disclosure at position 1, then a row the witness never anchored at position 2,
/// then position 1 removed, so the trail no longer holds the witness's newest position.
let private pastAnchor recordedAt signedAt =
    task {
        let mutable outcome = None

        do!
            withWitness (fun witnessed ->
                task {
                    do! disclose witnessed
                    let! verifies = appendRecorded witnessed recordedAt signedAt
                    do! removeThrough witnessed 1L
                    let! checkedTrail = anchorLedger witnessed
                    outcome <- Some(verifies, checkedTrail)
                })

        return Option.get outcome
    }

let private refusedAsAnchor checkedTrail message =
    match checkedTrail with
    | Error(found: VerificationDivergence, _: LedgerAnchorBreach option) ->
        Expect.equal found.Finding VerificationFinding.DisclosureAnchor message
    | Ok() -> failtest message

/// A recent row after a deleted witnessed position is no pruning boundary.
let private deletionPastAnchorRefused =
    async {
        let now = VerificationSupport.storedInstant DateTimeOffset.UtcNow
        let! verifies, checkedTrail = pastAnchor now now |> Async.AwaitTask
        Expect.isTrue verifies "The remaining row is authentic"
        refusedAsAnchor checkedTrail "Rows deleted past the witness's position are named"
    }

/// An authentic row recorded before the retention cutoff is the boundary pruning keeps.
let private prunedPastAnchorPasses =
    async {
        let expired =
            (VerificationSupport.storedInstant DateTimeOffset.UtcNow)
                .AddMonths(-(DisclosureTrail.retentionMonths + 1))

        let! verifies, checkedTrail = pastAnchor expired expired |> Async.AwaitTask
        Expect.isTrue verifies "The boundary row is authentic"
        Expect.isOk checkedTrail "A trail pruned past the witness's position passes"
    }

/// The same expired-looking boundary, but signed over its true, recent time: its digest and link
/// agree with the rewritten row, and only the signature check can refuse it.
let private forgedBoundaryRefused =
    async {
        let now = VerificationSupport.storedInstant DateTimeOffset.UtcNow
        let expired = now.AddMonths(-(DisclosureTrail.retentionMonths + 1))
        let! verifies, checkedTrail = pastAnchor expired now |> Async.AwaitTask
        Expect.isFalse verifies "The rewritten boundary's signature does not verify"
        refusedAsAnchor checkedTrail "A boundary whose time was rewritten is named"
    }

let private correctionReason =
    "Synthetic trail rollback accepted after investigation."

/// Corrects the anchor to the rolled-back register's ledger head, keeping trail positions through
/// `kept`; returns the rolled-back trail's head.
let private correctRolledBack (witnessed: WitnessedDatabase) (admin: NpgsqlDataSource) kept =
    task {
        use! connection = admin.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT l.sequence,l.entry_hash,d.id FROM claimgrind.ledger_head l CROSS JOIN claimgrind.disclosure_head d"
                [||]
                token

        let row = rows.Head
        let trailHead = DatabaseSession.value<int64> 2 row

        let! _ =
            scalar<int64>
                witnessed.WitnessAdmin
                "SELECT claimgrind_witness.correct_anchor($1,$2,$3,$4,$5)"
                [|
                    box witnessed.Register.Installation.InstallationId
                    box correctionReason
                    box (DatabaseSession.value<int64> 0 row)
                    box (DatabaseSession.value<byte array> 1 row)
                    box (kept trailHead: int64)
                |]

        return trailHead
    }

/// A correction starts a new trail generation without hiding the one it replaced: verify keeps
/// checking the replaced generation's positions up to the one the owner kept, and lists the
/// correction with the positions past it on every run.
let private correctionKeepsEarlierTrail =
    rolledBackTrail (fun witnessed superuser admin ->
        task {
            let! witnessedThrough =
                scalar<int64>
                    witnessed.WitnessInspector
                    "SELECT max(id) FROM claimgrind_witness.disclosures WHERE installation=$1"
                    [| box witnessed.Register.Installation.InstallationId |]

            let! trailHead = correctRolledBack witnessed admin (fun head -> head)
            Expect.equal witnessedThrough (trailHead + 1L) "The witness holds one position more"
            let! verification = verifyRolledBack admin witnessed

            match verification with
            | VerificationResult.Verified(_, notices) ->
                match notices with
                | [ VerificationNotice.AnchorCorrected correction ] ->
                    Expect.equal correction.Reason correctionReason "The owner's reason"
                    Expect.equal correction.WaivedDisclosures 1L "The position past the kept one"
                | other -> failtestf "Expected the correction as a notice, got %A" other
            | other -> failtestf "The corrected register verifies: %A" other

            // Removing the newest row the correction kept is still detected.
            use! connection = superuser.OpenConnectionAsync()

            let! _ =
                DatabaseSession.execute
                    connection
                    """ALTER TABLE claimgrind.disclosure_trail DISABLE TRIGGER USER;
                       ALTER TABLE claimgrind.disclosure_head DISABLE TRIGGER USER;
                       DELETE FROM claimgrind.disclosure_trail WHERE id=(SELECT max(id) FROM claimgrind.disclosure_trail);
                       UPDATE claimgrind.disclosure_head h SET id=t.id,entry_hash=t.entry_hash
                       FROM (SELECT id,entry_hash FROM claimgrind.disclosure_trail ORDER BY id DESC LIMIT 1) t;
                       ALTER TABLE claimgrind.disclosure_trail ENABLE TRIGGER USER;
                       ALTER TABLE claimgrind.disclosure_head ENABLE TRIGGER USER"""
                    [||]
                    token

            let! withoutWitness =
                Verification.verify
                    admin
                    witnessed.Register.MasterKey
                    None
                    None
                    DateTimeOffset.UtcNow
                    token

            match withoutWitness with
            | VerificationResult.Verified _ -> ()
            | other -> failtestf "Without the witness the shortened trail verifies: %A" other

            let! shortened = verifyRolledBack admin witnessed

            match shortened with
            | VerificationResult.Diverged found ->
                Expect.equal
                    found.Finding
                    VerificationFinding.DisclosureAnchor
                    "A kept position is missing"
            | VerificationResult.Verified _ ->
                failtest "verify accepted a trail missing a position the correction kept"
        })

/// A correction that keeps positions the trail does not hold does not verify.
let private correctionKeepsOnlyHeld =
    rolledBackTrail (fun witnessed _ admin ->
        task {
            let! _ = correctRolledBack witnessed admin (fun head -> head + 1L)
            let! verification = verifyRolledBack admin witnessed

            match verification with
            | VerificationResult.Diverged found ->
                Expect.equal
                    found.Finding
                    VerificationFinding.DisclosureAnchor
                    "The kept position is missing"
            | VerificationResult.Verified _ ->
                failtest "verify accepted a correction keeping a position the trail lacks"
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
                LedgerSequence = 1L
                LedgerHash = Array.zeroCreate 32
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
                    witnessed.WitnessAdmin
                    "SELECT count(*) FROM pg_catalog.pg_proc p WHERE p.pronamespace='claimgrind_witness'::regnamespace AND NOT COALESCE('search_path=pg_catalog, pg_temp' = ANY(p.proconfig), false)"
                    [||]

            Expect.equal
                unpinned
                0L
                "Every witness function pins search_path to pg_catalog, pg_temp"

            use! connection = witnessed.WitnessInspector.OpenConnectionAsync()

            let! _ =
                DatabaseSession.execute
                    connection
                    "SET ROLE claimgrind_witness_owner; CREATE FUNCTION claimgrind_witness.scratch_probe() RETURNS integer LANGUAGE sql SET search_path=pg_catalog, pg_temp AS 'SELECT 1'"
                    [||]
                    token

            let! callable =
                scalar<bool>
                    witnessed.WitnessAdmin
                    "SELECT has_function_privilege('claimgrind_witness_runtime','claimgrind_witness.scratch_probe()','EXECUTE')"
                    [||]

            Expect.isFalse
                callable
                "A later owner function grants the runtime nothing through PUBLIC"
        })

/// The witness runtime login may only acknowledge and read anchors. Recording a gap, which lowers
/// what a restore must hold, and every other fence, restore or correction step stay with the
/// witness administration login.
let private ownerOnlyFunctions =
    withWitness (fun witnessed ->
        task {
            use! connection = witnessed.WitnessAdmin.OpenConnectionAsync()

            let! rows =
                DatabaseSession.rows
                    connection
                    """SELECT p.proname FROM pg_catalog.pg_proc p
                       WHERE p.pronamespace='claimgrind_witness'::regnamespace
                         AND has_function_privilege('claimgrind_witness_runtime',p.oid,'EXECUTE')
                       ORDER BY 1"""
                    [||]
                    token

            Expect.equal
                (rows |> List.map (DatabaseSession.value<string> 0))
                [
                    "accepted_gaps"
                    "acknowledge_disclosure"
                    "acknowledge_dispatch"
                    "acknowledge_ledger"
                    "anchor"
                    "anchor_corrections"
                    "dispatch_open"
                    "is_active"
                    "positions"
                    "superseded_trails"
                ]
                "The witness runtime login executes exactly the reviewed functions"

            let! refused =
                task {
                    try
                        let! _ =
                            scalar<bool>
                                witnessed.Evidence.Source
                                "SELECT claimgrind_witness.record_gap($1,$2,'WAL_UNAVAILABLE')"
                                [|
                                    box witnessed.Register.Installation.InstallationId
                                    box (Guid.NewGuid())
                                |]

                        return None
                    with :? PostgresException as error ->
                        return Some error.SqlState
                }

            Expect.equal refused (Some "42501") "The witness runtime login cannot record a gap"
        })

/// The witness administration login reaches the witness only through the reviewed definers: it
/// holds no privilege on any table or view, cannot create in the schema and is no member of the
/// owner, and the owner cannot log in at all.
let private adminOnlyThroughDefiners =
    withWitness (fun witnessed ->
        task {
            let! executable =
                task {
                    use! connection = witnessed.WitnessInspector.OpenConnectionAsync()

                    let! rows =
                        DatabaseSession.rows
                            connection
                            """SELECT p.proname,p.oid::regprocedure::text,p.prosecdef,
                                      EXISTS(SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
                                             WHERE a.grantee=0)
                               FROM pg_catalog.pg_proc p
                               WHERE p.pronamespace='claimgrind_witness'::regnamespace
                                 AND has_function_privilege('claimgrind_witness_admin',p.oid,'EXECUTE')"""
                            [||]
                            token

                    return
                        rows
                        |> List.map (fun row ->
                            DatabaseSession.value<string> 0 row,
                            DatabaseSession.value<string> 1 row,
                            DatabaseSession.value<bool> 2 row,
                            DatabaseSession.value<bool> 3 row)
                }

            Expect.equal
                (executable
                 |> List.map (fun (name, _, _, _) -> name)
                 |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)))
                [
                    "accepted_gaps"
                    "activate"
                    "anchor"
                    "anchor_corrections"
                    "correct_anchor"
                    "credential_clock"
                    "enroll"
                    "fence"
                    "fence_state"
                    "installation_state"
                    "is_active"
                    "positions"
                    "prepare_target"
                    "record_gap"
                    "seal_fence"
                    "supersede_lost_target"
                    "superseded_trails"
                    "transition_states"
                    "widen_reopen_floor"
                ]
                "The witness administration login executes exactly the reviewed functions"

            for name, _, definer, toPublic in executable do
                Expect.isTrue definer $"{name} runs as its owner"
                Expect.isFalse toPublic $"{name} grants PUBLIC nothing"

            // Each one is callable: whatever the call answers, it is not a privilege refusal.
            for name, signature, _, _ in executable do
                let arguments =
                    signature.Substring(signature.IndexOf '(' + 1).TrimEnd(')').Split(',')
                    |> Array.filter (fun part -> part.Trim() <> "")
                    |> Array.map (fun part -> $"NULL::{part.Trim()}")
                    |> String.concat ","

                let! state =
                    task {
                        try
                            use! connection = witnessed.WitnessAdmin.OpenConnectionAsync()
                            use! transaction = connection.BeginTransactionAsync()

                            let! _ =
                                DatabaseSession.rows
                                    connection
                                    $"SELECT * FROM claimgrind_witness.{name}({arguments})"
                                    [||]
                                    token

                            do! transaction.RollbackAsync()
                            return None
                        with :? PostgresException as error ->
                            return Some error.SqlState
                    }

                Expect.notEqual state (Some "42501") $"The administration login may call {name}"

            let! relations =
                task {
                    use! connection = witnessed.WitnessInspector.OpenConnectionAsync()

                    let! rows =
                        DatabaseSession.rows
                            connection
                            """SELECT c.relname,c.relkind::text,
                                      has_table_privilege('claimgrind_witness_admin',c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                                      OR has_any_column_privilege('claimgrind_witness_admin',c.oid,'SELECT,INSERT,UPDATE,REFERENCES')
                               FROM pg_catalog.pg_class c
                               WHERE c.relnamespace='claimgrind_witness'::regnamespace AND c.relkind IN ('r','v','p','m')
                               ORDER BY 1"""
                            [||]
                            token

                    return
                        rows
                        |> List.map (fun row ->
                            DatabaseSession.value<string> 0 row,
                            DatabaseSession.value<string> 1 row,
                            DatabaseSession.value<bool> 2 row)
                }

            Expect.isGreaterThan relations.Length 6 "Every witness table and view is checked"

            let refused statement =
                task {
                    try
                        use! connection = witnessed.WitnessAdmin.OpenConnectionAsync()
                        let! _ = DatabaseSession.execute connection statement [||] token
                        return None
                    with :? PostgresException as error ->
                        return Some error.SqlState
                }

            for name, kind, privileged in relations do
                Expect.isFalse privileged $"The administration login holds no privilege on {name}"

                if kind = "r" then
                    // Every witness table names its installation.
                    for statement in
                        [
                            $"INSERT INTO claimgrind_witness.{name} DEFAULT VALUES"
                            $"UPDATE claimgrind_witness.{name} SET installation=installation WHERE false"
                            $"DELETE FROM claimgrind_witness.{name} WHERE false"
                        ] do
                        let! state = refused statement
                        Expect.equal state (Some "42501") $"Refused for privilege: {statement}"

            let! created = refused "CREATE TABLE claimgrind_witness.admin_probe(n integer)"

            Expect.equal
                created
                (Some "42501")
                "The administration login cannot create in the schema"

            let! assumed = refused "SET ROLE claimgrind_witness_owner"
            Expect.equal assumed (Some "42501") "The administration login cannot become the owner"

            let! ownerLogin =
                task {
                    use! connection = witnessed.WitnessInspector.OpenConnectionAsync()

                    let! rows =
                        DatabaseSession.rows
                            connection
                            "SELECT rolcanlogin FROM pg_catalog.pg_roles WHERE rolname='claimgrind_witness_owner'"
                            [||]
                            token

                    return DatabaseSession.value<bool> 0 rows.Head
                }

            Expect.isFalse ownerLogin "The witness owner cannot log in"

            let ownerAttempt =
                NpgsqlConnectionStringBuilder(
                    witnessed.WitnessAdmin.ConnectionString,
                    Username = "claimgrind_witness_owner",
                    Password = Guid.NewGuid().ToString("N"),
                    Pooling = false
                )

            let! loggedIn =
                task {
                    try
                        use connection = new NpgsqlConnection(ownerAttempt.ConnectionString)
                        do! connection.OpenAsync()
                        return None
                    with :? PostgresException as error ->
                        return Some error.SqlState
                }

            Expect.isTrue
                (loggedIn |> Option.exists (fun state -> state.StartsWith "28"))
                $"The server refuses a login as the witness owner: {loggedIn}"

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
                "an acknowledgement without the ledger key's HMAC changes nothing"
                forgedAcknowledgementRefused
            testCaseAsync
                "a register under another ledger key than the witness pinned is not anchored"
                pinnedLedgerKey
            testCaseAsync
                "a digest dispatch authorized far in the future is refused"
                futureDispatchRefused
            testCaseAsync "the ledger anchor moves forward only" ledgerAnchorForwardOnly
            testCaseAsync
                "verify detects a register rolled back behind the ledger anchor"
                rollbackDetectedByVerify
            testCaseAsync
                "verify names a witness that recorded a position beyond the primary's"
                forgedPositionNotVerified
            testCaseAsync
                "verify skips the witness only for the restore transition the operator named"
                fencedRestoreNamedOnly
            testCaseAsync
                "verify never names an honest witness diverged while writers acknowledge"
                concurrentWritesNotDiverged
            testCaseAsync
                "the authority check passes a primary whose position the witness recorded during the check"
                acknowledgedDuringAuditPasses
            testCaseAsync
                "the authority check detects a register rolled back behind the ledger anchor"
                rollbackDetectedByAudit
            testCaseAsync
                "the authority check detects a primary behind a recorded position whose ledger entry matches"
                behindWithMatchingEntryDetected
            testCaseAsync
                "a write followed only by a disclosure acknowledgement is anchored, and its rollback is detected past later WAL"
                disclosureAnchorsHead
            testCaseAsync
                "a detected rollback serves no case, across restarts and a cleared pause"
                rollbackRefusesReads
            testCaseAsync
                "a rollback followed by a forged append up to the anchored sequence is detected"
                forgedAppendDetected
            testCaseAsync
                "an owner correction re-anchors, is recorded and is permanent"
                correctionRecorded
            testCaseAsync "an activation is permanent, even for the owner" activationsArePermanent
            testCaseAsync
                "the authority check refuses a trail behind its witness anchor"
                trailRollbackRefusedBeforeReady
            testCaseAsync
                "the authority check refuses a trail deleted past its witness anchor"
                deletionPastAnchorRefused
            testCaseAsync
                "the authority check accepts a trail pruned past its witness anchor"
                prunedPastAnchorPasses
            testCaseAsync
                "the authority check refuses a pruning boundary whose time was rewritten"
                forgedBoundaryRefused
            testCaseAsync
                "the witness administration login reaches the witness only through the reviewed definers"
                adminOnlyThroughDefiners
            testCaseAsync
                "a correction keeps the replaced trail checked and reports what it waived"
                correctionKeepsEarlierTrail
            testCaseAsync
                "a correction keeping positions the trail lacks does not verify"
                correctionKeepsOnlyHeld
            testCaseAsync
                "disclosures racing for the witness are all acknowledged"
                concurrentDisclosuresAcknowledge
            testCaseAsync
                "only witness administration records gaps, fences, restores or corrects"
                ownerOnlyFunctions
            testCaseAsync
                "witness functions pin pg_temp and later functions grant PUBLIC nothing"
                functionHygiene
            testCaseTask
                "a refused acknowledgement is retried at a fresh position, boundedly"
                (fun () -> freshPositionRetried)
        ]
