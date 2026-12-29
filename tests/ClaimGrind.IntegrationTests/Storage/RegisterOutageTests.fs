/// What requests see when the network path to the register database goes silent: no byte arrives
/// and nothing is refused. Waits are bounded whatever the connection string says, a change cut off
/// before its commit is refused, and one cut off during it is reported as unknown, never refused.
module ClaimGrind.IntegrationTests.RegisterOutageTests

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Expecto
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Domain
open ClaimGrind.Server
open ClaimGrind.Server.Composition
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

/// One command, then one attempt to connect again to cancel it.
let private commandBound =
    InstallationCheck.requestCommandBudget + InstallationCheck.requestOpenBudget

/// Two flights that each abandon the read of the ledger head.
let private admissionBound = TimeSpan.FromSeconds 4.5

/// Allowance for a loaded test machine.
let private slack = TimeSpan.FromSeconds 3.

let private elapsedSince started = Stopwatch.GetElapsedTime started

/// A runtime that reaches the register over a link the test can silence. Its connection string
/// asks for waits no request should have.
let private withLink work =
    withWitness (fun witnessed ->
        task {
            let database = witnessed.Register
            do! grantCaseWork database.Fixture (core database.Fixture database.Fixture.Owner)

            let direct =
                NpgsqlConnectionStringBuilder(PostgresFixture.runtimeConnectionString database)

            use link = new WitnessLink.Link(nonNull direct.Host, direct.Port, TimeSpan.Zero)

            let settings =
                NpgsqlConnectionStringBuilder(
                    direct.ConnectionString,
                    Host = "127.0.0.1",
                    Port = link.Port,
                    SslMode = SslMode.Disable,
                    Timeout = 60,
                    CommandTimeout = 120
                )

            let! opened =
                Runtime.openWitnessedConnection
                    settings.ConnectionString
                    witnessed.RuntimeWitness
                    database.MasterKey
                    PostgresFixture.ledgerKey
                    token

            use runtime = opened |> Result.defaultWith (string >> failtest)
            do! work database link runtime
        })

