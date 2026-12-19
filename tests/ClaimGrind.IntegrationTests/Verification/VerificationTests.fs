module ClaimGrind.IntegrationTests.VerificationTests

open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport
open ClaimGrind.IntegrationTests.VerificationScenarioInputs
open ClaimGrind.IntegrationTests.LedgerFindingScenarios
open ClaimGrind.IntegrationTests.PeopleFindingScenarios
open ClaimGrind.IntegrationTests.StoredDataFindingScenarios


let private requestEffectAgreement (database: PostgresFixture.Database) =
    task {
        let! _ = populated database
        let sequence = CaseFixtures.sequence 4L
        let! original = row database sequence
        let request, snapshot = livePayload (CaseFixtures.reference "synthetic-a") original

        let forged =
            { snapshot with
                State =
                    CaseState.map
                        (fun fields ->
                            { fields with
                                Handling =
                                    Handling.Closed
                                        {
                                            Outcome = ClosureOutcome.Settled
                                            Note = None
                                        }
                            })
                        snapshot.State
            }

        Expect.isOk
            (ClaimGrind.Domain.Aggregates.CaseFamily.validateSnapshot forged)
            "CLOSED remains intrinsically representable"
        // Recommit the retained request/result, rehash every affected link and replace the head.
        do! rewrite database sequence (updateCase request forged)
        let bytes = CaseRecord.encodeSnapshot forged
        // Only status and snapshot change; all other projection facts remain the same.
        do!
            sql
                database
                "UPDATE claimgrind.cases SET snapshot=$1,status='CLOSED' WHERE case_id=$2"
                [| box bytes; box (CaseId.value forged.CaseId) |]

        use! connection = database.OwnerSource.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT snapshot,status FROM claimgrind.cases WHERE case_id=$1"
                [| box (CaseId.value forged.CaseId) |]
                token

        Expect.equal
            (DatabaseSession.value<byte array> 0 rows.Head)
            bytes
            "Projection agrees with the forged retained snapshot"

        Expect.equal
            (DatabaseSession.value<string> 1 rows.Head)
            "CLOSED"
            "Independent closed projection expectation"

        let! retained = row database sequence

        let _, retainedSnapshot =
            livePayload (CaseFixtures.reference "synthetic-a") retained

        Expect.equal
            retainedSnapshot
            forged
            "The rehashed retained snapshot matches the materialized state"

        let! result =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        Expect.equal
            result
            (VerificationResult.Diverged
                {
                    Sequence = Some sequence
                    Finding = VerificationFinding.StateSequence
                    Attachment = None
                })
            "A self-consistent hash, head and projection cannot substitute for the OPEN request effect"
    }

let private workIndexPrecedence (database: PostgresFixture.Database) =
    task {
        let! _ = populated database
        let! checkpoint = verified database

        do!
            sql
                database
                "UPDATE claimgrind.cases SET status='CLOSED',follow_up=DATE '2027-12-31',work_search_text='unrelated search material'; UPDATE claimgrind.actors SET enabled=false"
                [||]

        do! finding VerificationFinding.CaseStatusProjection database
        do! sql database "UPDATE claimgrind.cases SET status='OPENED'" [||]
        do! finding VerificationFinding.PeopleProjection database
        do! sql database "UPDATE claimgrind.actors SET enabled=true" [||]
        do! finding VerificationFinding.CaseWorkProjection database
        do! sql database "UPDATE claimgrind.cases SET follow_up=NULL" [||]
        do! finding VerificationFinding.CaseWorkProjection database
        do! sql database "UPDATE claimgrind.cases SET work_search_text=NULL" [||]
        let! restored = verified database

        Expect.equal
            restored
            checkpoint
            "Repairing only projections restores the original verified head"
    }

[<Tests>]
let tests =
    testList
        "typed ledger verification"
        [
            testCaseAsync
                "a self-consistent rehashed OPEN cannot assert a CLOSED result"
                (run requestEffectAgreement)
            for occurrences in [ 2; 3 ] do
                for earlier in [ None; Some 3L; Some 4L ] do
                    testCaseAsync
                        ($"duplicate identity with {occurrences} occurrences and corruption {earlier}")
                        (run (duplicateIdentity earlier occurrences))
            for index, (code, check) in List.indexed findingCases do
                testCaseAsync
                    (string index
                     + " "
                     + VerificationFinding.token code
                     + " has an exact real-boundary control")
                    (run check)
            testCaseAsync "disabled historical executors are divergence" (run disabledExecutor)
            testCaseAsync
                "human-only grant targets remain a permanent people invariant"
                (run serviceGrantTarget)
            testCaseAsync
                "people history cannot remove the last enabled human installation owner"
                (run lastOwner)
            testCaseAsync
                "replay refuses an enabled executor without the as-of case capability"
                (run asOfCapabilityRequired)
            testCaseAsync
                "the first finding has stable precedence under multiple damaged properties"
                (run precedence)
            testCaseAsync
                "case work indexes preserve case people work and fence finding precedence"
                (run workIndexPrecedence)
            testCaseAsync
                "malformed actor projections are divergence rather than I/O failure"
                (run malformedProjection)
            testCaseAsync
                "case-scoped people is resolved against earlier ledger cases, not final projections"
                (run priorCaseRequired)
            testCaseAsync
                "malformed retained instants are typed payload divergence"
                (run malformedInstant)
            testCaseAsync
                "an invalid optional projection date cannot disappear as NULL"
                (run malformedOptionalDate)
            testCaseAsync "malformed numeric projections are typed divergence" (run malformedAmount)
            testCaseAsync "real database I/O failure remains FAILED" (run ioFailure)
        ]
