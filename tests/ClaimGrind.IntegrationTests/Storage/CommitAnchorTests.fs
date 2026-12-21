/// The writer answers a change only after the recovery witness anchored a ledger head at or after
/// it. A change committed while the witness cannot anchor it is answered as unwitnessed, and the
/// same request sent again confirms it without recording it twice. Concurrent writers share
/// witness round trips.
module ClaimGrind.IntegrationTests.CommitAnchorTests

open System
open System.Threading.Tasks
open Expecto
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Domain
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private scalar<'T> (source: NpgsqlDataSource) statement (parameters: objnull array) =
    task {
        use! connection = source.OpenConnectionAsync()
        let! rows = DatabaseSession.rows connection statement parameters token
        return DatabaseSession.value<'T> 0 rows.Head
    }

let private mainHead (witnessed: WitnessedDatabase) =
    scalar<int64>
        witnessed.Register.RuntimeSource
        "SELECT sequence FROM claimgrind.ledger_head"
        [||]

let private witnessAnchor (witnessed: WitnessedDatabase) =
    scalar<int64>
        witnessed.WitnessAdmin
        "SELECT ledger_sequence FROM claimgrind_witness.anchor($1,NULL)"
        [| box witnessed.Register.Installation.InstallationId |]

let private anchorOf (witnessed: WitnessedDatabase) =
    LedgerAnchor(
        witnessed.Evidence,
        witnessed.Enrolled,
        fun token ->
            DatabaseSession.read witnessed.Register.RuntimeSource token (fun connection ->
                WitnessPrimary.read connection token)
    )

let private storeOf (witnessed: WitnessedDatabase) anchor =
    let database = witnessed.Register

    LedgerStore(
        database.RuntimeSource,
        database.Installation,
        database.Cipher,
        PostgresFixture.ledgerKey,
        Transactions.timeouts,
        witness = (witnessed.Evidence, witnessed.Enrolled),
        ?anchor = anchor
    )
    :> IStore

/// A store that does not consult the witness, so it commits while the witness is stalled.
let private unwitnessedStoreOf (witnessed: WitnessedDatabase) =
    let database = witnessed.Register

    LedgerStore(
        database.RuntimeSource,
        database.Installation,
        database.Cipher,
        PostgresFixture.ledgerKey,
        Transactions.timeouts
    )
    :> IStore

/// Holds the witness's installation row, so that anchoring waits past its statement deadline and
/// the witness is unavailable to the writer until the hold is released.
let private stall (owner: NpgsqlDataSource) =
    task {
        let! connection = owner.OpenConnectionAsync()
        let! transaction = connection.BeginTransactionAsync()

        let! _ =
            DatabaseSession.rows
                connection
                "SELECT 1 FROM claimgrind_witness.installations FOR UPDATE"
                [||]
                token

        return
            { new IAsyncDisposable with
                member _.DisposeAsync() =
                    ValueTask(
                        task {
                            do! transaction.RollbackAsync()
                            do! connection.DisposeAsync()
                        }
                    )
            }
    }

/// The witness stalls once the write's work has run, so the change commits and only its
/// anchoring meets the stalled witness.
let private stallingAfterWork (store: IStore) owner (held: IAsyncDisposable option ref) =
    { new IStore with
        member _.KeyAttachment attachment = store.KeyAttachment attachment
        member _.Context query = store.Context query
        member _.Read operation = store.Read operation
        member _.RecordDisclosure(event, token) = store.RecordDisclosure(event, token)

        member _.Write operation =
            task {
                let work tx =
                    task {
                        let! verdict = operation.Work tx
                        let! hold = stall owner
                        held.Value <- Some hold
                        return verdict
                    }

                return! store.Write { operation with Work = work }
            }
    }

let private release (held: IAsyncDisposable option ref) =
    task {
        match held.Value with
        | Some hold ->
            held.Value <- None
            do! hold.DisposeAsync()
        | None -> ()
    }

let private opening fixture n =
    request
        fixture
        n
        $"anchor-{n}"
        0L
        "case.open"
        (Submissions.fields (RegistrationInput.values registration))

let private caseWorkerOf (witnessed: WitnessedDatabase) store =
    task {
        let fixture = witnessed.Register.Fixture
        let owner = core fixture fixture.Owner
        do! grantCaseWork fixture owner
        return { owner with Store = store }
    }

