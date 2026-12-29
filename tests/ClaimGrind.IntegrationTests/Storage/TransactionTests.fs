module ClaimGrind.IntegrationTests.TransactionTests

open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None

let private run action =
    async {
        let! database = PostgresFixture.create () |> Async.AwaitTask

        try
            do! action database |> Async.AwaitTask
        finally
            database.Fixture.Dispose()
    }

let private sql (database: PostgresFixture.Database) text =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! _ = DatabaseSession.execute connection text [||] token
        return ()
    }

let private waitForWaiter (database: PostgresFixture.Database) =
    task {
        use! connection = database.RuntimeSource.OpenConnectionAsync()
        let mutable found = false
        let deadline = DateTimeOffset.UtcNow.AddSeconds 3.

        while not found && DateTimeOffset.UtcNow < deadline do
            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT EXISTS(SELECT FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock')"
                    [||]
                    token

            found <- DatabaseSession.value<bool> 0 rows.Head

            if not found then
                do! Task.Delay 10

        Expect.isTrue found "Writer is waiting on the head lock"
    }

let private instantOrdering (database: PostgresFixture.Database) =
    task {
        use! holder = database.RuntimeSource.OpenConnectionAsync()
        use! transaction = holder.BeginTransactionAsync()
        let! _ = Transactions.head holder token

        let waiter =
            Transactions.write database.RuntimeSource Transactions.timeouts token (fun connection ->
                task {
                    let! _, instant = Transactions.head connection token
                    return instant, false
                })

        do! waitForWaiter database
        let! rows = DatabaseSession.rows holder "SELECT clock_timestamp()" [||] token
        let precedingInstant = DatabaseSession.instant 0 rows.Head
        do! transaction.CommitAsync()
        let! result = waiter

        return
            match result with
            | Ok instant -> instant > precedingInstant
            | Error _ -> false
    }

let private waiter (database: PostgresFixture.Database) settings =
    let store =
        LedgerStore(
            database.RuntimeSource,
            database.Installation,
            database.Cipher,
            PostgresFixture.ledgerKey,
            settings
        )
        :> IStore

    let result =
        store.Write(
            {
                WriteOperation.RequiresEncryption = false
                WriteOperation.Work =
                    (fun _ ->
                        Task.FromResult(
                            Verdict.Refuse(Refusal.Access AccessRefusal.ResourceUnavailable)
                            : Verdict<unit>
                        ))
                Requester = ignore
                CancellationToken = token
            }
        )

    result

let private snapshot (result: Result<CaseReadFacts, StoreFailure>) name hasHandler =
    match result with
    | Ok {
             Actor = ({ Actor = Some _ } as people)
             Case = Some {
                             Snapshot = {
                                            State = (ClaimGrind.Domain.CaseState.Active(fields) | CaseState.Voided(fields))
                                        }
                         }
         } ->
        Expect.equal
            (List.contains Role.CaseHandler people.Installation)
            hasHandler
            "People belongs to this snapshot"

        Expect.equal
            (Identifier.format (Registration.policyNumber (fields.Registration) |> Option.get))
            name
            "Data belongs to this snapshot"
    | _ -> failtest "Expected a coherent read"

[<Tests>]
let tests =
    testList
        "PostgreSQL transactions"
        [
            testCaseAsync
                "concurrent writers decide once on current heads and produce a gapless chain"
                (run (fun database ->
                    task {
                        let! actor = caseWorker database.Fixture

                        let tasks =
                            [|
                                for index in 1..20 ->
                                    (ApprovedService.executeSubmission
                                        actor
                                        (((request
                                            (database.Fixture)
                                            ((100 + index))
                                            (($"synthetic-{index}"))
                                            (0L)
                                            "case.open"
                                            (ClaimGrind.TestSupport.Submissions.fields (
                                                RegistrationInput.values (registration)
                                            )))))
                                        (token))
                            |]

                        let! results = Task.WhenAll tasks

                        let positions =
                            results
                            |> Array.map (accepted >> _.Position.Sequence >> Sequence.value)
                            |> Array.sort

                        Expect.equal
                            positions
                            [| 4L .. 23L |]
                            "Each locked decision saw the current sequence"

                        let! verified =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                None
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        Expect.equal
                            (VerificationSupport.position verified).Sequence
                            (CaseFixtures.sequence (23L))
                            "All links recompute"
                    }))
            testCaseAsync
                "database instant is read after the lock wait; pre-lock clock is a failing control"
                (run (fun database ->
                    task {
                        let! ordered = instantOrdering database
                        Expect.isTrue ordered "Instant follows prior holder"

                        do!
                            sql
                                database
                                "CREATE OR REPLACE FUNCTION claimgrind.lock_ledger_head(OUT sequence bigint,OUT entry_hash bytea,OUT observed_at timestamptz) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$ BEGIN SELECT h.sequence,h.entry_hash,clock_timestamp() INTO STRICT sequence,entry_hash,observed_at FROM claimgrind.ledger_head h WHERE singleton FOR UPDATE; END $$"

                        let! broken = instantOrdering database
                        Expect.isFalse broken "Pre-lock clock must be detected"
                    }))
            testCaseAsync
                "lock timeout is definite and a disabled timeout fails the negative control"
                (run (fun database ->
                    task {
                        let! actor = caseWorker database.Fixture
                        use! holder = database.RuntimeSource.OpenConnectionAsync()
                        use! transaction = holder.BeginTransactionAsync()
                        let! _ = Transactions.head holder token


                        let! timed =
                            waiter
                                database
                                { Transactions.timeouts with
                                    LockMilliseconds = 100
                                }

                        Expect.equal
                            timed
                            (Error StoreFailure.Unavailable)
                            "Before commit is definite"

                        let noTimeout =
                            waiter
                                database
                                { Transactions.timeouts with
                                    LockMilliseconds = 0
                                }

                        let! _ = Task.WhenAny(noTimeout :> Task, Task.Delay 200)

                        Expect.isFalse
                            noTimeout.IsCompleted
                            "Disabling guard leaves waiter blocked"

                        do! transaction.RollbackAsync()
                        let! recovered = noTimeout

                        Expect.equal
                            recovered
                            (Ok(Verdict.Refuse(Refusal.Access AccessRefusal.ResourceUnavailable)))
                            "Next writer proceeds"

                        let! head =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                None
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        Expect.equal
                            (VerificationSupport.position head).Sequence
                            (CaseFixtures.sequence (3L))
                            "Neither waiter wrote"

                        let! _ =
                            (Service.get
                                actor
                                ({
                                    Target = CaseSelector.Reference("absent")
                                })
                                (token))

                        return ()
                    }))
            testCaseAsync
                "statement timeout cancels a real statement; disabled guard permits it"
                (run (fun database ->
                    task {
                        for milliseconds, expected in [ 100, true; 0, false ] do
                            use! connection = database.RuntimeSource.OpenConnectionAsync()
                            use! _transaction = connection.BeginTransactionAsync()

                            let! _ =
                                Transactions.configure
                                    connection
                                    { Transactions.timeouts with
                                        StatementMilliseconds = milliseconds
                                    }
                                    token

                            let mutable cancelled = false

                            try
                                let! _ =
                                    DatabaseSession.rows
                                        connection
                                        "SELECT pg_sleep(0.2)"
                                        [||]
                                        token in

                                ()
                            with :? PostgresException as error ->
                                cancelled <- error.SqlState = "57014"

                            Expect.equal cancelled expected "Statement guard detects slow work"
                    }))
            testCaseAsync
                "idle transaction timeout ends its holder; disabled guard leaves it alive"
                (run (fun database ->
                    task {
                        for milliseconds, expected in [ 100, true; 0, false ] do
                            use! connection = database.RuntimeSource.OpenConnectionAsync()
                            use! _transaction = connection.BeginTransactionAsync()

                            let! _ =
                                Transactions.configure
                                    connection
                                    { Transactions.timeouts with
                                        IdleMilliseconds = milliseconds
                                    }
                                    token

                            let! _ = Transactions.head connection token
                            do! Task.Delay 250
                            let mutable ended = false

                            try
                                let! _ = DatabaseSession.rows connection "SELECT 1" [||] token in
                                ()
                            with :? NpgsqlException ->
                                ended <- true

                            Expect.equal ended expected "Idle guard controls holder lifetime"

                            if expected then
                                let! head =
                                    Transactions.write
                                        database.RuntimeSource
                                        Transactions.timeouts
                                        token
                                        (fun connection ->
                                            task {
                                                let! head, _ = Transactions.head connection token in

                                                return head.Sequence, false
                                            })

                                Expect.equal
                                    head
                                    (Ok(CaseFixtures.sequence (0L)))
                                    "Next writer obtains released lock"
                    }))
            testCaseAsync
                "deferred commit error is definite and rolls back entry and projection"
                (run (fun database ->
                    task {
                        let! actor = caseWorker database.Fixture

                        do!
                            sql
                                database
                                "CREATE FUNCTION claimgrind.reject_commit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic deferred refusal' USING ERRCODE='23514'; END $$; CREATE CONSTRAINT TRIGGER reject_commit AFTER INSERT ON claimgrind.cases DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.reject_commit()"

                        let operation =
                            request
                                (database.Fixture)
                                (20)
                                ("synthetic-deferred")
                                (0L)
                                "case.open"
                                (ClaimGrind.TestSupport.Submissions.fields (
                                    RegistrationInput.values (registration)
                                ))

                        let! failed =
                            (ApprovedService.executeSubmission actor ((operation)) (token))

                        Expect.equal
                            failed.Outcome
                            (ExecuteResult.Failed CoreFault.StoreUnavailable)
                            "SQLSTATE is definite"

                        let! head =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                None
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        Expect.equal
                            (VerificationSupport.position head).Sequence
                            (CaseFixtures.sequence (3L))
                            "Failed commit did not append"

                        do! sql database "DROP TRIGGER reject_commit ON claimgrind.cases"

                        let! retry =
                            (ApprovedService.executeSubmission actor ((operation)) (token))

                        accepted retry |> ignore
                    }))
            testCaseAsync
                "append head guard rejects a gap; removing it leaves independently detectable history"
                (run (fun database ->
                    task {
                        let identity = CaseFixtures.operationId (id database.Fixture 900)
                        let target = ActorId.ofOperationId identity


                        let root =
                            RetainedOperation.create
                                {
                                    InstallationId = database.Fixture.InstallationId
                                    Sequence = CaseFixtures.sequence 2L
                                    PreviousHash = EntryHash.zero
                                    OperationId = identity
                                    Authority = Authority.Actor target
                                    RecordedAt =
                                        DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero)
                                    BusinessDate = None
                                }
                                (TaskId.ofLiteral "people.enable")
                                (Binding.People(target, Revision.first))
                                InputMap.empty
                                [
                                    {
                                        PartChange.Aggregate = AggregateReference.Person target
                                        PartId = ActorId.value target
                                        Revision = Revision.first
                                        NaturalKey = None
                                        Erases = None
                                        Value =
                                            PartValue.Person
                                                {
                                                    Principal = None
                                                    Enabled = true
                                                    Grants = []
                                                    Profile = ProfileValue.Absent
                                                }
                                        Stamp =
                                            {
                                                Position =
                                                    EffectPosition.create
                                                        (CaseFixtures.sequence 2L)
                                                        0
                                                    |> Option.get
                                                OperationId = identity
                                                Authority = Authority.Actor target
                                                RecordedAt =
                                                    DateTimeOffset(
                                                        2026,
                                                        9,
                                                        7,
                                                        12,
                                                        0,
                                                        0,
                                                        TimeSpan.Zero
                                                    )
                                            }
                                    }
                                ]

                                (fun () -> failtest "A public-only operation has no nonce")
                            |> Result.defaultWith (fun error ->
                                failtestf "Public root fixture: %A" error)
                            |> _.Root

                        use! connection = database.RuntimeSource.OpenConnectionAsync()

                        let attempt () =
                            task {
                                try
                                    let! _ =
                                        OperationStorage.append
                                            connection
                                            database.Cipher
                                            PostgresFixture.ledgerKey
                                            (RetainedOperation.restore root
                                             |> Result.defaultWith (sprintf "%A" >> failtest))
                                            token

                                    return None
                                with :? PostgresException as error ->
                                    return Some error.SqlState
                            }

                        let! guarded = attempt ()
                        Expect.equal guarded (Some "CC001") "A gap cannot extend the current head"

                        do!
                            sql
                                database
                                "DO $test$ DECLARE original text; changed text; BEGIN SELECT pg_get_functiondef(oid) INTO STRICT original FROM pg_proc WHERE pronamespace='claimgrind'::regnamespace AND proname='accept_operation'; changed:=replace(original,'IF p_sequence<>head.sequence+1 OR p_previous_hash<>head.entry_hash THEN RAISE EXCEPTION ''operation does not extend the current head'' USING ERRCODE=''CC001''; END IF;',''); IF changed=original THEN RAISE EXCEPTION 'negative control did not remove the head guard'; END IF; EXECUTE changed; END $test$"

                        let! childGuarded = attempt ()

                        Expect.equal
                            childGuarded
                            (Some "CC003")
                            "The independent child guard still refuses the same gap"

                        do!
                            sql
                                database
                                "DROP TRIGGER effects_insert_guard ON claimgrind.ledger_effects; DROP TRIGGER compartments_insert_guard ON claimgrind.ledger_compartments"

                        let! unguarded = attempt ()

                        Expect.isNone
                            unguarded
                            "Removing both owned structural safeguards admits the same gap"

                        let! finding =
                            Verification.verify
                                database.AdminSource
                                database.MasterKey
                                None
                                None
                                System.DateTimeOffset.UtcNow
                                token

                        match finding with
                        | VerificationResult.Diverged _ -> ()
                        | _ -> failtest "Independent verification must reject the accepted gap"
                    }))
            testCaseAsync
                "case data and people remain in one snapshot across a concurrent change"
                (run (fun database ->
                    task {
                        let! actor = caseWorker database.Fixture

                        let! opened =
                            (ApprovedService.executeSubmission
                                actor
                                (((request
                                    (database.Fixture)
                                    (20)
                                    ("synthetic-snapshot")
                                    (0L)
                                    "case.open"
                                    (ClaimGrind.TestSupport.Submissions.fields (
                                        RegistrationInput.values (registration)
                                    )))))
                                (token))

                        accepted opened |> ignore
                        use! holder = database.OwnerSource.OpenConnectionAsync()
                        use! transaction = holder.BeginTransactionAsync()

                        let! _ =
                            DatabaseSession.execute
                                holder
                                "LOCK TABLE claimgrind.cases IN ACCESS EXCLUSIVE MODE"
                                [||]
                                token

                        let reading =
                            database.Fixture.Store.Read
                                {
                                    Work =
                                        fun tx ->
                                            CaseReadContext.load
                                                actor
                                                tx
                                                (caseTarget database.Fixture "synthetic-snapshot")
                                    Requester = ignore
                                    CancellationToken = token
                                }

                        do! waitForWaiter database

                        // People change through an accepted revocation while the read waits,
                        // so its projection stays consistent with accepted history.
                        let! revoked =
                            grant
                                actor
                                (id database.Fixture 21)
                                database.Fixture.Owner
                                {
                                    Role = Role.CaseHandler
                                    Scope = GrantTarget.Installation
                                }
                                false

                        acceptedPeople revoked

                        let! _ =
                            DatabaseSession.execute
                                holder
                                "UPDATE claimgrind.cases SET snapshot=convert_to(replace(convert_from(snapshot,'UTF8'), 'Synthetic Policy', 'Changed synthetic'),'UTF8')"
                                [||]
                                token

                        do! transaction.CommitAsync()
                        let! result = reading

                        snapshot
                            result
                            (RegistrationInput.tryValue BusinessField.PolicyNumber (registration)
                             |> Option.get)
                            true

                        let! after =
                            database.Fixture.Store.Read
                                {
                                    Work =
                                        fun tx ->
                                            CaseReadContext.load
                                                actor
                                                tx
                                                (caseTarget database.Fixture "synthetic-snapshot")
                                    Requester = ignore
                                    CancellationToken = token
                                }

                        snapshot after "Changed synthetic" false
                    }))
        ]

