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
                ApprovedService.executeSubmission
                    actor
                    (Submissions.createRaw
                        "case.open"
                        (Guid.CreateVersion7())
                        (OperationBinding.CaseNew 0L)
                        values)
                    token

            accepted reply |> ignore
    }

/// Degree 1 with one page waiting is the page-at-a-time serial fold the pipeline replaced.
let private historyWithinBudget (database: PostgresFixture.Database) degree pages budget =
    DatabaseSession.read database.AuditorSource token (fun connection ->
        Verification.historyWithin
            degree
            pages
            budget
            connection
            database.Installation
            database.Cipher
            None
            token)

let private historyWithin (database: PostgresFixture.Database) degree pages =
    task {
        use budget = new PageBudget(Verification.pageBytes)
        return! historyWithinBudget database degree pages budget
    }

let private historyAt (database: PostgresFixture.Database) degree =
    historyWithin database degree Verification.lookahead

let private serialEqualsParallel (database: PostgresFixture.Database) =
    task {
        do! openCases database
        let! serial = historyWithin database 1 1

        for degree, pages in [ 1, Verification.lookahead; 8, 1; 8, Verification.lookahead ] do
            let! concurrent = historyWithin database degree pages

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

        for degree, pages in [ 1, 1; 1, Verification.lookahead; 8, 1; 8, Verification.lookahead ] do
            match! historyWithin database degree pages with
            | Error divergence ->
                Expect.equal
                    divergence.Finding
                    VerificationFinding.LedgerAttribution
                    $"The earliest finding at degree {degree} with {pages} pages ahead"

                Expect.equal
                    divergence.Sequence
                    (Some(at 135L))
                    $"The earliest sequence at degree {degree} with {pages} pages ahead"
            | Ok _ -> failtestf "Tampering went undetected at degree %d" degree
    }

/// More pages may wait than the ledger has, so nothing but the scan's own stop halts the fetch.
let private roomForEveryPage = 64

let private fetchStopsAtFinding (database: PostgresFixture.Database) =
    task {
        do! openCases database
        let! _ = verified database

        // A finding in the first page leaves later pages that the fetch would otherwise still read.
        do!
            guardedSql
                database
                "UPDATE claimgrind.ledger SET signature=$2 WHERE sequence=$1"
                [| box 2L; box (Array.create 64 7uy) |]

        let afterFinding =
            DatabaseSession.read database.AuditorSource token (fun connection ->
                task {
                    use budget = new PageBudget(Verification.pageBytes)

                    let! found =
                        Verification.historyWithin
                            8
                            roomForEveryPage
                            budget
                            connection
                            database.Installation
                            database.Cipher
                            None
                            token

                    let mutable served = 0

                    for _ in 1..20 do
                        let! rows =
                            DatabaseSession.rows
                                connection
                                "SELECT count(*) FROM claimgrind.ledger"
                                [||]
                                token

                        served <- served + List.length rows

                    return found, served
                })

        let! outcome =
            task {
                try
                    let! finished = afterFinding.WaitAsync(TimeSpan.FromSeconds 60.0)
                    return Ok finished
                with error ->
                    return Error error
            }

        match outcome with
        | Ok(Error divergence, 20) ->
            Expect.equal divergence.Sequence (Sequence.create 2L) "The first page's finding"
        | other -> failtestf "The connection serves every query after a finding: %A" other
    }

/// With a ceiling below any page, every page waits until the replay has finished the one before,
/// however many pages the channel would take, and the fold is unchanged.
let private budgetHoldsOnePage (database: PostgresFixture.Database) =
    task {
        do! openCases database
        let! serial = historyWithin database 1 1
        use budget = new PageBudget(1L)
        let! bounded = historyWithinBudget database 8 roomForEveryPage budget

        match serial, bounded with
        | Ok serial, Ok bounded -> Expect.isTrue (bounded = serial) "The same replayed state"
        | other -> failtestf "History diverged: %A" other

        Expect.isGreaterThan budget.Largest 0L "Pages are measured"
        Expect.equal budget.Peak budget.Largest "One page held at a time"
    }

let private budgetAdmission =
    async {
        use budget = new PageBudget(100L)
        do! budget.Admit(250L, token) |> Async.AwaitTask
        Expect.equal budget.Peak 250L "A page over the ceiling passes alone"

        let waiting = budget.Admit(10L, token)
        do! Async.Sleep 200
        Expect.isFalse waiting.IsCompleted "A second page waits while the first is held"

        budget.Release 250L
        do! waiting.WaitAsync(TimeSpan.FromSeconds 10.0) |> Async.AwaitTask
        do! budget.Admit(90L, token) |> Async.AwaitTask
        Expect.equal budget.Peak 250L "Pages that fit together are admitted together"

        let over = budget.Admit(1L, token)
        do! Async.Sleep 200
        Expect.isFalse over.IsCompleted "A page that would pass the ceiling waits"
        budget.Release 10L
        do! over.WaitAsync(TimeSpan.FromSeconds 10.0) |> Async.AwaitTask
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
            testCaseAsync
                "a page budget below one page holds one page at a time"
                (run budgetHoldsOnePage)
            testCaseAsync "the page budget admits by bytes" budgetAdmission
            testCaseAsync
                "a finding stops the page fetch before the scan returns"
                (run fetchStopsAtFinding)
        ]
