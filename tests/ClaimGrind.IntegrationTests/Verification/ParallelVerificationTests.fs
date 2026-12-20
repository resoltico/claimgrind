/// History decrypts and checks signatures on several threads within each batch of 128 entries and
/// replays in ledger order. Its result must equal a serial scan's, and its first finding must be the
/// earliest failing sequence's, whichever thread finishes first.
module ClaimGrind.IntegrationTests.ParallelVerificationTests

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

/// Enough cases that the ledger spans three batches.
let private cases = 300

let private openCases (database: PostgresFixture.Database) =
    task {
        let! actor = caseWorker database.Fixture

        for index in 1..cases do
            let values =
                Submissions.fields (RegistrationInput.values registration)
                |> Map.add
                    (Submissions.field BusinessField.PolicyNumber)
                    (SubmissionValue.Text(sprintf "PAR-%05d" index))

            let! reply =
                Service.executeSubmission
                    actor
                    (Submissions.createRaw
                        "case.open"
                        (Guid.CreateVersion7())
                        (OperationBinding.CaseNew 0L)
                        values)
                    token

            accepted reply |> ignore
    }

let private historyAt (database: PostgresFixture.Database) degree =
    DatabaseSession.read database.AuditorSource token (fun connection ->
        Verification.historyWith degree connection database.Installation database.Cipher None token)

let private serialEqualsParallel (database: PostgresFixture.Database) =
    task {
        do! openCases database
        let! serial = historyAt database 1
        let! concurrent = historyAt database 8

        match serial, concurrent with
        | Ok serial, Ok concurrent ->
            Expect.isGreaterThan
                (Sequence.value serial.Head.Sequence)
                (2L * 128L)
                "The ledger spans more than two batches"

            Expect.equal concurrent.Head serial.Head "The same head"

            Expect.equal
                (Replay.familyRows concurrent)
                (Replay.familyRows serial)
                "The same family rows"

            Expect.equal
                (Replay.peopleRows concurrent)
                (Replay.peopleRows serial)
                "The same people rows"

            Expect.isTrue (concurrent = serial) "The same replayed state"
        | other -> failtestf "History diverged: %A" other
    }

let private earliestFinding (database: PostgresFixture.Database) =
    task {
        do! openCases database
        let! _ = verified database
        let at (sequence: int64) = Sequence.create sequence |> Option.get

        // An attributed login rewritten early in the second batch, a forged signature later in the
        // same batch, and another in the third batch: only the earliest may be reported.
        do!
            guardedSql
                database
                "UPDATE claimgrind.ledger SET session_role='claimgrind_admin' WHERE sequence=$1"
                [| box 135L |]

        for forged in [ 145L; 270L ] do
            do!
                guardedSql
                    database
                    "UPDATE claimgrind.ledger SET signature=$2 WHERE sequence=$1"
                    [| box forged; box (Array.create 64 7uy) |]

        for degree in [ 1; 8 ] do
            match! historyAt database degree with
            | Error divergence ->
                Expect.equal
                    divergence.Finding
                    VerificationFinding.LedgerAttribution
                    $"The earliest finding at degree {degree}"

                Expect.equal
                    divergence.Sequence
                    (Some(at 135L))
                    $"The earliest sequence at degree {degree}"
            | Ok _ -> failtestf "Tampering went undetected at degree %d" degree
    }

[<Tests>]
let tests =
    testList
        "parallel verification"
        [
            testCaseAsync
                "parallel history equals a serial scan across batches"
                (run serialEqualsParallel)
            testCaseAsync
                "parallel history reports the earliest failing entry, not the first thread to fail"
                (run earliestFinding)
        ]