let private timed (operation: unit -> Task<'value>) =
    task {
        let started = Stopwatch.GetTimestamp()
        let! value = operation ()
        return value, elapsedSince started
    }

let private read (database: PostgresFixture.Database) (runtime: IRuntime) () =
    runtime.WithActor(
        database.Fixture.Owner,
        ignore,
        token,
        fun actor ->
            task {
                let! _ = Service.context actor () token
                return ()
            }
    )

let private admissionIsBounded =
    withLink (fun database link runtime ->
        task {
            let request () = timed (read database runtime)
            let! served, _ = request ()
            Expect.isOk served "The register serves over the link"
            use stopping = new CancellationTokenSource()

            let readiness =
                Readiness(
                    runtime.Register,
                    ReadinessReason.RegisterUnavailable,
                    TimeSpan.FromSeconds 2.,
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
                        for n in 0..99 ->
                            task {
                                do! Task.Delay(n * 20)
                                return! request ()
                            }
                    ]

            for outcome, elapsed in refused do
                Expect.isError outcome "Every request is refused"
                Expect.isLessThan elapsed (admissionBound + slack) "Within the stated bound"

            let! degraded = degraded
            Expect.isLessThan degraded (TimeSpan.FromSeconds 6. + slack) "Readiness degrades"
            link.Restore()
            let restored = Stopwatch.GetTimestamp()
            let mutable serving = false

            while not serving do
                let! outcome, _ = request ()
                serving <- outcome.IsOk

                Expect.isLessThan
                    (elapsedSince restored)
                    (commandBound + slack)
                    "Requests are served again once the abandoned read ended"

            stopping.Cancel()
            do! observing

            printfn
                "register outage: slowest refusal %.1f s, readiness degraded after %.1f s, serving again after %.1f s"
                (refused |> Array.map (fun (_, elapsed) -> elapsed.TotalSeconds) |> Array.max)
                degraded.TotalSeconds
                (elapsedSince restored).TotalSeconds
        })

[<NoComparison; NoEquality>]
type private Cut =
    {
        Name: string
        After: string list
        Arrives: bool
        Answer: ExecuteResult -> bool
        Recorded: bool
    }

let private cuts =
    let refused outcome =
        match outcome with
        | ExecuteResult.Failed _ -> true
        | _ -> false

    [
        {
            Name = "before its commit is refused and recorded nowhere"
            After = [ "lock_ledger_head" ]
            Arrives = true
            Answer = refused
            Recorded = false
        }
        {
            Name = "as its commit is lost is unknown and recorded nowhere"
            After = [ "lock_ledger_head"; "COMMIT" ]
            Arrives = false
            Answer = (=) ExecuteResult.OutcomeUnknown
            Recorded = false
        }
        {
            Name = "as its commit arrives is unknown and recorded"
            After = [ "lock_ledger_head"; "COMMIT" ]
            Arrives = true
            Answer = (=) ExecuteResult.OutcomeUnknown
            Recorded = true
        }
        {
            Name = "after its commit is unwitnessed and recorded"
            After = [ "lock_ledger_head"; "COMMIT"; "BEGIN" ]
            Arrives = true
            Answer = (=) ExecuteResult.CommittedUnanchored
            Recorded = true
        }
    ]

let private cutWrite cut =
    withLink (fun database link runtime ->
        task {
            let write n () =
                task {
                    let! result =
                        runtime.WithActor(
                            database.Fixture.Owner,
                            ignore,
                            token,
                            fun actor ->
                                ApprovedService.executeSubmission
                                    actor
                                    (request
                                        database.Fixture
                                        n
                                        $"cut-{n}"
                                        0L
                                        "case.open"
                                        (Submissions.fields (RegistrationInput.values registration)))
                                    token
                        )

                    return result |> Result.map _.Outcome
                }

            /// Reads the head as another writer would, which waits for the cut one's lock.
            let head () =
                DatabaseSession.transaction
                    database.RuntimeSource
                    Data.IsolationLevel.ReadCommitted
                    token
                    (fun connection _ ->
                        task {
                            let! position, _ = Transactions.head connection token
                            return Sequence.value position.Sequence
                        })

            let! warm = write 40 ()

            match warm with
            | Ok(ExecuteResult.Accepted _) -> ()
            | other -> failtestf "The register serves over the link, got %A" other

            let! before = head ()
            link.SilenceAt(cut.After, cut.Arrives)
            let cutting = timed (write 41)

            while not link.Silenced do
                do! Task.Delay 10

            let! after, freed = timed head
            let! outcome, waited = cutting

            match outcome with
            | Ok outcome ->
                Expect.isTrue (cut.Answer outcome) $"The caller is told the truth, got {outcome}"
            | Error refusal -> failtestf "The write was admitted before the cut, got %A" refusal

            Expect.isLessThan waited (commandBound + slack) "The caller's wait is bounded"

            Expect.isLessThan
                freed
                (TimeSpan.FromMilliseconds(float Transactions.timeouts.IdleMilliseconds) + slack)
                "The database ends the cut transaction and frees the ledger head"

            Expect.equal (after - before) (if cut.Recorded then 1L else 0L) "What was recorded"
            link.Restore()
            let restored = Stopwatch.GetTimestamp()
            let! first = write 41 ()
            let mutable again = first

            // Admission resumes once the read abandoned on the silent path has ended.
            while again.IsError && elapsedSince restored < commandBound + slack do
                let! next = write 41 ()
                again <- next


            match again, cut.Recorded with
            | Ok(ExecuteResult.AlreadyAccepted _), true
            | Ok(ExecuteResult.Accepted _), false -> ()
            | other, _ -> failtestf "The same request settles the change, got %A" other

            let! settled = head ()
            Expect.equal (settled - before) 1L "The change is recorded once"

            printfn
                "register cut %s: answered after %.1f s, ledger head free after %.1f s"
                cut.Name
                waited.TotalSeconds
                freed.TotalSeconds
        })

[<Tests>]
let tests =
    testList
        "register outage"
        [
            testCaseAsync
                "a silent register refuses every request within a bound and degrades readiness"
                admissionIsBounded
            for cut in cuts do
                testCaseAsync $"a change cut off {cut.Name}" (cutWrite cut)
        ]
