/// What requests, readiness and operators see when the recovery witness is far away or stops
/// answering: a distant witness serves, an outage is bounded for every caller and is reported once.
module ClaimGrind.IntegrationTests.WitnessOutageTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Expecto
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Server
open ClaimGrind.Server.Composition
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

/// Two flights, each at most both budgets and the quarter second the provider gets to report.
let private refusalBound = TimeSpan.FromSeconds 8.5

/// Allowance for a loaded test machine.
let private slack = TimeSpan.FromSeconds 2.

let private elapsedSince started = Stopwatch.GetElapsedTime started

let private anchorOf (witnessed: WitnessedDatabase) evidence =
    LedgerAnchor(
        evidence,
        witnessed.Enrolled,
        fun token ->
            DatabaseSession.read witnessed.Register.RuntimeSource token (fun connection ->
                WitnessPrimary.read connection token)
    )

let private stall (inspector: NpgsqlDataSource) =
    task {
        let! connection = inspector.OpenConnectionAsync()
        let! transaction = connection.BeginTransactionAsync()

        let! _ =
            DatabaseSession.rows
                connection
                "SELECT 1 FROM claimgrind_witness.installations FOR UPDATE"
                [||]
                token

        return
            fun () ->
                task {
                    do! transaction.RollbackAsync()
                    do! connection.DisposeAsync()
                }
    }

let private reportedOnce =
    withWitness (fun witnessed ->
        task {
            let correlation = Guid.NewGuid()
            let events = ConcurrentQueue<SecurityObservation>()

            // The channel is process-wide; flights carry the correlation of the caller that
            // started them, which separates this case from tests running beside it.
            use _subscription =
                SecurityEvents.subscribe (fun value ->
                    if value.RequestCorrelation = Some correlation then
                        events.Enqueue value)

            use _correlated = StorageDiagnostics.correlate correlation
            let anchor = anchorOf witnessed witnessed.Evidence
            let! served = anchor.Fresh token
            Expect.equal served WitnessAdmission.Active "The witness answers at first"
            Expect.isEmpty events "An answering witness reports nothing"
            let! release = stall witnessed.WitnessInspector
            let rounds, requests = 3, 40

            for _ in 1..rounds do
                let! refused = Task.WhenAll [ for _ in 1..requests -> anchor.Fresh token ]

                Expect.all
                    refused
                    ((=) WitnessAdmission.Unavailable)
                    "Every request is refused while the witness stalls"

            Expect.equal
                [ for event in events -> event.Event, event.Count, event.Details ]
                [ SecurityEvent.WitnessUnavailable, 1, [] ]
                "The outage is reported once, not once per refused request"

            do! release ()

            for _ in 1..3 do
                let! served = anchor.Fresh token
                Expect.equal served WitnessAdmission.Active "The witness answers again"

            match List.ofSeq events with
            | [ _; recovered ] ->
                Expect.equal recovered.Event SecurityEvent.WitnessRecovered "Then one recovery"
                Expect.equal recovered.Count 1 "One outage ended"

                match recovered.Details with
                | [ SecurityEventDetail.WitnessOutage(duration, refused) ] ->
                    Expect.equal refused (int64 (rounds * requests)) "Every refused reply counts"

                    Expect.isGreaterThan
                        duration
                        (TimeSpan.FromSeconds 1.)
                        "The recovery states how long the outage lasted"
                | other -> failtestf "The recovery describes the outage, got %A" other
            | other -> failtestf "One outage and one recovery, got %A" other
        })

