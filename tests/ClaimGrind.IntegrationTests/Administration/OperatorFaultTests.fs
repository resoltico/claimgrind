module ClaimGrind.IntegrationTests.OperatorFaultTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open Expecto
open Npgsql
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport

/// A maintenance change that waits on the ledger head past its lock timeout is a busy register:
/// the owner may retry, and it is not reported as an internal failure.
let private lockTimeoutUnavailable () =
    task {
        let! database = PostgresFixture.create ()

        use _owned =
            { new IDisposable with
                member _.Dispose() = database.Fixture.Dispose()
            }

        let token = Threading.CancellationToken.None
        let! _ = StoreFixtures.bootstrap database.Fixture
        let! before = InstallationStatus.read database.AdminSource database.MasterKey token
        use! holder = database.OwnerSource.OpenConnectionAsync()
        use! held = holder.BeginTransactionAsync()
        let! _ = Transactions.head holder token
        let timer = Stopwatch.StartNew()

        let! failure =
            task {
                try
                    let! _ =
                        MaintenanceChanges.change
                            database.AdminSource
                            database.MasterKey
                            (MaintenanceChange.Acquire(
                                before.Maintenance.Generation,
                                Guid.Parse "10000000-0000-4000-8000-000000000098"
                            ))
                            token

                    return None
                with error ->
                    return Some error
            }

        do! held.RollbackAsync()

        match failure with
        | None -> failtest "The change cannot acquire the head while another transaction holds it"
        | Some error ->
            Expect.isGreaterThanOrEqual
                timer.Elapsed
                (TimeSpan.FromMilliseconds(float Transactions.timeouts.LockMilliseconds))
                "The change waited for its lock timeout"

            Expect.equal
                (AdministrationFailures.classify false false error)
                (AdministrationFailure.Fault OperatorFault.Unavailable)
                $"A lock timeout is a retryable unavailable register: {error.GetType().Name}"
    }

[<Tests>]
let lockTimeout =
    testCaseAsync
        "a maintenance change past its lock timeout is unavailable, not an internal failure"
        (async { do! lockTimeoutUnavailable () |> Async.AwaitTask })

