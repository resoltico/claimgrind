/// A page that shows stored history reads every entry it shows through the verifying restore:
/// ciphertext that does not authenticate, content its entry hash does not cover and a hash the
/// pinned ledger key did not sign are each refused as an integrity failure, never displayed.
module ClaimGrind.IntegrationTests.DisplayReadVerificationTests

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.IntegrationTests.VerificationSupport

let private caseId (database: ClaimGrind.TestSupport.PostgresFixture.Database) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows connection "SELECT case_id FROM claimgrind.cases" [||] token

        return
            DatabaseSession.value<Guid> 0 (List.exactlyOne rows)
            |> CaseId.create
            |> Option.get
    }

let private timeline (database: ClaimGrind.TestSupport.PostgresFixture.Database) case =
    database.Fixture.Store.Read
        {
            Requester = ignore
            CancellationToken = token
            Work =
                fun tx ->
                    LedgerReads.timelinePage
                        tx
                        {
                            CaseId = case
                            Filter = None
                            Range = None
                            BeforePosition = None
                            Limit = 10
                        }
        }

/// The tamper runs after a verified history; the same page read intact first shows the entry.
let private refusedAfter statement =
    run (fun database ->
        task {
            let! _ = populated database
            let! case = caseId database
            let! intact = timeline database case

            match intact with
            | Ok page -> Expect.isNonEmpty page.Items "The intact page shows the opening"
            | Error failure -> failtestf "The intact page fails: %A" failure

            let! _ = verified database
            do! guardedSql database statement [||]
            let! tampered = timeline database case

            Expect.equal
                (tampered |> Result.map (fun page -> page.Items.Length))
                (Error StoreFailure.Integrity)
                "The tampered page is refused as an integrity failure"
        })

[<Tests>]
let tests =
    testList
        "display read verification"
        [
            testCaseAsync "ciphertext that does not authenticate is refused"
            <| refusedAfter
                "UPDATE claimgrind.ledger_compartments SET payload=overlay(payload PLACING decode(lpad(to_hex(get_byte(payload,0) # 1),2,'0'),'hex') FROM 1 FOR 1) WHERE payload IS NOT NULL"

            testCaseAsync "public content the entry hash does not cover is refused"
            <| refusedAfter
                "UPDATE claimgrind.ledger SET recorded_at=recorded_at+interval '1 microsecond'"

            // Two authentic entries trade places: everything a row holds except its position and
            // operation identity, with their effects and compartments. Each is genuine where it was.
            testCaseAsync "an authentic entry moved to another position is refused"
            <| refusedAfter
                """
CREATE TEMPORARY TABLE swap AS SELECT max(sequence) AS a, max(sequence)-1 AS b FROM claimgrind.ledger;
CREATE TEMPORARY TABLE original AS SELECT l.* FROM claimgrind.ledger l, swap WHERE l.sequence IN (swap.a,swap.b);
UPDATE claimgrind.ledger SET entry_hash=sha256(entry_hash) FROM swap WHERE sequence=swap.a;
UPDATE claimgrind.ledger l SET previous_hash=o.previous_hash,entry_hash=o.entry_hash,installation_format=o.installation_format,actor_id=o.actor_id,recorded_at=o.recorded_at,business_date=o.business_date,aggregate_kind=o.aggregate_kind,structure=o.structure,task=o.task,signature=o.signature,session_role=o.session_role
  FROM original o, swap WHERE l.sequence=swap.b AND o.sequence=swap.a;
UPDATE claimgrind.ledger l SET previous_hash=o.previous_hash,entry_hash=o.entry_hash,installation_format=o.installation_format,actor_id=o.actor_id,recorded_at=o.recorded_at,business_date=o.business_date,aggregate_kind=o.aggregate_kind,structure=o.structure,task=o.task,signature=o.signature,session_role=o.session_role
  FROM original o, swap WHERE l.sequence=swap.a AND o.sequence=swap.b;
UPDATE claimgrind.ledger_effects SET operation_sequence=-1 FROM swap WHERE operation_sequence=swap.a;
UPDATE claimgrind.ledger_effects SET operation_sequence=swap.a FROM swap WHERE operation_sequence=swap.b;
UPDATE claimgrind.ledger_effects SET operation_sequence=swap.b FROM swap WHERE operation_sequence=-1;
UPDATE claimgrind.ledger_compartments SET operation_sequence=-1 FROM swap WHERE operation_sequence=swap.a;
UPDATE claimgrind.ledger_compartments SET operation_sequence=swap.a FROM swap WHERE operation_sequence=swap.b;
UPDATE claimgrind.ledger_compartments SET operation_sequence=swap.b FROM swap WHERE operation_sequence=-1"""

            testCaseAsync "an entry hash the ledger key did not sign is refused"
            <| refusedAfter
                "UPDATE claimgrind.ledger SET signature=overlay(signature PLACING decode(lpad(to_hex(get_byte(signature,10) # 1),2,'0'),'hex') FROM 11 FOR 1)"
        ]