[<Tests>]
let encryptionBudget =
    testCaseAsync
        "encryption reservations survive rollback and retired generations only decrypt"
        (async {
            do!
                task {
                    let! database = PostgresFixture.create ()

                    try
                        let cipher = database.Cipher
                        let generation = cipher.Generation

                        let readReserved () =
                            DatabaseSession.read
                                database.OwnerSource
                                CancellationToken.None
                                (fun connection ->
                                    task {
                                        let! rows =
                                            DatabaseSession.rows
                                                connection
                                                "SELECT reserved FROM claimgrind.encryption_generations WHERE generation=$1"
                                                [| box generation |]
                                                CancellationToken.None

                                        return DatabaseSession.value<int64> 0 rows.Head
                                    })

                        let! before = readReserved ()

                        let! reserved =
                            EncryptionBudget.reserve
                                database.RuntimeSource
                                generation
                                1L
                                CancellationToken.None

                        Expect.equal
                            reserved
                            (Ok true)
                            "A separately committed reservation admits one encryption"

                        use writing = cipher.ForEncryption 1L
                        let caseId, blobId = Guid.NewGuid(), Guid.NewGuid()
                        let plain = [| 4uy; 5uy; 6uy |]

                        let! abandoned =
                            Transactions.write
                                database.RuntimeSource
                                Transactions.timeouts
                                CancellationToken.None
                                (fun _ ->
                                    task {
                                        return
                                            writing.EncryptBlob(
                                                caseId,
                                                blobId,
                                                ReadOnlyMemory plain
                                            ),
                                            false
                                    })

                        let payload = abandoned |> Result.defaultWith (string >> failtest)
                        let! after = readReserved ()

                        Expect.equal
                            after
                            (before + 1L)
                            "Business rollback cannot refund a reservation"

                        Expect.throws
                            (fun () ->
                                writing.EncryptBlob(caseId, blobId, ReadOnlyMemory plain) |> ignore)
                            "A spent allowance cannot encrypt twice"

                        Expect.throws
                            (fun () ->
                                cipher.DecryptCompartment(1L, 0, "FAMILY", caseId, payload)
                                |> ignore)
                            "A different purpose cannot open the envelope"

                        let requester = Guid.NewGuid()
                        let cursor = cipher.SealCursor("synthetic-test", requester, plain)

                        let! _ =
                            DatabaseSession.transaction
                                database.OwnerSource
                                Data.IsolationLevel.ReadCommitted
                                CancellationToken.None
                                (fun connection tx ->
                                    task {
                                        let! _ =
                                            DatabaseSession.execute
                                                connection
                                                "UPDATE claimgrind.encryption_generations SET reserved=16777216 WHERE generation=$1"
                                                [| box generation |]
                                                CancellationToken.None

                                        do! tx.CommitAsync()
                                    })

                        let! exhausted =
                            EncryptionBudget.reserve
                                database.RuntimeSource
                                generation
                                1L
                                CancellationToken.None

                        Expect.equal
                            exhausted
                            (Ok false)
                            "The active generation refuses work after its budget is exhausted"

                        let pause = Guid.NewGuid()
                        let token = CancellationToken.None

                        let! _ =
                            MaintenanceChanges.change
                                database.AdminSource
                                database.MasterKey
                                (MaintenanceChange.Acquire(0L, pause))
                                token

                        let handle = MaintenanceHandle.create 1L pause |> Option.get

                        use owner =
                            new ClaimGrind.Application.Administration.Administration(
                                PostgresFixture.adminConnectionString database,
                                "test",
                                database.MasterKey
                            )

                        let! rotated = owner.RotateEncryptionGeneration(handle, token)
                        Expect.notEqual rotated generation "Rotation selects a fresh identity"

                        use! current =
                            DatabaseSession.read database.OwnerSource token (fun connection ->
                                Baseline.loadCipher
                                    connection
                                    database.Installation.InstallationId
                                    database.MasterKey
                                    token)

                        Expect.sequenceEqual
                            (current.DecryptBlob(caseId, blobId, payload))
                            plain
                            "Retained ciphertext remains decryptable"

                        Expect.isNone
                            (current.OpenCursor("synthetic-test", requester, cursor))
                            "Cursors require a fresh traversal"

                        let! retired =
                            EncryptionBudget.reserve database.RuntimeSource generation 1L token

                        Expect.equal
                            retired
                            (Ok false)
                            "A retired generation cannot reserve encryption capacity"

                        let! budget =
                            EncryptionBudget.reserve database.RuntimeSource rotated 1L token

                        Expect.equal budget (Ok true) "The fresh generation has its own budget"
                    finally
                        database.Fixture.Dispose()
                }
                |> Async.AwaitTask
        })
