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
                    ApprovedService.executeSubmission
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
                let! resent = ApprovedService.executeSubmission worker submission token

                Expect.equal
                    resent.Outcome
                    ExecuteResult.CommittedUnanchored
                    "Sending it again while the witness stalls confirms nothing"
            finally
                (release held).GetAwaiter().GetResult()

            let! committed = mainHead witnessed
            let! again = ApprovedService.executeSubmission worker submission token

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

/// A change that committed but was answered as an internal failure, as an anchoring fault once
/// answered it, is recorded once: sending the same request again returns the recorded change.
let private failedAnswerAfterCommitIsReplayed =
    withWitness (fun witnessed ->
        task {
            let anchor = anchorOf witnessed
            let store = storeOf witnessed (Some anchor)
            let! worker = caseWorkerOf witnessed store
            let submission = opening witnessed.Register.Fixture 47

            let failing =
                { new IStore with
                    member _.KeyAttachment attachment = store.KeyAttachment attachment
                    member _.Context query = store.Context query
                    member _.Read operation = store.Read operation
                    member _.RecordDisclosure(event, token) = store.RecordDisclosure(event, token)

                    member _.Write operation =
                        task {
                            let! _ = store.Write operation
                            return invalidOp "The answer after the commit failed."
                        }
                }

            let! before = mainHead witnessed

            let! answered =
                task {
                    try
                        let! _ =
                            ApprovedService.executeSubmission
                                { worker with Store = failing }
                                submission
                                token

                        return None
                    with error ->
                        return Some error
                }

            Expect.isSome answered "The first answer is a failure"
            let! committed = mainHead witnessed
            Expect.equal committed (before + 1L) "The change committed before the failed answer"
            let! again = ApprovedService.executeSubmission worker submission token

            match again.Outcome with
            | ExecuteResult.AlreadyAccepted receipt ->
                Expect.equal
                    (Sequence.value receipt.Position.Sequence)
                    committed
                    "The resent request is answered with the recorded change"
            | other ->
                failtestf
                    "Sending the same request again returns the recorded change, got %A"
                    other

            let! after = mainHead witnessed
            Expect.equal after committed "Sending it again recorded nothing new"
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
                ApprovedService.executeSubmission
                    worker
                    (opening witnessed.Register.Fixture 41)
                    token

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
                            ApprovedService.executeSubmission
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

/// An anchor whose first flight reads the ledger head and then stays in progress until released.
/// The test decides when the flight continues, so no witness or read deadline can end it first.
let private heldAnchorOf (witnessed: WitnessedDatabase) =
    let headRead =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let anchor =
        LedgerAnchor(
            witnessed.Evidence,
            witnessed.Enrolled,
            fun token ->
                task {
                    let! primary =
                        DatabaseSession.read
                            witnessed.Register.RuntimeSource
                            token
                            (fun connection -> WitnessPrimary.read connection token)

                    headRead.TrySetResult() |> ignore
                    do! release.Task
                    return primary
                }
        )

    anchor,
    headRead.Task.WaitAsync(TimeSpan.FromSeconds 30.),
    (fun () -> release.TrySetResult() |> ignore)

/// A commit made while a flight is in progress may be past the head that flight read. Waiting for
/// that commit's anchor joins the flight and, when it falls short, waits for the next one, which
/// every commit made during the earlier flight shares.
let private ensureOutlastsEarlierFlight =
    withWitness (fun witnessed ->
        task {
            let anchor, headRead, release = heldAnchorOf witnessed
            let! worker = caseWorkerOf witnessed (unwitnessedStoreOf witnessed)
            let! before = mainHead witnessed

            try
                let earlier = anchor.Fresh token
                do! headRead

                let flights = anchor.Flights
                let mutable ensured = []

                for n in 42..44 do
                    let! opened =
                        ApprovedService.executeSubmission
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

                release ()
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
                release ()
        })

/// A wait for a commit joins a flight in progress that read a head at or after it, adding no
/// round trip of its own.
let private ensureJoinsCoveringFlight =
    withWitness (fun witnessed ->
        task {
            let anchor, headRead, release = heldAnchorOf witnessed
            let! worker = caseWorkerOf witnessed (unwitnessedStoreOf witnessed)

            let! opened =
                ApprovedService.executeSubmission
                    worker
                    (opening witnessed.Register.Fixture 45)
                    token

            let committed = Sequence.value (accepted opened).Position.Sequence

            try
                let running = anchor.Fresh token
                do! headRead
                let flights = anchor.Flights
                let ensured = anchor.Ensure(committed, token)
                release ()
                let! _ = running
                let! result = ensured
                Expect.equal result WitnessAdmission.Active "The commit is anchored"
                Expect.equal anchor.Anchored (Some committed) "The running flight reached it"
                Expect.equal anchor.Flights flights "The wait joined the running flight"
            finally
                release ()
        })

/// A wait that joined a flight which fell short of its commit is woken with that flight's first
/// waiter, while the flight still signals the others. It must then wait for a later flight, not
/// join the finished one again: the second of two held flights carries a large batch, so the
/// wait wakes long before the batch is signalled.
let private ensureNeverRejoinsFinishedFlight =
    withWitness (fun witnessed ->
        task {
            let gates =
                Array.init 2 (fun _ ->
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))

            let reads =
                Array.init 2 (fun _ ->
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))

            let count = ref -1

            let anchor =
                LedgerAnchor(
                    witnessed.Evidence,
                    witnessed.Enrolled,
                    fun token ->
                        task {
                            let! primary =
                                DatabaseSession.read
                                    witnessed.Register.RuntimeSource
                                    token
                                    (fun connection -> WitnessPrimary.read connection token)

                            let index = Threading.Interlocked.Increment &count.contents

                            if index < 2 then
                                reads[index].TrySetResult() |> ignore
                                do! gates[index].Task

                            return primary
                        }
                )

            let release () =
                for gate in gates do
                    gate.TrySetResult() |> ignore

            let! worker = caseWorkerOf witnessed (unwitnessedStoreOf witnessed)

            try
                let first = anchor.Fresh token
                do! reads[0].Task.WaitAsync(TimeSpan.FromSeconds 30.)
                let batch = Array.init 20000 (fun _ -> anchor.Fresh token)
                gates[0].TrySetResult() |> ignore
                let! _ = first
                do! reads[1].Task.WaitAsync(TimeSpan.FromSeconds 30.)

                let! opened =
                    ApprovedService.executeSubmission
                        worker
                        (opening witnessed.Register.Fixture 46)
                        token

                let committed = Sequence.value (accepted opened).Position.Sequence
                let ensured = anchor.Ensure(committed, token)
                gates[1].TrySetResult() |> ignore
                let! result = ensured
                let! _ = Task.WhenAll batch
                Expect.equal result WitnessAdmission.Active "The commit is anchored"
                Expect.isTrue (anchor.Covers committed) "A later flight reached the commit"
            finally
                release ()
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
                "a change answered as a failure after its commit is replayed, not recorded again"
                failedAnswerAfterCommitIsReplayed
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
                "a wait woken by a flight that fell short waits for a later flight"
                ensureNeverRejoinsFinishedFlight
            testCaseAsync
                "ten concurrent writers are answered only once anchored"
                (concurrentWriters 10)
            testCaseAsync
                "a hundred concurrent writers are answered only once anchored"
                (concurrentWriters 100)
        ]