/// A primary that does not report its ledger head is its own refusal: the witness was not asked,
/// so no witness outage is reported or counted, and a change after the head stays unanchored.
let private primaryOutageIsNoWitnessOutage =
    withWitness (fun witnessed ->
        task {
            let correlation = Guid.NewGuid()
            let events = ConcurrentQueue<SecurityObservation>()

            use _subscription =
                SecurityEvents.subscribe (fun value ->
                    if value.RequestCorrelation = Some correlation then
                        events.Enqueue value)

            use _correlated = StorageDiagnostics.correlate correlation
            let reachable = ref true

            let anchor =
                LedgerAnchor(
                    witnessed.Evidence,
                    witnessed.Enrolled,
                    fun token ->
                        if reachable.Value then
                            DatabaseSession.read
                                witnessed.Register.RuntimeSource
                                token
                                (fun connection -> WitnessPrimary.read connection token)
                        else
                            Task.FromException<WitnessPrimary>(
                                NpgsqlException "The primary is down."
                            )
                )

            let! served = anchor.Fresh token

            Expect.equal
                served
                WitnessAdmission.Active
                "The primary and the witness answer at first"

            let head = defaultArg anchor.Anchored 0L
            reachable.Value <- false
            let! refused = Task.WhenAll [ for _ in 1..20 -> anchor.Fresh token ]

            Expect.all
                refused
                ((=) WitnessAdmission.RegisterUnavailable)
                "Every request names the unavailable register"

            let! change = anchor.Ensure(head + 1L, token)

            Expect.equal
                change
                WitnessAdmission.RegisterUnavailable
                "A change after the anchored head stays unanchored"

            Expect.isEmpty events "No witness outage is reported"

            Expect.isFalse
                (witnessed.Evidence.Availability.OutageExceeds TimeSpan.Zero)
                "The witness is still counted as answering"

            reachable.Value <- true
            let! again = anchor.Fresh token
            Expect.equal again WitnessAdmission.Active "The register answers again"
        })

let private linked (witnessed: WitnessedDatabase) roundTrip =
    let original = NpgsqlConnectionStringBuilder witnessed.RuntimeWitness

    let link =
        new WitnessLink.Link(original.Host |> Option.ofObj |> Option.get, original.Port, roundTrip)

    let settings =
        NpgsqlConnectionStringBuilder(
            witnessed.RuntimeWitness,
            Host = "127.0.0.1",
            Port = link.Port,
            SslMode = SslMode.Disable
        )

    link, settings.ConnectionString

/// At 150 ms a cold admission takes longer than the call budget alone allows.
let private distantWitnessServes =
    withWitness (fun witnessed ->
        task {
            let link, connection = linked witnessed (TimeSpan.FromMilliseconds 150.)
            use link = link

            use evidence =
                new RecoveryWitness(
                    NpgsqlDataSource.Create connection,
                    witnessed.Register.Installation.InstallationId,
                    PostgresFixture.ledgerKey
                )

            let started = Stopwatch.GetTimestamp()
            let! cold = evidence.Admission(witnessed.Enrolled, token)
            let elapsed = elapsedSince started

            Expect.equal
                cold
                WitnessAdmission.Active
                "A distant witness admits on a new connection"

            Expect.isGreaterThan
                elapsed
                RecoveryWitness.CallBudget
                "The case is only meaningful past the call budget"

            let! warm = evidence.Admission(witnessed.Enrolled, token)
            Expect.equal warm WitnessAdmission.Active "And on an open one"
            Expect.equal link.Accepted 1 "Both used one connection"
        })

/// The connection keeps the provider's default timeouts, under which it takes half a minute to give
/// a command up on a silent path.
let private budgetsOutrankProvider =
    withWitness (fun witnessed ->
        task {
            let link, connection = linked witnessed TimeSpan.Zero
            use link = link

            use evidence =
                new RecoveryWitness(
                    NpgsqlDataSource.Create connection,
                    witnessed.Register.Installation.InstallationId,
                    PostgresFixture.ledgerKey
                )

            let! open' = evidence.Admission(witnessed.Enrolled, token)
            Expect.equal open' WitnessAdmission.Active "The connection is open"
            link.Silence()
            let started = Stopwatch.GetTimestamp()
            let! refused = evidence.Admission(witnessed.Enrolled, token)
            Expect.equal refused WitnessAdmission.Unavailable "A silent call is refused"

            Expect.isLessThan
                (elapsedSince started)
                (RecoveryWitness.CallBudget + slack)
                "The caller does not wait for the provider to give the command up"
        })

