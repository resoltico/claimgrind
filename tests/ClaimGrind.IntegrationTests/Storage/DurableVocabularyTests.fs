module ClaimGrind.IntegrationTests.DurableVocabularyTests

open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private corruptRead (read: unit -> Task<unit>) =
    task {
        let mutable rejected = false

        try
            do! read ()
        with :? RecordCorruptException ->
            rejected <- true

        Expect.isTrue
            rejected
            "An unknown permanent token must raise RecordCorruptException on read"
    }

let private readEntry fixture (tx: ReadTx) =
    task {
        let! _ = LedgerReads.findOperation tx (CaseFixtures.operationId (id fixture 10))
        return ()
    }

let private readGrants fixture (tx: ReadTx) =
    task {
        let! _ =
            PeopleReads.grantPage
                tx
                {
                    ActorId = CaseFixtures.actorId (id fixture 1)
                    AfterGrant = None
                    Limit = 50
                }

        return ()
    }

let private readActors (_: Fixture) (tx: ReadTx) =
    task {
        let! _ =
            PeopleReads.actorPage
                tx
                {
                    Role = None
                    Text = None
                    AfterActorId = None
                    Limit = 50
                }

        return ()
    }

let private rawRead (database: PostgresFixture.Database) action =
    task {
        use! connection = database.RuntimeSource.OpenConnectionAsync()
        let! _ = action connection
        return ()
    }

let private rawEntry database =
    rawRead database (fun connection ->
        StoredEntries.operation
            connection
            database.Cipher
            (CaseFixtures.operationId (id database.Fixture 10))
            token)

let private rawGrants database =
    rawRead database (fun connection ->
        TransactionPages.grants
            connection
            (CaseFixtures.actorId (id database.Fixture 1))
            None
            50
            token)

let private rawActors database =
    rawRead database (fun connection -> TransactionPages.actors connection None None None 50 token)

let private rejectsUnknown mutate read raw =
    run (fun database ->
        task {
            let! _ = populated database
            do! mutate database
            do! corruptRead (fun () -> raw database)

            let! boundary =
                database.Fixture.Store.Read
                    {
                        Work = read database.Fixture
                        Requester = ignore
                        CancellationToken = token
                    }

            Expect.equal
                boundary
                (Error StoreFailure.Integrity)
                "The public store boundary reports integrity failure"

            let! result =
                Verification.verify
                    database.AdminSource
                    database.MasterKey
                    None
                    None
                    System.DateTimeOffset.UtcNow
                    token

            match result with
            | VerificationResult.Diverged _ -> ()
            | VerificationResult.Verified _ ->
                failtest "Unknown permanent token must produce DIVERGED"
        })

[<Tests>]
let tests =
    testList
        "unknown durable vocabularies"
        [
            testCaseAsync
                "case act rejects a well-shaped unknown token"
                (rejectsUnknown
                    (fun database ->
                        guardedSql
                            database
                            "UPDATE claimgrind.ledger SET task='case.syntheticUnknown' WHERE operation_id=(SELECT operation_id FROM claimgrind.ledger WHERE aggregate_kind='FAMILY' ORDER BY sequence LIMIT 1)"
                            [||])
                    readEntry
                    rawEntry)
            testCaseAsync
                "role rejects a well-shaped unknown token"
                (rejectsUnknown
                    (fun database ->
                        task {
                            let! _ =
                                PostgresFixture.forced
                                    database
                                    "INSERT INTO claimgrind.grants(actor_id,role,granted_sequence,granted_effect_index) VALUES ($1,'SYNTHETIC_UNKNOWN',1,0)"
                                    [| box (id database.Fixture 1) |]

                            return ()
                        })
                    readGrants
                    rawGrants)
            testCaseAsync
                "principal kind rejects a well-shaped unknown token"
                (rejectsUnknown
                    (fun database ->
                        sql
                            database
                            "UPDATE claimgrind.actors SET principal_kind='SYNTHETIC_UNKNOWN' WHERE actor_id=$1"
                            [| box (id database.Fixture 1) |])
                    readActors
                    rawActors)
        ]
