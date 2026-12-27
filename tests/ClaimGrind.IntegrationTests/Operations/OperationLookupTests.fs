module ClaimGrind.IntegrationTests.OperationLookupTests

open System
open System.Reflection
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.RecordFormat
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

/// The provider still owns locking, reads, writes and commit; only its supplied instant is controlled.
let private withClock<'Tx when 'Tx :> ReadTx> instant (tx: 'Tx) =
    tx.ObservedAt <- instant
    tx

type internal ControlledStore
    (
        inner: IStore,
        instant,
        finished: TaskCompletionSource<unit> option,
        release: Task option,
        read: TaskCompletionSource<unit> option,
        ?readInstant: DateTimeOffset
    ) =
    interface IStore with
        member _.RecordDisclosure(event, token) = inner.RecordDisclosure(event, token)

        member _.KeyAttachment attachment = inner.KeyAttachment attachment
        member _.Context query = inner.Context query

        member _.Read operation =
            task {
                let! result =
                    inner.Read
                        { operation with
                            Work =
                                fun tx ->
                                    let current =
                                        readInstant
                                        |> Option.map (fun instant -> withClock instant tx)
                                        |> Option.defaultValue tx

                                    operation.Work current
                        }

                read |> Option.iter (fun signal -> signal.TrySetResult() |> ignore)
                return result
            }

        member _.Write operation =
            inner.Write
                { operation with
                    Work =
                        fun tx ->
                            task {
                                let tx =
                                    instant
                                    |> Option.map (fun value -> withClock value tx)
                                    |> Option.defaultValue tx

                                let! result = operation.Work tx

                                finished
                                |> Option.iter (fun signal -> signal.TrySetResult() |> ignore)

                                match release with
                                | Some gate -> do! gate
                                | None -> ()

                                return result
                            }
                }

let private owner fixture =
    task {
        let service = core fixture fixture.Owner

        let! provision =
            Service.provisionOwner
                (operatorCore fixture fixture.Owner)
                (OperationIds.fresh ())
                DomainInputs.ownerProfile
                []
                CancellationToken.None

        match provision with
        | Ok(Verdict.Proceed _) -> return service
        | other -> return failtestf "Owner provisioning: %A" other
    }

let private lookup service operation =
    task {
        let! reply =
            Service.operationGet service { OperationId = operation } CancellationToken.None

        return reply.Outcome
    }

let private request operation =
    let principal =
        PrincipalKey.human "https://issuer.example/" ("lookup-subject-" + string operation)
        |> Result.defaultWith (string >> invalidOp)

    Submissions.createRaw
        "people.register"
        operation
        (OperationBinding.People(None, 0L))
        (Map.fold
            (fun values key value -> Map.add key value values)
            (Submissions.principal principal)
            (Submissions.profile DomainInputs.ownerProfile))

let private headWaiter (db: PostgresFixture.Database) =
    task {
        let started = System.Diagnostics.Stopwatch.StartNew()
        let mutable waiting = false

        while not waiting && started.Elapsed < TimeSpan.FromSeconds 10. do
            use! connection = db.RuntimeSource.OpenConnectionAsync()

            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND query LIKE '%lock_ledger_head%' AND wait_event_type='Lock'"
                    [||]
                    CancellationToken.None

            waiting <- DatabaseSession.value<int64> 0 rows.Head > 0L

            if not waiting then
                do! Task.Delay 10

        Expect.isTrue waiting "A real provider transaction is waiting on the execution head"
    }

[<Tests>]
let tests =
    testList
        "Bounded operation lookup"
        [
            testTask "absence is pending through the deadline and final after expiry without append" {
                return!
                    task {
                        let! db = PostgresFixture.create ()

                        use _owned =
                            { new IDisposable with
                                member _.Dispose() = db.Fixture.Dispose()
                            }

                        let! service = owner db.Fixture
                        let issued = DateTimeOffset.UtcNow.AddMinutes(-11.)
                        let pendingId = OperationIds.at issued

                        let beforeExpiry =
                            ControlledStore(
                                db.Fixture.Store,
                                None,
                                None,
                                None,
                                None,
                                readInstant = issued.AddMinutes(9.)
                            )

                        let! pending = lookup { service with Store = beforeExpiry } pendingId

                        match pending with
                        | Outcome.Succeeded(OperationLookupResult.Pending finalAt) ->
                            Expect.equal
                                finalAt
                                (issued
                                    .AddMinutes(10.)
                                    .AddTicks(-(issued.Ticks % TimeSpan.TicksPerMillisecond)))
                                "Exact UUID timestamp deadline"
                        | other -> failtestf "Expected pending: %A" other

                        let deadline =
                            OperationLifetime.finalAt (CaseFixtures.operationId pendingId)

                        let atDeadline =
                            ControlledStore(
                                db.Fixture.Store,
                                Some deadline,
                                None,
                                None,
                                None,
                                readInstant = deadline
                            )

                        let! equality = lookup { service with Store = atDeadline } pendingId

                        match equality with
                        | Outcome.Succeeded(OperationLookupResult.Pending _) -> ()
                        | other -> failtestf "Deadline equality remains pending: %A" other

                        let adjacent = deadline.AddTicks 1L

                        let justAfter =
                            ControlledStore(
                                db.Fixture.Store,
                                Some adjacent,
                                None,
                                None,
                                None,
                                readInstant = adjacent
                            )

                        let! expired = lookup { service with Store = justAfter } pendingId

                        Expect.equal
                            expired
                            (Outcome.Succeeded OperationLookupResult.NotAccepted)
                            "One tick after deadline commits final absence"

                        let! precise =
                            LedgerAdministration.head
                                db.AdminSource
                                db.MasterKey
                                CancellationToken.None

                        Expect.equal
                            precise.ExpiredBefore
                            (Some(
                                (OperationId.issuedAt (CaseFixtures.operationId pendingId)).AddTicks
                                    1L
                            ))
                            "No millisecond cutoff truncation"

                        let! before =
                            LedgerAdministration.head
                                db.AdminSource
                                db.MasterKey
                                CancellationToken.None

                        let! final = lookup service pendingId

                        match final with
                        | Outcome.Succeeded OperationLookupResult.NotAccepted -> ()
                        | other -> failtestf "Expected final absence: %A" other

                        let! after =
                            LedgerAdministration.head
                                db.AdminSource
                                db.MasterKey
                                CancellationToken.None

                        Expect.equal
                            after.Position
                            before.Position
                            "Confirmation appends no ledger node"

                        Expect.isSome after.ExpiredBefore "Final absence commits operational expiry"
                    }
            }
            testTask "first execution rejects expired and future IDs while replay survives expiry" {
                return!
                    task {
                        let! db = PostgresFixture.create ()

                        use _owned =
                            { new IDisposable with
                                member _.Dispose() = db.Fixture.Dispose()
                            }

                        let! service = owner db.Fixture

                        for stamp in
                            [
                                DateTimeOffset.UtcNow.AddMinutes(-11.)
                                DateTimeOffset.UtcNow.AddMinutes(3.)
                            ] do
                            let! (refused: ExecuteReply) =
                                ApprovedService.executeSubmission
                                    service
                                    (request (OperationIds.at stamp))
                                    CancellationToken.None

                            match refused.Outcome with
                            | ExecuteResult.Rejected(Refusal.OperationIdOutOfWindow _) -> ()
                            | other -> failtestf "Expected lifetime refusal: %A" other

                        let operation = OperationIds.fresh ()
                        let input = request operation

                        let! (accepted: ExecuteReply) =
                            ApprovedService.executeSubmission service input CancellationToken.None

                        match accepted.Outcome with
                        | ExecuteResult.Accepted _ -> ()
                        | other -> failtestf "Expected acceptance: %A" other

                        let priorAuthentication = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)

                        let held =
                            service
                            |> Service.withCredential (
                                VerifiedCredential.HumanBearer
                                    {
                                        IssuedAt = priorAuthentication
                                        AuthenticatedAt = priorAuthentication
                                    }
                            )

                        let! blocked = lookup held operation

                        Expect.equal
                            blocked
                            (Outcome.Rejected(
                                Refusal.Access(
                                    AccessRefusal.RequesterNotActive RequesterKind.SignInRequired
                                )
                            ))
                            "A held bearer cannot disclose its own receipt after the credential cut"

                        let! visible = lookup service operation

                        match visible with
                        | Outcome.Succeeded(OperationLookupResult.Accepted(_, true)) -> ()
                        | other ->
                            failtestf "Current authority can settle the original receipt: %A" other


                        let late =
                            ControlledStore(
                                db.Fixture.Store,
                                Some(DateTimeOffset.UtcNow.AddMinutes(11.)),
                                None,
                                None,
                                None
                            )

                        let! (replay: ExecuteReply) =
                            ApprovedService.executeSubmission
                                { service with Store = late }
                                input
                                CancellationToken.None

                        match replay.Outcome with
                        | ExecuteResult.AlreadyAccepted _ -> ()
                        | other -> failtestf "Expected replay before window check: %A" other
                    }
            }
            testTask "locked confirmation sees an in-flight accepted writer" {
                return!
                    task {
                        let! db = PostgresFixture.create ()

                        use _owned =
                            { new IDisposable with
                                member _.Dispose() = db.Fixture.Dispose()
                            }

                        let! service = owner db.Fixture
                        let issued = DateTimeOffset.UtcNow
                        let operation = OperationIds.at issued

                        let prepared =
                            TaskCompletionSource<unit>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let release =
                            TaskCompletionSource<unit>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let read =
                            TaskCompletionSource<unit>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let writer =
                            ControlledStore(
                                db.Fixture.Store,
                                None,
                                Some prepared,
                                Some release.Task,
                                None
                            )

                        let executing =
                            ApprovedService.executeSubmission
                                { service with Store = writer }
                                (request operation)
                                CancellationToken.None

                        do! prepared.Task.WaitAsync(TimeSpan.FromSeconds 10.)
                        let finalInstant = issued.AddMinutes(11.)

                        let reader =
                            ControlledStore(
                                db.Fixture.Store,
                                Some finalInstant,
                                None,
                                None,
                                Some read,
                                readInstant = finalInstant
                            )

                        let getting = lookup { service with Store = reader } operation

                        try
                            do! read.Task.WaitAsync(TimeSpan.FromSeconds 10.)
                            do! headWaiter db

                            Expect.isFalse
                                getting.IsCompleted
                                "An absence answer must wait behind the ledger head"
                        finally
                            release.TrySetResult() |> ignore

                        let! (executed: ExecuteReply) =
                            executing.WaitAsync(TimeSpan.FromSeconds 10.)

                        match executed.Outcome with
                        | ExecuteResult.Accepted _ -> ()
                        | other -> failtestf "Writer should accept: %A" other

                        let! result = getting.WaitAsync(TimeSpan.FromSeconds 10.)

                        match result with
                        | Outcome.Succeeded(OperationLookupResult.Accepted(receipt, true)) ->
                            Expect.equal
                                (OperationId.value receipt.OperationId)
                                operation
                                "Locked confirmation observes committed receipt"
                        | other -> failtestf "Expected accepted after concurrent commit: %A" other
                    }
            }
            testTask "confirmation rechecks the locked clock before declaring absence final" {
                return!
                    task {
                        let! db = PostgresFixture.create ()

                        use _owned =
                            { new IDisposable with
                                member _.Dispose() = db.Fixture.Dispose()
                            }

                        let! service = owner db.Fixture
                        let issued = DateTimeOffset.UtcNow
                        let operation = OperationIds.at issued

                        let confirmation =
                            ControlledStore(
                                db.Fixture.Store,
                                Some(issued.AddMinutes(9.)),
                                None,
                                None,
                                None,
                                readInstant = issued.AddMinutes(11.)
                            )

                        let! result = lookup { service with Store = confirmation } operation

                        match result with
                        | Outcome.Succeeded(OperationLookupResult.Pending finalAt) ->
                            Expect.equal
                                finalAt
                                (OperationLifetime.finalAt (CaseFixtures.operationId operation))
                                "A reopened window cannot receive a final absence answer"
                        | other -> failtestf "Locked clock must still prove expiry: %A" other
                    }
            }
            testTask "forward observation then wall rollback cannot resurrect final absence" {
                return!
                    task {
                        let! db = PostgresFixture.create ()

                        use _owned =
                            { new IDisposable with
                                member _.Dispose() = db.Fixture.Dispose()
                            }

                        let! service = owner db.Fixture
                        // Storage refuses a frontier past its own present, so the whole timeline
                        // sits in the past: forward is one minute ago, the rollback earlier still.
                        let issued = DateTimeOffset.UtcNow.AddMinutes -12.
                        let operation = OperationIds.at issued

                        let forward =
                            (OperationId.issuedAt (CaseFixtures.operationId operation)).AddMinutes
                                11.

                        let rollbackAt =
                            (OperationId.issuedAt (CaseFixtures.operationId operation)).AddMinutes
                                5.

                        let rolledBack =
                            { service with
                                Store =
                                    ControlledStore(
                                        db.Fixture.Store,
                                        Some rollbackAt,
                                        None,
                                        None,
                                        None,
                                        readInstant = rollbackAt
                                    )
                            }

                        let provider =
                            ControlledStore(
                                db.Fixture.Store,
                                Some forward,
                                None,
                                None,
                                None,
                                readInstant = forward
                            )

                        let! confirmed = lookup { service with Store = provider } operation

                        Expect.equal
                            confirmed
                            (Outcome.Succeeded OperationLookupResult.NotAccepted)
                            "Controlled forward provider observation confirms absence"

                        let! checkpoint =
                            LedgerAdministration.head
                                db.AdminSource
                                db.MasterKey
                                CancellationToken.None

                        Expect.equal
                            checkpoint.ExpiredBefore
                            (Some(OperationLifetime.cutoff forward))
                            "Forward cutoff is durable"

                        let! rollback =
                            ApprovedService.executeSubmission
                                rolledBack
                                (request operation)
                                CancellationToken.None

                        match rollback.Outcome with
                        | ExecuteResult.Rejected(Refusal.OperationClockUnavailable _) -> ()
                        | other ->
                            failtestf "Actual earlier provider wall clock cannot reaccept: %A" other

                        let! absent = lookup rolledBack operation

                        Expect.equal
                            absent
                            (Outcome.Succeeded OperationLookupResult.NotAccepted)
                            "Read-only recovery survives rollback"

                        let! after =
                            LedgerAdministration.head
                                db.AdminSource
                                db.MasterKey
                                CancellationToken.None

                        Expect.equal after checkpoint "Rollback neither appends nor lowers expiry"
                    }
            }
            testTask "confirmed absence wins the head lock before a queued first execution" {
                return!
                    task {
                        let! db = PostgresFixture.create ()

                        use _owned =
                            { new IDisposable with
                                member _.Dispose() = db.Fixture.Dispose()
                            }

                        let! service = owner db.Fixture
                        // Issued twelve minutes ago, so the confirmed cutoff stays in the past.
                        let operation = OperationIds.at (DateTimeOffset.UtcNow.AddMinutes -12.)
                        let issued = OperationId.issuedAt (CaseFixtures.operationId operation)

                        let prepared =
                            TaskCompletionSource<unit>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let release =
                            TaskCompletionSource<unit>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let forward = issued.AddMinutes 11.

                        let confirmer =
                            ControlledStore(
                                db.Fixture.Store,
                                Some forward,
                                Some prepared,
                                Some release.Task,
                                None,
                                readInstant = forward
                            )

                        let getting = lookup { service with Store = confirmer } operation
                        do! prepared.Task.WaitAsync(TimeSpan.FromSeconds 10.)

                        let executing =
                            ApprovedService.executeSubmission
                                service
                                (request operation)
                                CancellationToken.None

                        try
                            do! headWaiter db

                            Expect.isFalse
                                executing.IsCompleted
                                "Writer is held behind the uncommitted expiry advance"
                        finally
                            release.TrySetResult() |> ignore

                        let! absence = getting.WaitAsync(TimeSpan.FromSeconds 10.)

                        Expect.equal
                            absence
                            (Outcome.Succeeded OperationLookupResult.NotAccepted)
                            "Confirmation commits first"

                        let! executed = executing.WaitAsync(TimeSpan.FromSeconds 10.)

                        match executed.Outcome with
                        | ExecuteResult.Rejected(Refusal.OperationClockUnavailable _) -> ()
                        | other -> failtestf "Queued writer must observe durable frontier: %A" other

                        let! checkpoint =
                            LedgerAdministration.head
                                db.AdminSource
                                db.MasterKey
                                CancellationToken.None

                        Expect.equal
                            checkpoint.Position.Sequence
                            Sequence.first
                            "No second business root was appended"

                        Expect.equal
                            checkpoint.ExpiredBefore
                            (Some(OperationLifetime.cutoff forward))
                            "Exactly the confirmed cutoff remains"
                    }
            }
            testTask "a hidden acceptance is unavailable without loading the foreign case" {
                return!
                    task {
                        let! db = PostgresFixture.create ()

                        use _owned =
                            { new IDisposable with
                                member _.Dispose() = db.Fixture.Dispose()
                            }

                        let! service = caseWorker db.Fixture

                        let observer =
                            PrincipalKey.human "https://issuer.example/" "hidden-lookup-reader"
                            |> Result.defaultWith (string >> invalidOp)

                        let! registered =
                            (task {
                                let! submission =
                                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                                        (service).Store
                                        ((OperationIds.fresh ()))
                                        (observer)
                                        (Some 0L)
                                        "people.register"
                                        (ClaimGrind.TestSupport.Submissions.profile (
                                            DomainInputs.actorProfile
                                        ))

                                return!
                                    ApprovedService.executeSubmission
                                        (service)
                                        submission
                                        (CancellationToken.None)
                            })

                        acceptedPeople registered

                        let! granted =
                            grant
                                service
                                (OperationIds.fresh ())
                                observer
                                {
                                    Role = Role.Owner
                                    Scope = GrantTarget.Installation
                                }
                                true

                        acceptedPeople granted
                        let operation = OperationIds.fresh ()

                        let! opened =
                            ApprovedService.executeSubmission
                                service
                                ((ClaimGrind.TestSupport.Submissions.createRaw
                                    "case.open"
                                    (operation)
                                    (ClaimGrind.Application.Contracts.OperationBinding.CaseNew(0L))
                                    (ClaimGrind.TestSupport.Submissions.fields (
                                        RegistrationInput.values (registration)
                                    ))))
                                CancellationToken.None

                        accepted opened |> ignore
                        let reader = core db.Fixture observer
                        let! hiddenBefore = lookup reader operation

                        let unavailable =
                            Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable)

                        Expect.equal
                            hiddenBefore
                            unavailable
                            "A recorded ID cannot be reported absent"

                        let! visibleBefore = lookup service operation

                        match visibleBefore with
                        | Outcome.Succeeded(OperationLookupResult.Accepted(_, true)) -> ()
                        | other -> failtestf "The author can read the valid receipt: %A" other

                        use! connection = db.OwnerSource.OpenConnectionAsync()

                        let! changed =
                            DatabaseSession.execute
                                connection
                                "UPDATE claimgrind.cases SET snapshot=decode('00','hex') WHERE case_id=$1"
                                [| box operation |]
                                CancellationToken.None

                        Expect.equal
                            changed
                            1
                            "The corruption control changes the real case projection"

                        let expired = DateTimeOffset.UtcNow.AddMinutes(11.)

                        let later =
                            ControlledStore(
                                db.Fixture.Store,
                                Some expired,
                                None,
                                None,
                                None,
                                readInstant = expired
                            )

                        let! hiddenAfter = lookup { reader with Store = later } operation

                        Expect.equal
                            hiddenAfter
                            unavailable
                            "After expiry, an undisclosed entry still prevents absence without decoding the case"

                        let! visibleAfter = lookup service operation

                        match visibleAfter with
                        | Outcome.Failed CoreFault.StoreIntegrityError -> ()
                        | other ->
                            failtestf
                                "The author independently detects the corrupted projection: %A"
                                other
                    }
            }
        ]

