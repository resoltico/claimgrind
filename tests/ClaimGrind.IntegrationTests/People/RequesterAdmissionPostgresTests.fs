module ClaimGrind.IntegrationTests.RequesterAdmissionPostgresTests

open System.Threading.Tasks
open Expecto
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private scenario action (database: PostgresFixture.Database) =
    task {
        do! action database.Fixture
        let! _ = verified database
        return ()
    }

let private writeSnapshot (database: PostgresFixture.Database) =
    task {
        let! _ = caseWorker database.Fixture
        let! before = verified database

        let unknown =
            PrincipalKey.human "https://issuer.example/" "unknown-refusal-lock"
            |> Result.defaultWith (string >> failtest)

        let caller = core database.Fixture unknown
        use! connection = database.OwnerSource.OpenConnectionAsync()
        use! transaction = connection.BeginTransactionAsync()

        let! _ =
            DatabaseSession.rows
                connection
                "SELECT sequence FROM claimgrind.ledger_head FOR UPDATE"
                [||]
                token

        // The holder's activity snapshot is intentionally captured before the writer starts.
        // Monitoring it again inside this transaction would keep returning that cached snapshot.
        let! _ =
            DatabaseSession.rows connection "SELECT count(*) FROM pg_stat_activity" [||] token

        use! observer = database.RuntimeSource.OpenConnectionAsync()

        let pending =
            ApprovedService.executeSubmission
                caller
                (RequesterAdmissionContract.malformedWrites database.Fixture).Head
                token

        let mutable blocked = false

        try
            for _ in 1..40 do
                if not blocked then
                    let! rows =
                        DatabaseSession.rows
                            observer
                            "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock' AND query LIKE '%lock_ledger_head%')"
                            [||]
                            token

                    blocked <- DatabaseSession.value<bool> 0 rows.Head

                    if not blocked then
                        do! Task.Delay 25
        finally
            transaction.Rollback()

        let! reply = pending

        Expect.isTrue
            blocked
            "A malformed write owns the existing head transaction before caller-state refusal"

        Expect.equal
            reply.Outcome
            (ExecuteResult.Rejected(
                Refusal.Access(AccessRefusal.RequesterNotActive RequesterKind.NotRegistered)
            ))
            "The released write snapshot still refuses the unknown caller"

        let! after = verified database

        Expect.equal
            after
            before
            "The refused write appended no effect, control, profile or projection"
    }

[<Tests>]
let tests =
    testList
        "requester input refusal snapshots"
        [
            testCaseAsync
                "unavailable callers hide early business input details"
                (run (scenario RequesterAdmissionContract.lifecycle))
            testCaseAsync
                "registered target gates retain scope and capability distinctions"
                (run (scenario RequesterAdmissionContract.targetPrivacy))
            testCaseAsync
                "refused malformed writes use the existing head without ledger effects"
                (run writeSnapshot)
        ]
