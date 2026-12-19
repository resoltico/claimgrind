module ClaimGrind.IntegrationTests.ContinuousVerificationTests

open System
open Expecto
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport
open ClaimGrind.IntegrationTests.VerificationSupport

module Composition = ClaimGrind.Server.Composition.Runtime

/// The writer's auditor over a fixture installation, as the writer opens it.
let private withAuditor (database: PostgresFixture.Database) action =
    task {
        // A served installation has people beyond its bootstrap owner.
        let! _ = ClaimGrind.TestSupport.StoreFixtures.caseWorker database.Fixture

        let! opened =
            Composition.openConnection
                (PostgresFixture.runtimeConnectionString database)
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        use runtime =
            match opened with
            | Ok runtime -> runtime
            | Error fault -> failwithf "The fixture runtime did not open: %A" fault

        let! auditor =
            Composition.openAuditor
                runtime
                (PostgresFixture.auditorConnection database.Container)
                token

        use auditor =
            match auditor with
            | Ok auditor -> auditor
            | Error fault -> failwithf "The fixture auditor did not open: %A" fault

        return! action auditor
    }

let private scalar<'T> (database: PostgresFixture.Database) statement =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! rows = DatabaseSession.rows connection statement [||] token
        return DatabaseSession.value<'T> 0 rows.Head
    }

let private paused database =
    scalar<bool> database "SELECT pause_id IS NOT NULL FROM claimgrind.register_maintenance"

let private consistentPasses database =
    withAuditor database (fun auditor ->
        task {
            let! authority = auditor.Check AuditCheck.Authority DateTimeOffset.UtcNow token
            let! full = auditor.Check AuditCheck.Full DateTimeOffset.UtcNow token

            Expect.equal
                authority
                AuditOutcome.Passed
                "A consistent register passes the authority check"

            Expect.equal full AuditOutcome.Passed "A consistent register passes full verification"
            let! paused = paused database
            Expect.isFalse paused "Passing checks leave the register open"
        })

/// An owner-level attacker re-enables nobody and grants nothing through the application: a
/// direct projection change must be found within one authority interval and stop writes.
let private authorityTamperPauses database =
    withAuditor database (fun auditor ->
        task {
            do! sql database "UPDATE claimgrind.actors SET enabled=NOT enabled" [||]

            let! outcome = auditor.Check AuditCheck.Authority DateTimeOffset.UtcNow token

            match outcome with
            | AuditOutcome.Diverged(found, generation) ->
                Expect.equal
                    found.Finding
                    VerificationFinding.PeopleProjection
                    "The authority finding"

                let! stored =
                    scalar<int64>
                        database
                        "SELECT generation FROM claimgrind.register_maintenance WHERE pause_id IS NOT NULL"

                Expect.equal stored generation "The divergence names the pause it entered"
            | AuditOutcome.Passed -> failtest "A tampered authority projection passed the check"

            let! recorded =
                scalar<string>
                    database
                    "SELECT string_agg(audit_check||':'||finding||':'||detected_by,',') FROM claimgrind.divergences"

            Expect.equal
                recorded
                "AUTHORITY:PEOPLE_PROJECTION:claimgrind_auditor"
                "The divergence is recorded once, by the auditor"

            // A second finding is recorded without opening a second pause.
            let! again = auditor.Check AuditCheck.Authority DateTimeOffset.UtcNow token

            match outcome, again with
            | AuditOutcome.Diverged(_, first), AuditOutcome.Diverged(_, second) ->
                Expect.equal second first "An active pause is kept, not replaced"
            | _ -> failtest "The tamper is still present"

            let! count = scalar<int64> database "SELECT count(*) FROM claimgrind.divergences"
            Expect.equal count 2L "Each detection is recorded"
        })

