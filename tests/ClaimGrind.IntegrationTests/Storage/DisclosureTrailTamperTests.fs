/// Disclosure-trail tampering. The trail is audit evidence: who read which case. An attacker with the
/// runtime credential must not record evidence in another person's name, and an owner-level attacker
/// who deletes, alters or inserts rows must be detected by `verify`.
module ClaimGrind.IntegrationTests.DisclosureTrailTamperTests

open System
open System.Threading.Tasks
open Expecto
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private victim =
    ActorId.create (Guid.Parse "7d6c4c1e-3b0a-4a51-9a52-2f7c5d0a9e11") |> Option.get

let private event actor =
    {
        ActorId = actor
        Kind = DisclosureKind.CaseRead
        CaseId = None
        AttachmentId = None
        Outcome = DisclosureOutcome.Succeeded
        Export = None
        Page = None
    }

/// Records three genuine disclosures through the store, as the writer does.
let private recorded (database: PostgresFixture.Database) =
    task {
        let! _ = bootstrap database.Fixture

        for _ in 1..3 do
            match! database.Fixture.Store.RecordDisclosure(event victim, token) with
            | Ok() -> ()
            | Error failure -> failtestf "A genuine disclosure was not recorded: %A" failure
    }

let private owner (database: PostgresFixture.Database) statement =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! changed = DatabaseSession.execute connection statement [||] token
        return changed
    }

let private expectDetected (database: PostgresFixture.Database) what =
    task {
        let! verification =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        match verification with
        | VerificationResult.Diverged divergence ->
            Expect.equal
                divergence.Finding
                VerificationFinding.DisclosureTrail
                $"verify names the disclosure trail after {what}"
        | VerificationResult.Verified _ -> failtestf "verify accepted a trail after %s" what
    }

let private runtimeInsert (database: PostgresFixture.Database) =
    task {
        do! recorded database
        use! connection = database.RuntimeSource.OpenConnectionAsync()

        let! outcome =
            task {
                try
                    let! _ =
                        DatabaseSession.execute
                            connection
                            "INSERT INTO claimgrind.disclosure_trail(actor_id,kind,outcome) VALUES ($1,'CASE_READ','SUCCEEDED')"
                            [| box (ActorId.value victim) |]
                            token

                    return None
                with :? PostgresException as error ->
                    return Some error.SqlState
            }

        Expect.equal
            outcome
            (Some PostgresErrorCodes.InsufficientPrivilege)
            "The runtime credential cannot write disclosure evidence directly"
    }

let private ownerDelete (database: PostgresFixture.Database) =
    task {
        do! recorded database

        let! changed =
            owner
                database
                """SET claimgrind.disclosure_pruning='on';
                   DELETE FROM claimgrind.disclosure_trail
                   WHERE id=(SELECT min(id)+1 FROM claimgrind.disclosure_trail)"""

        Expect.equal changed 1 "The owner-level attacker deleted one row"
        do! expectDetected database "a deleted row"
    }

let private ownerAlter (database: PostgresFixture.Database) =
    task {
        do! recorded database

        let! changed =
            owner
                database
                """ALTER TABLE claimgrind.disclosure_trail DISABLE TRIGGER disclosure_trail_guard;
                   UPDATE claimgrind.disclosure_trail SET actor_id=gen_random_uuid()
                   WHERE id=(SELECT max(id) FROM claimgrind.disclosure_trail);
                   ALTER TABLE claimgrind.disclosure_trail ENABLE TRIGGER disclosure_trail_guard"""

        Expect.equal changed 1 "The owner-level attacker altered one row"
        do! expectDetected database "an altered actor"
    }