[<Tests>]
let tests =
    testList
        "owner fault boundaries"
        [
            testCase "expected maintenance conflicts are not storage failures" (fun () ->
                use activity = new Activity("ClaimGrind.Owner.RefusalWitness")
                activity.Start() |> ignore
                let observed = ConcurrentQueue<FailureDiagnostic>()

                use subscription =
                    FailureDiagnostics.listener.Subscribe(
                        { new IObserver<KeyValuePair<string, obj>> with
                            member _.OnNext value =
                                match Activity.Current with
                                | null -> ()
                                | current when current.TraceId = activity.TraceId ->
                                    observed.Enqueue(unbox value.Value)
                                | _ -> ()

                            member _.OnError _ = ()
                            member _.OnCompleted() = ()
                        }
                    )

                use _head = FailureDiagnostics.scope FailurePhase.Head

                FailureDiagnostics.report (
                    OperatorFaultException OperatorFault.MaintenanceConflict
                )

                Expect.isTrue
                    observed.IsEmpty
                    "The losing maintenance operator receives the ordinary typed refusal"

                FailureDiagnostics.report (IO.IOException "Synthetic provider failure")
                Expect.equal observed.Count 1 "An actual storage failure remains visible")
            testCase
                "owner failures have independent bounded meanings and unknown commit takes precedence"
                (fun () ->
                    let cases: (exn * OperatorFault) list =
                        [
                            PostgresException("private shutdown secret", "FATAL", "FATAL", "57P01"),
                            OperatorFault.Unavailable
                            PostgresException("private crash secret", "FATAL", "FATAL", "57P02"),
                            OperatorFault.Unavailable
                            PostgresException("private startup secret", "FATAL", "FATAL", "57P03"),
                            OperatorFault.Unavailable
                            PostgresException("private provider secret", "ERROR", "ERROR", "42501"),
                            OperatorFault.PermissionDenied
                            PostgresException("private provider secret", "ERROR", "ERROR", "28P01"),
                            OperatorFault.ConnectionRejected
                            PostgresException("private provider secret", "ERROR", "ERROR", "42P01"),
                            OperatorFault.SchemaMismatch
                            PostgresException("private lock secret", "ERROR", "ERROR", "55P03"),
                            OperatorFault.Unavailable
                            PostgresException(
                                "private statement secret",
                                "ERROR",
                                "ERROR",
                                "57014"
                            ),
                            OperatorFault.Unavailable
                            PostgresException("private provider secret", "ERROR", "ERROR", "42601"),
                            OperatorFault.InternalFailure
                            NpgsqlException("private connection secret"), OperatorFault.Unavailable
                            TimeoutException("private timeout detail"), OperatorFault.Unavailable
                            IOException("private path"), OperatorFault.Unavailable
                            ArgumentException("private programming detail"),
                            OperatorFault.InternalFailure
                            RecordCorruptException("private stored bytes"),
                            OperatorFault.IntegrityFailure
                            OperationCanceledException(), OperatorFault.Cancelled
                            // Token cancellation wraps the server's 57014; it stays a cancellation.
                            OperationCanceledException(
                                "private cancel detail",
                                PostgresException(
                                    "private cancel secret",
                                    "ERROR",
                                    "ERROR",
                                    "57014"
                                )
                            ),
                            OperatorFault.Cancelled
                            OperatorFaultException OperatorFault.AlreadyInitialized,
                            OperatorFault.AlreadyInitialized
                            OperatorFaultException OperatorFault.FormatMismatch,
                            OperatorFault.FormatMismatch
                            OperatorFaultException OperatorFault.UnsupportedDatabase,
                            OperatorFault.UnsupportedDatabase
                            MaintenanceRequiredException(), OperatorFault.MaintenanceRequired
                        ]

                    for error, expected in cases do
                        Expect.equal
                            (AdministrationFailures.classify false false error)
                            (AdministrationFailure.Fault expected)
                            "Typed source and provider codes determine the safe fault"

                    Expect.equal
                        (AdministrationFailures.classify
                            false
                            false
                            (AdministrationOutcomeUnknownException()))
                        AdministrationFailure.OutcomeUnknown
                        "Unknown commit is never reduced to retryable provider failure")
            testCase
                "a wait that ends after the operator asked to cancel is the cancellation"
                (fun () ->
                    let ended =
                        [
                            PostgresException("lock", "ERROR", "ERROR", "55P03") :> exn
                            PostgresException("statement", "ERROR", "ERROR", "57014")
                            PostgresException("shutdown", "FATAL", "FATAL", "57P01")
                            TimeoutException()
                            IO.IOException()
                        ]

                    for error in ended do
                        Expect.equal
                            (AdministrationFailures.classify false false error)
                            (AdministrationFailure.Fault OperatorFault.Unavailable)
                            "Without a cancellation the end of a wait is retryable"

                        Expect.equal
                            (AdministrationFailures.classify true false error)
                            (AdministrationFailure.Fault OperatorFault.Cancelled)
                            "After a cancellation the end of a wait is the cancellation"

                    for error, kept in
                        [
                            AdministrationOutcomeUnknownException() :> exn,
                            AdministrationFailure.OutcomeUnknown
                            RecordCorruptException("corrupt") :> exn,
                            AdministrationFailure.Fault OperatorFault.IntegrityFailure
                            PostgresException("denied", "ERROR", "ERROR", "42501"),
                            AdministrationFailure.Fault OperatorFault.PermissionDenied
                            InvalidOperationException() :> exn,
                            AdministrationFailure.Fault OperatorFault.InternalFailure
                        ] do
                        Expect.equal
                            (AdministrationFailures.classify true false error)
                            kept
                            "A cancellation never hides another outcome"

                    // A command of several commits may end after the first.
                    for cancelled in [ true; false ] do
                        for error in
                            OperationCanceledException() :> exn
                            :: InvalidOperationException()
                            :: ended do
                            Expect.equal
                                (AdministrationFailures.classify cancelled true error)
                                AdministrationFailure.OutcomeUnknown
                                "A command that may have committed never reports that it did nothing"

                        Expect.equal
                            (AdministrationFailures.classify
                                cancelled
                                true
                                (OperatorFaultException OperatorFault.StaleRecoveryPreparation))
                            (AdministrationFailure.Fault OperatorFault.StaleRecoveryPreparation)
                            "A specific refusal is kept"

                    Expect.equal
                        (AdministrationFailures.abandoned true)
                        AdministrationFailure.OutcomeUnknown
                        "An abandoned command that sent a commit has an unknown outcome"

                    Expect.equal
                        (AdministrationFailures.abandoned false)
                        (AdministrationFailure.Fault OperatorFault.Cancelled)
                        "An abandoned command that sent no commit committed nothing")
            testCase
                "source validation emits typed setup faults before database mutation"
                (fun () ->
                    for action, expected in
                        [
                            (fun () -> Baseline.resolveZone "private-invalid-zone" |> ignore),
                            OperatorFault.TimeZoneInvalid
                        ] do
                        let mutable actual = None

                        try
                            action ()
                        with :? OperatorFaultException as error ->
                            actual <- Some error.Fault

                        Expect.equal
                            actual
                            (Some expected)
                            "No string parsing or private value in setup refusal")
            testCase
                "owner synchronous cleanup captures failure without replacing a confirmed result or primary exception"
                (fun () ->
                    use activity = new Activity("ClaimGrind.Owner.CleanupWitness")
                    activity.Start() |> ignore
                    let observed = ConcurrentQueue<FailureDiagnostic>()

                    use subscription =
                        FailureDiagnostics.listener.Subscribe(
                            { new IObserver<KeyValuePair<string, obj>> with
                                member _.OnNext value =
                                    // The listener is process-wide: fail only on this test's own events, so
                                    // concurrent tests' observers still receive theirs.
                                    match Activity.Current with
                                    | null -> ()
                                    | current when current.TraceId = activity.TraceId ->
                                        observed.Enqueue(unbox value.Value)
                                        failwith "observer detail must not escape"
                                    | _ -> ()

                                member _.OnError _ = ()
                                member _.OnCompleted() = ()
                            }
                        )

                    let confirmed = 42
                    FailureDiagnostics.cleanupSync (fun () -> failwith "provider secret")
                    Expect.equal confirmed 42 "Cleanup does not replace confirmed output"
                    let primary = InvalidOperationException("primary private witness")
                    let mutable actual = None

                    try
                        try
                            raise primary
                        finally
                            FailureDiagnostics.cleanupSync (fun () -> failwith "secondary detail")
                    with error ->
                        actual <- Some error

                    Expect.isTrue
                        (actual |> Option.exists (fun error -> obj.ReferenceEquals(error, primary)))
                        "Primary exception identity survives cleanup and observer failures"

                    Expect.equal observed.Count 2 "Each cleanup failure is captured independently"

                    for diagnostic in observed do
                        Expect.equal
                            diagnostic.Phase
                            FailurePhase.Cleanup
                            "Cleanup is distinguished from operation failure"

                        Expect.equal
                            diagnostic.Classification
                            FailureClass.Internal
                            "Only a bounded classification is retained")
        ]