/// The witness failures one correlation saw, as dependency, phase and classification, once
/// the calls returned. A provider that gives a cancelled command up much later may add its own.
let private lapses (failures: ConcurrentQueue<FailureDiagnostic * Guid option>) correlation =
    [
        for failure, seen in failures do
            if seen = Some correlation then
                failure
    ]

let private silencedWitness (witnessed: WitnessedDatabase) =
    task {
        let link, connection = linked witnessed TimeSpan.Zero

        let evidence =
            new RecoveryWitness(
                NpgsqlDataSource.Create connection,
                witnessed.Register.Installation.InstallationId,
                PostgresFixture.ledgerKey
            )

        let! open' = evidence.Admission(witnessed.Enrolled, token)
        Expect.equal open' WitnessAdmission.Active "The connection is open"
        link.Silence()
        return link, evidence
    }

let private recordFailures () =
    let failures = ConcurrentQueue<FailureDiagnostic * Guid option>()

    let subscription =
        StorageDiagnostics.subscribe (fun value ->
            if value.Dependency = StorageDependency.Witness then
                failures.Enqueue(value, value.RequestCorrelation))

    failures, subscription

let private expectTimedOut (failure: FailureDiagnostic) phase budget =
    Expect.equal
        (failure.Dependency, failure.Phase, failure.Classification)
        (StorageDependency.Witness, phase, FailureClass.Timeout)
        "The lapse names the witness, its phase and a timeout"

    match failure.Elapsed with
    | Some elapsed ->
        Expect.isGreaterThan
            elapsed
            (budget - TimeSpan.FromMilliseconds 300.)
            "It states how long the phase ran"

        Expect.isLessThan elapsed (budget + slack) "Within the budget"
    | None -> failtest "A lapse states how long its phase ran"

/// The budget runs out while the provider still holds the command: the transaction has reported
/// nothing yet, so the call itself names the lapse.
let private silentCallIsLogged =
    withWitness (fun witnessed ->
        task {
            let! link, evidence = silencedWitness witnessed
            use _link = link
            use _evidence = evidence
            let failures, subscription = recordFailures ()
            use _subscription = subscription
            let correlation = Guid.NewGuid()
            use _correlated = StorageDiagnostics.correlate correlation
            let! refused = evidence.Admission(witnessed.Enrolled, token)
            Expect.equal refused WitnessAdmission.Unavailable "A silent call is refused"

            match lapses failures correlation with
            | [ failure ] -> expectTimedOut failure FailurePhase.Call RecoveryWitness.CallBudget
            | other -> failtestf "One line for the lapse, got %A" other
        })

/// Every permit is held by a call the provider has not given up, so a further call waits for a
/// permit until its budget runs out, and no transaction is there to report that wait.
let private permitWaitIsLogged =
    withWitness (fun witnessed ->
        task {
            let! link, evidence = silencedWitness witnessed
            use _link = link
            use _evidence = evidence
            let failures, subscription = recordFailures ()
            use _subscription = subscription

            let! held =
                Task.WhenAll
                    [
                        for _ in 1 .. RecoveryWitness.WorkloadCapacity ->
                            evidence.Admission(witnessed.Enrolled, token)
                    ]

            Expect.all held ((=) WitnessAdmission.Unavailable) "The permit holders are refused"
            let correlation = Guid.NewGuid()
            use _correlated = StorageDiagnostics.correlate correlation
            let! refused = evidence.Admission(witnessed.Enrolled, token)
            Expect.equal refused WitnessAdmission.Unavailable "A call without a permit is refused"

            match lapses failures correlation with
            | [ failure ] ->
                expectTimedOut failure FailurePhase.Admission RecoveryWitness.OpenBudget
            | other -> failtestf "One line for the permit wait, got %A" other
        })

