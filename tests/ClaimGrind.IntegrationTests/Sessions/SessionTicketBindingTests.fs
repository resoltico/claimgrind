module ClaimGrind.IntegrationTests.SessionTicketBindingTests

open System
open System.Security.Claims
open System.Threading.Tasks
open Expecto
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application.Storage
open ClaimGrind.TestSupport
open ClaimGrind.Server
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.DataProtection

// A stored browser session must belong to the cookie key it was issued under. Neither the runtime
// login nor a writer that bypasses table privileges may move a ticket to another key or bring back
// an ended session.

let private issuer = Uri "https://issuer.example/"

let private ticket subject =
    AuthenticationTicket(
        ClaimsPrincipal(ClaimsIdentity([ Claim("sub", subject) ], "oidc")),
        CookieAuthenticationDefaults.AuthenticationScheme
    )

let private adapter (database: PostgresFixture.Database) provider =
    OidcTicketStore(
        issuer,
        ClaimGrind.TestSupport.SyntheticMethod.accepted,
        TimeSpan.FromMinutes 30.,
        TimeSpan.FromHours 8.,
        SessionStore(database.RuntimeSource, database.Installation),
        SessionResults.providerSessionTag,
        provider,
        ignore
    )
    :> ITicketStore

let private subject (retrieved: AuthenticationTicket | null) =
    match retrieved with
    | null -> None
    | ticket -> ticket.Principal.FindFirst "sub" |> Option.ofObj |> Option.map _.Value

let private principalKey subject =
    PrincipalKey.human (string issuer) subject
    |> Result.toOption
    |> Option.get
    |> PrincipalKey.naturalKey

/// Builds, from the catalog, one statement that deletes the attacker's row and reinserts it with the
/// attacker's primary key and every other column taken from the victim's row (the field-test attack).
let private transplantStatement (database: PostgresFixture.Database) =
    task {
        use! connection = database.SuperuserSource.OpenConnectionAsync()

        use command =
            new NpgsqlCommand(
                """
                SELECT quote_ident(a.attname), coalesce(a.attnum = ANY(i.indkey), false)
                FROM pg_attribute a
                LEFT JOIN pg_index i ON i.indrelid = a.attrelid AND i.indisprimary
                WHERE a.attrelid = 'claimgrind.sessions'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                ORDER BY a.attnum
                """,
                connection
            )

        use! reader = command.ExecuteReaderAsync()
        let columns = ResizeArray<string * bool>()

        while reader.Read() do
            columns.Add(reader.GetString 0, reader.GetBoolean 1)

        let all = columns |> Seq.map fst |> String.concat ","

        let values =
            columns
            |> Seq.map (fun (name, key) -> (if key then "a." else "v.") + name)
            |> String.concat ","

        let keys = columns |> Seq.filter snd |> Seq.map fst |> String.concat ","

        Expect.isNonEmpty keys "The sessions table has a primary key"

        return
            "WITH v AS (SELECT * FROM claimgrind.sessions WHERE principal_key=$1), "
            + $"a AS (DELETE FROM claimgrind.sessions WHERE principal_key=$2 RETURNING {keys}) "
            + $"INSERT INTO claimgrind.sessions ({all}) SELECT {values} FROM a, v"
    }

let private transplant
    (database: PostgresFixture.Database)
    (source: NpgsqlDataSource)
    victim
    attacker
    =
    task {
        let! statement = transplantStatement database
        use! connection = source.OpenConnectionAsync()
        use command = new NpgsqlCommand(statement, connection)
        command.Parameters.Add(NpgsqlParameter(Value = principalKey victim)) |> ignore
        command.Parameters.Add(NpgsqlParameter(Value = principalKey attacker)) |> ignore
        return! command.ExecuteNonQueryAsync()
    }

let private refusedByPrivileges (database: PostgresFixture.Database) provider =
    task {
        let store = adapter database provider
        let! _ = store.StoreAsync(ticket "transplant-owner")
        let! attacker = store.StoreAsync(ticket "transplant-attacker")

        let! accepted =
            task {
                try
                    let! moved =
                        transplant
                            database
                            database.RuntimeSource
                            "transplant-owner"
                            "transplant-attacker"

                    Expect.equal moved 1 "An accepted transplant moves exactly one row"
                    return true
                with :? PostgresException as error when
                    error.SqlState = PostgresErrorCodes.InsufficientPrivilege ->
                    return false
            }

        let! retrieved = store.RetrieveAsync attacker

        Expect.notEqual
            (subject retrieved)
            (Some "transplant-owner")
            "The runtime login cannot give an attacker's cookie another person's session"

        Expect.isFalse accepted "The runtime login cannot write session rows directly"
    }