let private unwitnessedThenConfirmed =
    withWitness (fun witnessed ->
        task {
            let anchor = anchorOf witnessed
            let store = storeOf witnessed (Some anchor)
            let! worker = caseWorkerOf witnessed store
            let held = ref None
            let submission = opening witnessed.Register.Fixture 40

            try
                let! first =
                    Service.executeSubmission
                        { worker with
                            Store = stallingAfterWork store witnessed.WitnessInspector held
                        }
                        submission
                        token

                Expect.equal
                    first.Outcome
                    ExecuteResult.CommittedUnanchored
                    "A change the witness could not anchor is answered as unwitnessed"

                let! committed = mainHead witnessed
                let! anchored = witnessAnchor witnessed
                Expect.isLessThan anchored committed "The witness did not anchor the change"
                Expect.isFalse (anchor.Covers committed) "The writer does not treat it as anchored"
                let! resent = Service.executeSubmission worker submission token

                Expect.equal
                    resent.Outcome
                    ExecuteResult.CommittedUnanchored
                    "Sending it again while the witness stalls confirms nothing"
            finally
                (release held).GetAwaiter().GetResult()

            let! committed = mainHead witnessed
            let! again = Service.executeSubmission worker submission token

            match again.Outcome with
            | ExecuteResult.AlreadyAccepted receipt ->
                Expect.equal
                    (Sequence.value receipt.Position.Sequence)
                    committed
                    "The resent request is answered with the one recorded change"
            | other -> failtestf "Sending the same request again confirms it, got %A" other

            let! after = mainHead witnessed
            Expect.equal after committed "Sending it again recorded nothing new"
            let! anchored = witnessAnchor witnessed
            Expect.equal anchored committed "The witness now anchors the change"
        })

let private readsRequireAnchoredHistory =
    withWitness (fun witnessed ->
        task {
            let anchor = anchorOf witnessed
            let anchored = storeOf witnessed (Some anchor)
            let! worker = caseWorkerOf witnessed (storeOf witnessed None)
            Expect.isNone anchor.Anchored "The anchor is unknown until the witness answers"

            // A writer without the anchor commits past what the witness anchored.
            let! opened =
                Service.executeSubmission worker (opening witnessed.Register.Fixture 41) token

            accepted opened |> ignore

            let! committed = mainHead witnessed

            let read () =
                anchored.Read
                    {
                        Work = fun tx -> Task.FromResult tx.ObservedAt
                        Requester = ignore
                        CancellationToken = token
                    }

            let! hold = stall witnessed.WitnessInspector

            try
                let! refused = read ()

                Expect.equal
                    (Result.map ignore refused)
                    (Error StoreFailure.Unavailable)
                    "A read of history the witness has not anchored is refused while it is unavailable"

                Expect.isNone anchor.Anchored "A failed flight anchors nothing"
            finally
                hold.DisposeAsync().AsTask().GetAwaiter().GetResult()

            let! served = read ()
            Expect.isOk served "The read is served once the witness anchors the head"
            Expect.equal anchor.Anchored (Some committed) "The flight anchored the head it read"
            let! witnessed' = witnessAnchor witnessed
            Expect.equal witnessed' committed "The witness holds that anchor"
            let flights = anchor.Flights
            let! _ = read ()
            Expect.equal anchor.Flights flights "A covered read makes no witness round trip"
        })

/// Concurrent writers each wait for a flight that reached their commit, so every reply is
/// anchored. Writers are admitted four at a time, as the writer's core permits admit them.
let private concurrentWriters writers =
    withWitness (fun witnessed ->
        task {
            let anchor = anchorOf witnessed
            let! worker = caseWorkerOf witnessed (storeOf witnessed (Some anchor))
            use permits = new Threading.SemaphoreSlim(4)

            let admitted =
                Service.withWriteAdmission
                    (fun token ->
                        task {
                            do! permits.WaitAsync(token: Threading.CancellationToken)

                            return
                                { new IDisposable with
                                    member _.Dispose() = permits.Release() |> ignore
                                }
                        })
                    worker

            let before = anchor.Flights

            let! sequences =
                [ 1..writers ]
                |> List.map (fun n ->
                    task {
                        let! reply =
                            Service.executeSubmission
                                admitted
                                (opening witnessed.Register.Fixture (1000 + n))
                                token

                        let sequence = Sequence.value (accepted reply).Position.Sequence

                        Expect.isTrue
                            (anchor.Covers sequence)
                            "A reply is sent only after the witness anchored its change"

                        return sequence
                    })
                |> Task.WhenAll

            let flights = anchor.Flights - before
            let! committed = mainHead witnessed
            let! anchored = witnessAnchor witnessed
            Expect.equal anchored committed "The witness anchors the final head"
            Expect.equal (Array.max sequences) committed "Every writer's change is in the head"
            printfn "commit anchoring: %d writers, %d witness flights" writers flights

            // Each writer waits for its change's anchor and its receipt's read; a wait joins a
            // running flight, so no writer adds more than one flight of its own.
            Expect.isLessThanOrEqual flights (int64 writers) "Writers add at most one flight each"
        })

