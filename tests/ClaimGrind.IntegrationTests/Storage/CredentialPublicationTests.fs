/// Credential publications are written only by the definer, at the database server's clock.
module ClaimGrind.IntegrationTests.CredentialPublicationTests

open System
open Expecto
open Npgsql
open ClaimGrind.Application.Storage
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private refused (source: NpgsqlDataSource) statement =
    task {
        try
            use! connection = source.OpenConnectionAsync()
            let! _ = DatabaseSession.execute connection statement [||] token
            return false
        with :? PostgresException ->
            return true
    }

let private publishedAtServerClock (database: PostgresFixture.Database) =
    task {
        let! _ = caseWorker database.Fixture

        for statement in
            [
                "INSERT INTO claimgrind.credential_publications(actor_id,generation,confirmed_at) SELECT actor_id,credential_generation,'2000-01-01' FROM claimgrind.actors ON CONFLICT DO NOTHING"
                "UPDATE claimgrind.credential_publications SET confirmed_at='2000-01-01'"
            ] do
            let! denied = refused database.RuntimeSource statement
            Expect.isTrue denied $"The runtime cannot choose a publication: {statement}"

        do! sql database "DELETE FROM claimgrind.credential_publications" [||]
        use! connection = database.RuntimeSource.OpenConnectionAsync()
        let before = DateTimeOffset.UtcNow
        let! published = Credentials.settle connection token
        let after = DateTimeOffset.UtcNow

        Expect.equal
            (DatabaseSession.value<int64> 0 published.Head)
            1L
            "The owner's generation is published"

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT confirmed_at FROM claimgrind.credential_publications"
                [||]
                token

        let confirmed = DatabaseSession.instant 0 rows.Head

        Expect.isGreaterThanOrEqual
            confirmed
            (before.AddSeconds -5.)
            "Confirmed at the server's clock"

        Expect.isLessThanOrEqual confirmed (after.AddSeconds 5.) "Confirmed at the server's clock"
        let! again = Credentials.settle connection token

        Expect.equal
            (DatabaseSession.value<int64> 0 again.Head)
            0L
            "A published generation is not republished"
    }

[<Tests>]
let tests =
    testList
        "credential publications"
        [
            testCaseAsync
                "only the definer publishes, at the server's clock"
                (run publishedAtServerClock)
        ]