/// A lapse is reported however many came before it in the same scope.
let private everyLapseIsLogged =
    withWitness (fun witnessed ->
        task {
            let! link, evidence = silencedWitness witnessed
            use _link = link
            use _evidence = evidence
            let failures, subscription = recordFailures ()
            use _subscription = subscription
            let correlation = Guid.NewGuid()
            use _correlated = StorageDiagnostics.correlate correlation
            use _scope = FailureDiagnostics.scope FailurePhase.Read

            for _ in 1..2 do
                let! refused = evidence.Admission(witnessed.Enrolled, token)
                Expect.equal refused WitnessAdmission.Unavailable "A silent call is refused"

            let seen = lapses failures correlation

            Expect.equal
                (seen |> List.map (fun failure -> failure.Dependency, failure.Classification))
                [
                    StorageDependency.Witness, FailureClass.Timeout
                    StorageDependency.Witness, FailureClass.Timeout
                ]
                "Each lapse has its own line"
        })

/// The network path to the witness goes silent: no byte arrives and nothing is refused.
let private silentWitnessIsBounded =
    withWitness (fun witnessed ->
        task {
            let database = witnessed.Register
            let link, connection = linked witnessed TimeSpan.Zero
            use link = link

            let! opened =
                Runtime.openWitnessedConnection
                    (PostgresFixture.runtimeConnectionString database)
                    connection
                    database.MasterKey
                    PostgresFixture.ledgerKey
                    token

            use runtime = opened |> Result.defaultWith (string >> failtest)
            let correlation = Guid.NewGuid()
            let failures = ConcurrentQueue<FailureDiagnostic>()

            use _failures =
                StorageDiagnostics.subscribe (fun value ->
                    if value.RequestCorrelation = Some correlation then
                        failures.Enqueue value)

            use _correlated = StorageDiagnostics.correlate correlation

            let request () =
                task {
                    let started = Stopwatch.GetTimestamp()

                    let! outcome =
                        runtime.WithActor(
                            database.Fixture.Owner,
                            ignore,
                            token,
                            fun _ -> Task.FromResult()
                        )

                    return outcome, elapsedSince started
                }

            let! served, _ = request ()
            Expect.isOk served "The witness serves over the link"
            use stopping = new CancellationTokenSource()

            let readiness =
                Readiness(
                    runtime.Recovery,
                    ReadinessReason.WitnessUnavailable,
                    ClaimGrind.Application.Runtime.witnessObservationBudget,
                    stopping.Token,
                    TimeProvider.System
                )

            let observing = readiness.Run()

            while not readiness.IsReady do
                do! Task.Delay 20

            link.Silence()
            let silenced = Stopwatch.GetTimestamp()

            let degraded =
                task {
                    while readiness.IsReady do
                        do! Task.Delay 20

                    return elapsedSince silenced
                }

            // Arrivals spread over the first flight, so some wait for the one after it.
            let! refused =
                Task.WhenAll
                    [
                        for n in 0..199 ->
                            task {
                                do! Task.Delay(n * 5)
                                return! request ()
                            }
                    ]

            for outcome, elapsed in refused do
                Expect.equal
                    outcome
                    (Error ActorAdmissionFailure.WitnessUnavailable)
                    "Every request names the unavailable witness"

                Expect.isLessThan elapsed (refusalBound + slack) "Within the stated bound"

            let! degraded = degraded
            Expect.isLessThan degraded (TimeSpan.FromSeconds 6. + slack) "Readiness degrades"
            Expect.isTrue runtime.Accepting "The process itself keeps running"
            let! primary = runtime.Ready token
            Expect.isTrue primary "The primary register stays ready"

            // Known for longer than a connection attempt: one request tests, the rest do not wait.
            let trial = request ()
            do! Task.Delay 200
            let! prompt = Task.WhenAll [ for _ in 1..50 -> request () ]

            for outcome, elapsed in prompt do
                Expect.equal
                    outcome
                    (Error ActorAdmissionFailure.WitnessUnavailable)
                    "Later requests are refused too"

                Expect.isLessThan
                    elapsed
                    (TimeSpan.FromSeconds 1.)
                    "A known outage refuses without waiting for the flight that tests it"

            let phases = failures |> Seq.map _.Phase |> Set.ofSeq
            Expect.contains phases FailurePhase.Open "A failed connection attempt is named"

            for failure in failures do
                Expect.equal failure.Dependency StorageDependency.Witness "Only the witness failed"

                let budget =
                    if failure.Phase = FailurePhase.Open then
                        RecoveryWitness.OpenBudget
                    else
                        RecoveryWitness.CallBudget

                match failure.Elapsed with
                | Some elapsed when failure.Phase <> FailurePhase.Cleanup ->
                    Expect.isGreaterThan
                        elapsed
                        (budget - TimeSpan.FromMilliseconds 300.)
                        "The diagnostic states how long the phase ran"
                | _ -> ()

            // A stop during the outage waits for the requests it finds, not for the witness.
            let inFlight = [ for _ in 1..20 -> request () ]
            stopping.Cancel()
            let started = Stopwatch.GetTimestamp()
            let! _ = runtime.Shutdown(TimeSpan.FromSeconds 30.)
            Expect.isLessThan (elapsedSince started) (refusalBound + slack) "Shutdown is bounded"
            let! _ = trial
            let! _ = Task.WhenAll inFlight
            do! observing

            printfn
                "witness outage: slowest refusal %.1f s, readiness degraded after %.1f s, phases %A"
                (refused |> Array.map (fun (_, elapsed) -> elapsed.TotalSeconds) |> Array.max)
                degraded.TotalSeconds
                phases
        })