let private ownerInsert (database: PostgresFixture.Database) =
    task {
        do! recorded database

        // A well-formed tail row: next id, fresh event, linked to the head, and the head moved
        // with it. Only a signature over the new content is missing.
        let statement =
            "WITH last AS (SELECT * FROM claimgrind.disclosure_trail ORDER BY id DESC LIMIT 1), "
            + "added AS (INSERT INTO claimgrind.disclosure_trail "
            + "(id,recorded_at,actor_id,kind,case_id,outcome,event_id,content_digest,signature,previous_hash,entry_hash) "
            + "SELECT id+1,recorded_at,actor_id,kind,case_id,outcome,gen_random_uuid(),content_digest,signature,entry_hash,"
            + "sha256(convert_to('claimgrind disclosure chain v1','UTF8')||entry_hash||content_digest) FROM last "
            + "RETURNING id,entry_hash) "
            + "UPDATE claimgrind.disclosure_head h SET id=added.id,entry_hash=added.entry_hash FROM added"

        let! changed = owner database statement

        Expect.equal changed 1 "The owner-level attacker inserted one row"
        do! expectDetected database "an inserted row"
    }

let private historical (database: PostgresFixture.Database) recordedAt =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()

        do!
            signedDisclosure
                connection
                database.Installation.InstallationId
                recordedAt
                (ActorId.value victim)
    }

let private verifyAt (database: PostgresFixture.Database) witness =
    Verification.verify
        database.AdminSource
        database.MasterKey
        None
        witness
        DateTimeOffset.UtcNow
        token

/// Three rows older than retention, then two recorded now, and a housekeeping prune.
let private pruned (database: PostgresFixture.Database) =
    task {
        let! _ = bootstrap database.Fixture
        let old = DateTimeOffset.UtcNow.AddMonths(-26)

        for day in 0..2 do
            do! historical database (old.AddDays(float day))

        for _ in 1..2 do
            match! database.Fixture.Store.RecordDisclosure(event victim, token) with
            | Ok() -> ()
            | Error failure -> failtestf "A genuine disclosure was not recorded: %A" failure

        use! connection = database.RuntimeSource.OpenConnectionAsync()
        // Housekeeping prunes at the database's time; the host clock may run ahead of it.
        let! observedAt = SessionRows.now connection token
        let! _ = DisclosureStorage.prune connection observedAt token

        let! remaining =
            DatabaseSession.rows
                connection
                "SELECT claimgrind.disclosure_trail_upper_bound()"
                [||]
                token

        Expect.equal (DatabaseSession.value<int64> 0 remaining.Head) 5L "Pruning keeps the head"
        use! admin = database.AdminSource.OpenConnectionAsync()

        let! ids =
            DatabaseSession.rows
                admin
                "SELECT id FROM claimgrind.disclosure_trail ORDER BY id"
                [||]
                token

        Expect.equal
            (ids |> List.map (DatabaseSession.value<int64> 0))
            [ 3L; 4L; 5L ]
            "Pruning removes the expired prefix and keeps the newest expired row as the boundary"
    }

let private legitimatePrune (database: PostgresFixture.Database) =
    task {
        do! pruned database
        let! verification = verifyAt database None

        match verification with
        | VerificationResult.Verified _ -> ()
        | VerificationResult.Diverged divergence ->
            failtestf "verify refused a pruned trail: %A" divergence
    }

let private prefixDelete (database: PostgresFixture.Database) =
    task {
        do! pruned database

        let! changed =
            owner
                database
                """SET claimgrind.disclosure_pruning='on';
                   DELETE FROM claimgrind.disclosure_trail WHERE id=3"""

        Expect.equal changed 1 "The owner-level attacker deleted the retained boundary"
        do! expectDetected database "a deleted retained prefix"
    }

let private appendRefusal
    (database: PostgresFixture.Database)
    recordedAt
    (seal: byte array -> byte array)
    =
    task {
        let! _ = bootstrap database.Fixture
        use! connection = database.RuntimeSource.OpenConnectionAsync()
        let digest = Array.create 32 7uy

        try
            let! _ =
                DatabaseSession.execute
                    connection
                    "SELECT claimgrind.append_disclosure($1,$2,$3,'CASE_READ',NULL,NULL,'SUCCEEDED',NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,$4,$5,$6)"
                    [|
                        box (Guid.NewGuid())
                        box recordedAt
                        box (ActorId.value victim)
                        box digest
                        box (Array.zeroCreate<byte> 64)
                        box (seal digest)
                    |]
                    token

            return None
        with :? PostgresException as error ->
            return Some error.SqlState
    }