/// Returns once a flight has read the primary's head and waits on the stalled witness. Lock waits
/// are visible to every role in pg_locks, unlike pg_stat_activity's wait events.
let private flightWaiting (witnessed: WitnessedDatabase) =
    task {
        let deadline = DateTime.UtcNow.AddSeconds 30.
        let mutable waiting = true

        while waiting do
            let! blocked =
                scalar<int64>
                    witnessed.WitnessAdmin
                    "SELECT count(*) FROM pg_locks WHERE NOT granted"
                    [||]

            waiting <- blocked = 0L

            if waiting then
                if DateTime.UtcNow > deadline then
                    failtest "The flight never waited on the stalled witness"

                do! Task.Delay 10
    }

/// A commit made while a flight is in progress may be past the head that flight read. Waiting for
/// that commit's anchor joins the flight and, when it falls short, waits for the next one, which
/// every commit made during the earlier flight shares.
let private ensureOutlastsEarlierFlight =
    withWitness (fun witnessed ->
        task {
            let anchor = anchorOf witnessed
            let! worker = caseWorkerOf witnessed (unwitnessedStoreOf witnessed)
            let! before = mainHead witnessed
            let! hold = stall witnessed.WitnessInspector
            let mutable held = Some hold

            try
                let earlier = anchor.Fresh token
                do! flightWaiting witnessed

                let flights = anchor.Flights
                let mutable ensured = []

                for n in 42..44 do
                    let! opened =
                        Service.executeSubmission
                            worker
                            (opening witnessed.Register.Fixture n)
                            token

                    let committed = Sequence.value (accepted opened).Position.Sequence
                    ensured <- anchor.Ensure(committed, token) :: ensured

                let! committed = mainHead witnessed

                Expect.isGreaterThan
                    committed
                    before
                    "The changes commit past the earlier flight's head"

                do! hold.DisposeAsync()
                held <- None
                let! earlierResult = earlier
                Expect.equal earlierResult WitnessAdmission.Active "The earlier flight succeeds"
                let! results = Task.WhenAll ensured
                Expect.all results ((=) WitnessAdmission.Active) "Every commit is anchored"

                Expect.equal
                    anchor.Anchored
                    (Some committed)
                    "Waiting for a commit returns only once a flight reached it"

                Expect.equal
                    (anchor.Flights - flights)
                    1L
                    "Commits made during a flight share the one flight that follows it"
            finally
                match held with
                | Some hold -> hold.DisposeAsync().AsTask().GetAwaiter().GetResult()
                | None -> ()
        })

/// A wait for a commit joins a flight in progress that read a head at or after it, adding no
/// round trip of its own.
let private ensureJoinsCoveringFlight =
    withWitness (fun witnessed ->
        task {
            let anchor = anchorOf witnessed
            let! worker = caseWorkerOf witnessed (unwitnessedStoreOf witnessed)

            let! opened =
                Service.executeSubmission worker (opening witnessed.Register.Fixture 45) token

            let committed = Sequence.value (accepted opened).Position.Sequence
            let! hold = stall witnessed.WitnessInspector
            let mutable held = Some hold

            try
                let running = anchor.Fresh token
                do! flightWaiting witnessed
                let flights = anchor.Flights
                let ensured = anchor.Ensure(committed, token)
                do! hold.DisposeAsync()
                held <- None
                let! _ = running
                let! result = ensured
                Expect.equal result WitnessAdmission.Active "The commit is anchored"
                Expect.equal anchor.Anchored (Some committed) "The running flight reached it"
                Expect.equal anchor.Flights flights "The wait joined the running flight"
            finally
                match held with
                | Some hold -> hold.DisposeAsync().AsTask().GetAwaiter().GetResult()
                | None -> ()
        })

[<Tests>]
let tests =
    testList
        "commit anchoring"
        [
            testCaseAsync
                "a change committed while the witness stalls is unwitnessed until sent again"
                unwitnessedThenConfirmed
            testCaseAsync
                "a read of unanchored history waits for the witness and is refused without it"
                readsRequireAnchoredHistory
            testCaseAsync
                "commits wait past a flight that read an earlier head and share the next one"
                ensureOutlastsEarlierFlight
            testCaseAsync
                "a wait for a commit joins a running flight that reached it"
                ensureJoinsCoveringFlight
            testCaseAsync
                "ten concurrent writers are answered only once anchored"
                (concurrentWriters 10)
            testCaseAsync
                "a hundred concurrent writers are answered only once anchored"
                (concurrentWriters 100)
        ]
