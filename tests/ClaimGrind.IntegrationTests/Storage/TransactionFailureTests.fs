module ClaimGrind.IntegrationTests.TransactionFailureTests

open ClaimGrind.TestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading
open Expecto
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.TestSupport.StoreFixtures

let private classify error before during =
    Expect.equal (Transactions.failure false error) before "Before commit"
    Expect.equal (Transactions.failure true error) during "During commit confirmation"

let private classification () =
    for error in
        [
            ArgumentException("synthetic") :> exn
            InvalidOperationException("synthetic")
            InvalidCastException("synthetic")
            FormatException("synthetic")
            OverflowException("synthetic")
        ] do
        classify error StoreFailure.Internal StoreFailure.Internal

    classify (RecordCorruptException "synthetic") StoreFailure.Integrity StoreFailure.Integrity

    for error in
        [
            IOException("synthetic") :> exn
            NpgsqlException("synthetic")
            TimeoutException("synthetic")
        ] do
        classify error StoreFailure.Unavailable StoreFailure.CommitOutcomeUnknown

    let schema = PostgresException("synthetic", "ERROR", "ERROR", "42P01")
    classify schema StoreFailure.SchemaMismatch StoreFailure.SchemaMismatch
    classify (OperationCanceledException()) StoreFailure.Cancelled StoreFailure.CommitOutcomeUnknown

let private programmerFailure () =
    async {
        let! database = PostgresFixture.create () |> Async.AwaitTask

        try
            let! before =
                Verification.verify
                    database.AdminSource
                    database.MasterKey
                    None
                    None
                    System.DateTimeOffset.UtcNow
                    CancellationToken.None
                |> Async.AwaitTask

            let! outcome =
                database.Fixture.Store.Write(
                    {
                        WriteOperation.RequiresEncryption = false
                        WriteOperation.Work =
                            (fun _ ->
                                task {
                                    return
                                        (invalidArg "synthetic" "synthetic programming failure"
                                        : Verdict<unit>)
                                })
                        Requester = ignore
                        CancellationToken = CancellationToken.None
                    }
                )
                |> Async.AwaitTask

            Expect.equal
                outcome
                (Error StoreFailure.Internal)
                "Unexpected decision failure is not corruption"

            let! after =
                Verification.verify
                    database.AdminSource
                    database.MasterKey
                    None
                    None
                    System.DateTimeOffset.UtcNow
                    CancellationToken.None
                |> Async.AwaitTask

            Expect.equal after before "Failed decision accepted nothing and left a verifiable store"
        finally
            database.Fixture.Dispose()
    }

[<Tests>]
let tests =
    testList
        "store fault boundaries"
        [
            testCase "failure classes preserve commit evidence" classification
            testCaseAsync
                "unexpected decision failure rolls back before commit"
                (programmerFailure ())
        ]