let private unsealedAppend (database: PostgresFixture.Database) =
    task {
        let! outcome =
            appendRefusal database DateTimeOffset.UtcNow (fun _ -> Array.zeroCreate 32)

        Expect.equal outcome (Some "CC004") "Storage refuses a disclosure without the ledger seal"
    }

let private backdatedAppend (database: PostgresFixture.Database) =
    task {
        let! outcome =
            appendRefusal
                database
                (DateTimeOffset.UtcNow.AddHours(-1.))
                (DisclosureStorage.DisclosureChain.seal PostgresFixture.ledgerKey)

        Expect.equal
            outcome
            (Some "CC005")
            "Storage refuses a sealed disclosure outside its time window"
    }

/// A database with an enrolled witness and a store that acknowledges every disclosure there.
let private witnessed (work: PostgresFixture.Database -> IStore -> NpgsqlDataSource -> Task<unit>) =
    withWitness (fun witnessed ->
        work witnessed.Register witnessed.WitnessedStore witnessed.WitnessOwner)

let private recordWith (store: IStore) =
    task {
        for _ in 1..3 do
            match! store.RecordDisclosure(event victim, token) with
            | Ok() -> ()
            | Error failure -> failtestf "A witnessed disclosure was not recorded: %A" failure
    }

let private truncatedBehindAnchor =
    witnessed (fun database store witness ->
        task {
            do! recordWith store

            let! changed =
                owner
                    database
                    """SET claimgrind.disclosure_pruning='on';
                       DELETE FROM claimgrind.disclosure_trail WHERE id=3;
                       UPDATE claimgrind.disclosure_head h SET id=2,entry_hash=t.entry_hash
                       FROM claimgrind.disclosure_trail t WHERE t.id=2"""

            Expect.equal
                changed
                2
                "The owner-level attacker cut the newest row and rewound the head"

            let! unanchored = verifyAt database None

            match unanchored with
            | VerificationResult.Verified _ -> ()
            | VerificationResult.Diverged divergence ->
                failtestf
                    "A consistent shorter chain is undetectable without the witness: %A"
                    divergence

            let! anchored = verifyAt database (Some witness)

            match anchored with
            | VerificationResult.Diverged divergence ->
                Expect.equal
                    divergence.Finding
                    VerificationFinding.DisclosureAnchor
                    "verify names the witness anchor"
            | VerificationResult.Verified _ ->
                failtest "verify accepted a trail cut behind the witness anchor"
        })

let private anchoredTrailVerifies =
    witnessed (fun database store witness ->
        task {
            do! recordWith store
            let! verification = verifyAt database (Some witness)

            match verification with
            | VerificationResult.Verified _ -> ()
            | VerificationResult.Diverged divergence ->
                failtestf "verify refused an anchored trail: %A" divergence
        })

/// The DBA cuts the newest event, then lets traffic go on. The writer's next event takes the cut id
/// with another hash, which the witness refuses; later events carry on. The witness still holds
/// the cut position, so verify must name it.
let private launderedCut =
    witnessed (fun database store witness ->
        task {
            do! recordWith store

            let! _ =
                owner
                    database
                    """SET claimgrind.disclosure_pruning='on';
                       DELETE FROM claimgrind.disclosure_trail WHERE id=3;
                       UPDATE claimgrind.disclosure_head h SET id=2,entry_hash=t.entry_hash
                       FROM claimgrind.disclosure_trail t WHERE t.id=2"""

            match! store.RecordDisclosure(event victim, token) with
            | Error StoreFailure.Unavailable -> ()
            | other ->
                failtestf "The witness accepted another hash at a witnessed position: %A" other

            for _ in 1..2 do
                match! store.RecordDisclosure(event victim, token) with
                | Ok() -> ()
                | Error failure -> failtestf "Later disclosures should proceed: %A" failure

            let! verification = verifyAt database (Some witness)

            match verification with
            | VerificationResult.Diverged divergence ->
                Expect.equal
                    divergence.Finding
                    VerificationFinding.DisclosureAnchor
                    "verify names the witnessed position the trail no longer holds"
            | VerificationResult.Verified _ ->
                failtest "verify accepted a cut that later traffic moved past"
        })