let private boundToKey (database: PostgresFixture.Database) provider =
    task {
        let store = adapter database provider
        let! _ = store.StoreAsync(ticket "bound-owner")
        let! attacker = store.StoreAsync(ticket "bound-attacker")
        // The superuser stands in for any writer that gets past the grants.
        let! moved =
            transplant database database.SuperuserSource "bound-owner" "bound-attacker"

        Expect.equal moved 1 "The positive control moves the stored row"
        let! retrieved = store.RetrieveAsync attacker

        Expect.isNone
            (subject retrieved)
            "A ticket sealed for one cookie key is refused under another, whatever wrote the row"
    }

let private run (source: NpgsqlDataSource) (statement: string) =
    task {
        use! connection = source.OpenConnectionAsync()
        use command = new NpgsqlCommand(statement, connection)
        let! _ = command.ExecuteNonQueryAsync()
        ()
    }

let private boundToProviderSession (database: PostgresFixture.Database) provider =
    task {
        let store = adapter database provider
        let! key = store.StoreAsync(ticket "named-person")
        let! before = store.RetrieveAsync key
        Expect.equal (subject before) (Some "named-person") "The positive control reads it"

        do!
            run
                database.SuperuserSource
                ("UPDATE claimgrind.sessions SET provider_session=repeat('a',64) WHERE principal_key='"
                 + principalKey "named-person"
                 + "'")

        let! after = store.RetrieveAsync key

        Expect.isNone
            (subject after)
            "A ticket is refused once its row names another of the provider's sessions"
    }

let private endedStaysEnded (database: PostgresFixture.Database) provider =
    task {
        let store = adapter database provider
        let! key = store.StoreAsync(ticket "revival-person")
        let! before = store.RetrieveAsync key

        Expect.equal
            (subject before)
            (Some "revival-person")
            "The positive control reads the live session"

        do!
            run
                database.SuperuserSource
                ("CREATE TABLE claimgrind.saved_session AS SELECT * FROM claimgrind.sessions WHERE principal_key='"
                 + principalKey "revival-person"
                 + "'; GRANT SELECT ON claimgrind.saved_session TO claimgrind_runtime")

        do! store.RemoveAsync key

        let! revived =
            task {
                try
                    do!
                        run
                            database.RuntimeSource
                            "INSERT INTO claimgrind.sessions SELECT * FROM claimgrind.saved_session"

                    return true
                with :? PostgresException as error when
                    error.SqlState = PostgresErrorCodes.InsufficientPrivilege ->
                    return false
            }

        let! after = store.RetrieveAsync key
        do! run database.SuperuserSource "DROP TABLE claimgrind.saved_session"
        Expect.isNone (subject after) "Reinserting an ended session's row does not revive it"
        Expect.isFalse revived "The runtime login cannot reinsert an ended session row"
    }

let private recreationRefused (database: PostgresFixture.Database) provider =
    task {
        let store = adapter database provider
        let! key = store.StoreAsync(ticket "recreated-person")

        do!
            run
                database.SuperuserSource
                ("CREATE TABLE claimgrind.saved_session AS SELECT * FROM claimgrind.sessions WHERE principal_key='"
                 + principalKey "recreated-person"
                 + "'; GRANT SELECT ON claimgrind.saved_session TO claimgrind_runtime")

        do! store.RemoveAsync key

        // The runtime may create sessions, but only through the definer, which remembers ended digests.
        let! recreated =
            task {
                try
                    do!
                        run
                            database.RuntimeSource
                            """SELECT claimgrind.create_session(key_digest,principal_key,protected_ticket,recovery_generation,
                                   credential_actor,credential_generation,provider_session,clock_timestamp(),absolute_expiry,idle_seconds)
                               FROM claimgrind.saved_session"""

                    return true
                with :? PostgresException as error when error.SqlState = "CC004" ->
                    return false
            }

        let! after = store.RetrieveAsync key
        do! run database.SuperuserSource "DROP TABLE claimgrind.saved_session"
        Expect.isFalse recreated "An ended session's digest cannot be used for a new row"
        Expect.isNone (subject after) "The ended session stays ended"
    }

let private within check =
    async {
        do!
            task {
                let! database = PostgresFixture.create ()

                try
                    let! _ = StoreFixtures.bootstrap database.Fixture
                    do! check database (EphemeralDataProtectionProvider())
                finally
                    database.Fixture.Dispose()
            }
            |> Async.AwaitTask
    }

[<Tests>]
let tests =
    testList
        "Session ticket binding"
        [
            testCaseAsync
                "the runtime login cannot transplant a session ticket"
                (within refusedByPrivileges)
            testCaseAsync "a ticket moved to another cookie key is refused" (within boundToKey)
            testCaseAsync
                "a ticket under another provider session is refused"
                (within boundToProviderSession)
            testCaseAsync "reinserting an ended session does not revive it" (within endedStaysEnded)
            testCaseAsync
                "an ended session cannot be recreated through the session functions"
                (within recreationRefused)
        ]
