namespace ClaimGrind.Application.Storage

open ClaimGrind.Application.Reads

open ClaimGrind.Application.Execution

open System
open System.IO
open System.Threading
open Npgsql
open ClaimGrind.Application

type internal SessionTimeouts =
    {
        LockMilliseconds: int
        StatementMilliseconds: int
        IdleMilliseconds: int
    }

module internal Transactions =
    let operationId observed = Guid.CreateVersion7(observed)

    let timeouts =
        {
            LockMilliseconds = 5000
            StatementMilliseconds = 30000
            IdleMilliseconds = 15000
        }

    let private timeoutExpressions =
        "set_config('lock_timeout',$1,true),set_config('statement_timeout',$2,true),set_config('idle_in_transaction_session_timeout',$3,true)"

    let private timeoutParameters settings =
        [|
            box $"{settings.LockMilliseconds}ms"
            box $"{settings.StatementMilliseconds}ms"
            box $"{settings.IdleMilliseconds}ms"
        |]

    let configure connection settings token =
        DatabaseSession.execute
            connection
            ("SELECT " + timeoutExpressions)
            (timeoutParameters settings)
            token

    let head connection token =
        task {
            FailureDiagnostics.phase FailurePhase.Head
            let started = System.Diagnostics.Stopwatch.GetTimestamp()

            let! rows =
                task {
                    try
                        return!
                            DatabaseSession.rows
                                connection
                                "SELECT sequence,entry_hash,observed_at FROM claimgrind.lock_ledger_head()"
                                [||]
                                token
                    finally
                        ApplicationMetrics.waited (
                            System.Diagnostics.Stopwatch.GetElapsedTime started
                        )
                }

            match rows with
            | [ row ] ->
                return
                    StoredEntries.position
                        (DatabaseSession.value 0 row)
                        (DatabaseSession.value 1 row),
                    DatabaseSession.instant 2 row
            | _ -> return raise (RecordCorruptException "Ledger head is absent.")
        }

    let private providerFailure commitStarted (error: exn) =
        match error with
        | :? InstallationConfigurationException -> StoreFailure.SchemaMismatch
        | :? OperatorFaultException -> StoreFailure.SchemaMismatch
        | :? RecordCorruptException -> StoreFailure.Integrity
        | :? OperationCanceledException when not commitStarted -> StoreFailure.Cancelled
        | :? OperationCanceledException -> StoreFailure.CommitOutcomeUnknown
        | :? NpgsqlException
        | :? IOException
        | :? TimeoutException ->
            if commitStarted then
                StoreFailure.CommitOutcomeUnknown
            else
                StoreFailure.Unavailable
        | _ -> StoreFailure.Internal

    let failure commitStarted (error: exn) =
        match error with
        | :? PostgresException as error when commitStarted && DatabaseSession.commitUncertain error ->
            StoreFailure.CommitOutcomeUnknown
        | :? PostgresException as error when
            (error.SqlState = "CC001" || error.SqlState = "CC004")
            || (error.SqlState = "23505" && error.TableName = "ledger")
            ->
            StoreFailure.Integrity
        | :? PostgresException as error when
            error.SqlState.StartsWith("42", StringComparison.Ordinal)
            ->
            StoreFailure.SchemaMismatch
        | :? PostgresException -> StoreFailure.Unavailable
        | error -> providerFailure commitStarted error

    /// The commit marker is set only after all projection work and the final pre-commit cancellation check.
    let private transact source settings (token: CancellationToken) action afterCommit =
        task {
            let mutable commitStarted = false

            try
                return!
                    DatabaseSession.transaction
                        source
                        Data.IsolationLevel.ReadCommitted
                        token
                        (fun connection transaction ->
                            task {
                                let! _ = configure connection settings token
                                let! result, commit = action connection

                                if commit then
                                    do!
                                        DatabaseSession.committing token (fun () ->
                                            task {
                                                FailureDiagnostics.phase FailurePhase.Commit
                                                commitStarted <- true
                                                do! transaction.CommitAsync(token)
                                            })

                                return! afterCommit connection result
                            })
            with error ->
                return Error(failure commitStarted error)
        }

    /// Application permits commit only for Proceed, including confirmation without an append.
    let write source settings token action =
        transact source settings token action (fun _ result ->
            System.Threading.Tasks.Task.FromResult(Ok result))

    let settleCredentials source settings require token =
        task {
            match!
                write source settings token (fun connection ->
                    task {
                        do! require connection token
                        let! _ = Credentials.settle connection token
                        return (), true
                    })
            with
            | Ok() -> ()
            | Error _ ->
                // The business write may already be durable. Housekeeping can publish
                // the generation later; absent publication grants no provider authority.
                ()
        }

    let writeAndObserveCommit source settings token action observe =
        transact source settings token action (fun connection result ->
            task {
                let! evidence = observe connection token
                return Ok(result, evidence)
            })

    /// A read-only snapshot with the ledger head sequence it observes, read in the snapshot's
    /// first statement so that every later statement sees the same history.
    let readAtHead source token action =
        task {

            try
                let! value =
                    DatabaseSession.read source token (fun connection ->
                        task {
                            FailureDiagnostics.phase FailurePhase.Read

                            let! rows =
                                DatabaseSession.rows
                                    connection
                                    ("SELECT "
                                     + timeoutExpressions
                                     + ",clock_timestamp(),(SELECT sequence FROM claimgrind.ledger_head)")
                                    (timeoutParameters timeouts)
                                    token

                            let observedAt = DatabaseSession.instant 3 rows.Head
                            let head = DatabaseSession.value<int64> 4 rows.Head
                            let! value = action connection observedAt
                            return value, head
                        })

                return Ok value
            with error ->
                return Error(failure false error)
        }

    let read source token action =
        task {
            let! result = readAtHead source token action
            return result |> Result.map fst
        }