/// Witnessed positions older than the enrolled retention go, a few per acknowledgement.
let private witnessPrunes =
    witnessed (fun database store witness ->
        task {
            do! recordWith store
            use! connection = witness.OpenConnectionAsync()

            let count () =
                task {
                    let! rows =
                        DatabaseSession.rows
                            connection
                            "SELECT count(*) FROM claimgrind_witness.disclosures WHERE installation=$1"
                            [| box database.Installation.InstallationId |]
                            token

                    return DatabaseSession.value<int64> 0 rows.Head
                }

            let! _ =
                DatabaseSession.execute
                    connection
                    "UPDATE claimgrind_witness.disclosures SET acknowledged_at=acknowledged_at-interval '25 months' WHERE installation=$1 AND id<=2"
                    [| box database.Installation.InstallationId |]
                    token

            let! before = count ()
            Expect.equal before 3L "The witness holds every acknowledged position"

            match! store.RecordDisclosure(event victim, token) with
            | Ok() -> ()
            | Error failure -> failtestf "A witnessed disclosure was not recorded: %A" failure

            let! after = count ()
            Expect.equal after 2L "The two expired positions are dropped and the new one recorded"
        })

let private unenrolledWitness =
    async {
        let! database = PostgresFixture.createDurable () |> Async.AwaitTask
        let witness = PostgresFixture.createWitness ()

        try
            do! recorded database |> Async.AwaitTask

            let! _, witnessOwner = PostgresFixture.setupWitness witness token |> Async.AwaitTask

            use independent = NpgsqlDataSource.Create witnessOwner
            let! verification = verifyAt database (Some independent) |> Async.AwaitTask

            match verification with
            | VerificationResult.Diverged divergence ->
                Expect.equal
                    divergence.Finding
                    VerificationFinding.DisclosureAnchor
                    "A configured witness that never enrolled the installation witnesses nothing"
            | VerificationResult.Verified _ ->
                failtest "verify accepted a witness without this installation"
        finally
            witness.DisposeAsync().AsTask().GetAwaiter().GetResult()
            database.Fixture.Dispose()
    }

[<Tests>]
let tests =
    testList
        "PostgreSQL disclosure trail tampering"
        [
            testCaseAsync
                "the runtime credential cannot insert disclosure evidence"
                (run runtimeInsert)
            testCaseAsync "verify detects a deleted disclosure row" (run ownerDelete)
            testCaseAsync "verify detects an altered disclosure row" (run ownerAlter)
            testCaseAsync "verify detects an inserted disclosure row" (run ownerInsert)
            testCaseAsync
                "storage refuses a disclosure without the ledger seal"
                (run unsealedAppend)
            testCaseAsync
                "storage refuses a disclosure outside its time window"
                (run backdatedAppend)
            testCaseAsync
                "verify accepts a pruned trail with its boundary row"
                (run legitimatePrune)
            testCaseAsync "verify detects a deleted retained prefix" (run prefixDelete)
            testCaseAsync
                "verify accepts a trail that holds the witness anchor"
                anchoredTrailVerifies
            testCaseAsync
                "verify detects a trail cut behind the witness anchor"
                truncatedBehindAnchor
            testCaseAsync "verify detects a cut that later traffic moved past" launderedCut
            testCaseAsync "the witness drops positions older than retention" witnessPrunes
            testCaseAsync
                "verify refuses a witness that never enrolled the installation"
                unenrolledWitness
        ]