[<Tests>]
let lookupCapacity =
    testTask
        "a queued absence confirmation releases PostgreSQL read capacity before waiting for the head" {
        return!
            task {
                let! database = PostgresFixture.create ()

                use _owned =
                    { new IDisposable with
                        member _.Dispose() = database.Fixture.Dispose()
                    }

                let! service = owner database.Fixture
                let principal = database.Fixture.Owner
                let token = CancellationToken.None
                use admission = new ClaimGrind.Server.PrincipalAdmission(1, 2)

                let acquire workload token =
                    task {
                        let! admitted = admission.Acquire(principal, workload, token)

                        return
                            admitted
                            |> Option.defaultWith (fun () -> failtest "Unexpected capacity denial")
                    }

                let other =
                    PrincipalKey.human "https://issuer.example/" "confirmation-queue-blocker"
                    |> Result.defaultWith (string >> failtest)

                let! blocker =
                    admission.Acquire(other, ClaimGrind.Server.RequestWorkload.Write, token)

                use writePermit =
                    blocker
                    |> Option.defaultWith (fun () ->
                        failtest "Writer should hold the process permit")

                use! connection = database.OwnerSource.OpenConnectionAsync()
                use! transaction = connection.BeginTransactionAsync()
                let! _ = Transactions.head connection token

                let writing =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let phased =
                    service
                    |> Service.withReadAdmission (acquire ClaimGrind.Server.RequestWorkload.Read)
                    |> Service.withWriteAdmission (fun token ->
                        let pending = acquire ClaimGrind.Server.RequestWorkload.Write token
                        writing.TrySetResult() |> ignore
                        pending)

                let pending =
                    lookup phased (OperationIds.at (DateTimeOffset.UtcNow.AddMinutes(-11.)))

                do! writing.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                Expect.equal
                    admission.QueuedWriters
                    1L
                    "Confirmation waits on the process write queue"

                Expect.equal admission.ActiveReads 0L "The provider read and lease both completed"

                let! unrelated =
                    (lookup phased (OperationIds.fresh ())).WaitAsync(TimeSpan.FromSeconds 3.)

                match unrelated with
                | Outcome.Succeeded(OperationLookupResult.Pending _) -> ()
                | _ -> failtest "A short lookup must progress while confirmation is queued"

                writePermit.Dispose()
                do! headWaiter database

                Expect.equal
                    admission.ActiveReads
                    0L
                    "The real head waiter still owns no read lease"

                do! transaction.CommitAsync()
                let! outcome = pending

                Expect.equal
                    outcome
                    (Outcome.Succeeded OperationLookupResult.NotAccepted)
                    "Confirmation completes under the head"
            }
    }