/// A runtime cannot open without its witness, and the refusal names the witness, not the register.
let private unreachableWitnessRefusesStart =
    withWitness (fun witnessed ->
        task {
            let database = witnessed.Register
            let closed = new Net.Sockets.TcpListener(Net.IPAddress.Loopback, 0)
            closed.Start()
            let port = (closed.LocalEndpoint :?> Net.IPEndPoint).Port
            closed.Stop()

            let connection =
                NpgsqlConnectionStringBuilder(
                    witnessed.RuntimeWitness,
                    Host = "127.0.0.1",
                    Port = port,
                    SslMode = SslMode.Disable
                )
                    .ConnectionString

            let correlation = Guid.NewGuid()
            let failures = ConcurrentQueue<FailureDiagnostic>()

            use _failures =
                StorageDiagnostics.subscribe (fun value ->
                    if value.RequestCorrelation = Some correlation then
                        failures.Enqueue value)

            use _correlated = StorageDiagnostics.correlate correlation

            let! opened =
                Runtime.openWitnessedConnection
                    (PostgresFixture.runtimeConnectionString database)
                    connection
                    database.MasterKey
                    PostgresFixture.ledgerKey
                    token

            match opened with
            | Ok runtime ->
                runtime.Dispose()
                failtest "A runtime opened without its witness"
            | Error fault ->
                Expect.equal fault RuntimeOpenFault.Unavailable "The witness is unavailable"

            Expect.equal
                (failures
                 |> Seq.map (fun failure -> failure.Dependency, failure.Phase)
                 |> Seq.toList)
                [ StorageDependency.Witness, FailurePhase.Open ]
                "The one failure names the witness connection"
        })

[<Tests>]
let tests =
    testList
        "witness outage"
        [
            testCaseAsync
                "an outage is one event and its recovery another, across many refused requests"
                reportedOnce
            testCaseAsync "a witness 150 ms away admits on a new connection" distantWitnessServes
            testCaseAsync
                "a primary that does not report its head is no witness outage"
                primaryOutageIsNoWitnessOutage
            testCaseAsync
                "a silent call is refused within its budget whatever the provider does"
                budgetsOutrankProvider
            testCaseAsync "a silent call is logged as a timed-out witness call" silentCallIsLogged
            testCaseAsync
                "a call that finds every permit held is logged as a timed-out admission"
                permitWaitIsLogged
            testCaseAsync "every lapse in one scope is logged" everyLapseIsLogged
            testCaseAsync
                "a silent witness refuses every request within a bound and degrades readiness"
                silentWitnessIsBounded
            testCaseAsync
                "a runtime without its witness does not open and names the witness"
                unreachableWitnessRefusesStart
        ]