/// Full verification covers what the bounded check does not, such as a rewritten head.
let private fullTamperPauses database =
    withAuditor database (fun auditor ->
        task {
            do!
                sql
                    database
                    "ALTER TABLE claimgrind.ledger_head DISABLE TRIGGER USER; UPDATE claimgrind.ledger_head SET entry_hash=decode(repeat('00',32),'hex'); ALTER TABLE claimgrind.ledger_head ENABLE TRIGGER USER"
                    [||]

            let! authority = auditor.Check AuditCheck.Authority DateTimeOffset.UtcNow token
            Expect.equal authority AuditOutcome.Passed "The bounded check does not read the head"
            let! full = auditor.Check AuditCheck.Full DateTimeOffset.UtcNow token

            match full with
            | AuditOutcome.Diverged _ -> ()
            | AuditOutcome.Passed -> failtest "A rewritten head passed full verification"

            let! recorded =
                scalar<string>
                    database
                    "SELECT string_agg(audit_check,',') FROM claimgrind.divergences"

            Expect.equal recorded "FULL" "The full check records its own divergence"
            let! paused = paused database
            Expect.isTrue paused "The full check pauses the register"
        })

let private refused (source: NpgsqlDataSource) statement =
    task {
        try
            use! connection = source.OpenConnectionAsync()
            let! _ = DatabaseSession.execute connection statement [||] token
            return false
        with :? PostgresException ->
            return true
    }

/// The auditor reads and records; it cannot write, resume, lock or read secrets, and nobody can
/// remove a recorded divergence.
let private auditorBounds (database: PostgresFixture.Database) =
    task {
        let auditor = database.AuditorSource

        for statement in
            [
                "UPDATE claimgrind.actors SET enabled=enabled"
                "DELETE FROM claimgrind.grants"
                "UPDATE claimgrind.register_maintenance SET pause_id=NULL"
                "SELECT * FROM claimgrind.ledger_seal"
                "SELECT * FROM claimgrind.sessions"
                "SELECT * FROM claimgrind.lock_ledger_head()"
                "INSERT INTO claimgrind.divergences(audit_check,finding,maintenance_generation) VALUES ('FULL','HEAD',1)"
            ] do
            let! denied = refused auditor statement
            Expect.isTrue denied $"The auditor is refused: {statement}"

        let! denied =
            refused database.RuntimeSource "SELECT claimgrind.record_divergence('FULL','HEAD',NULL)"

        Expect.isTrue denied "Only the auditor records divergences"

        use! connection = auditor.OpenConnectionAsync()

        let! _ =
            DatabaseSession.rows
                connection
                "SELECT claimgrind.record_divergence('FULL','HEAD',NULL)"
                [||]
                token

        let! removable = refused database.OwnerSource "DELETE FROM claimgrind.divergences"
        Expect.isTrue removable "Recorded divergences are permanent, even for the owner"
        let! cleared = refused database.OwnerSource "TRUNCATE claimgrind.divergences"
        Expect.isTrue cleared "Recorded divergences cannot be truncated"
    }

/// Verification needs no administration authority.
let private auditorVerifies (database: PostgresFixture.Database) =
    task {
        let! result =
            Verification.verify
                database.AuditorSource
                database.MasterKey
                None
                None
                DateTimeOffset.UtcNow
                token

        match result with
        | VerificationResult.Verified _ -> ()
        | VerificationResult.Diverged found ->
            failtestf "The auditor's verification diverged: %A" found
    }

[<Tests>]
let tests =
    testList
        "continuous verification"
        [
            testCaseAsync "a consistent register passes both checks" (run consistentPasses)
            testCaseAsync
                "an authority projection tampered as the owner is recorded and pauses the register"
                (run authorityTamperPauses)
            testCaseAsync
                "full verification records what the bounded check cannot see"
                (run fullTamperPauses)
            testCaseAsync "the auditor can only read and record" (run auditorBounds)
            testCaseAsync
                "verification runs as the auditor without administration"
                (run auditorVerifies)
        ]
