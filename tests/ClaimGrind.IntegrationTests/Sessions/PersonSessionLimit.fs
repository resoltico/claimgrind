module internal ClaimGrind.IntegrationTests.PersonSessionLimit

open ClaimGrind.TestSupport

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage

let private token = CancellationToken.None

let private other =
    PrincipalKey.human "https://issuer.example/" "someone-else"
    |> Result.toOption
    |> Option.get

let private execute (database: PostgresFixture.Database) statement parameters =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! _ = DatabaseSession.execute connection statement parameters token
        return ()
    }

let private create (store: ISessionStore) principal =
    store.Create(
        principal,
        None,
        (fun _ _ -> [| 1uy |]),
        None,
        TimeSpan.FromMinutes 30.,
        TimeSpan.FromHours 8.,
        token
    )

let private createMany store principal number =
    task {
        let keys = ResizeArray<string>()

        for _ in 1..number do
            let! created = create store principal
            Expect.isEmpty created.Ended "Sessions within the limit end nobody's session"
            keys.Add created.Value

        return List.ofSeq keys
    }

let private live (store: ISessionStore) keys =
    task {
        let found = ResizeArray<string>()

        for key in keys do
            let! payload = store.Retrieve(key, None, token) |> SessionResults.payload

            if payload.IsSome then
                found.Add key

        return List.ofSeq found
    }

let private oldestActivityEnds database store =
    task {
        do! execute database "DELETE FROM claimgrind.sessions" [||]
        let! others = createMany store other 2
        let! own = createMany store SessionResults.principal 20
        let unused = own[7]

        // The other person's sessions have the oldest activity of all.
        do!
            execute
                database
                "UPDATE claimgrind.sessions SET created_at=clock_timestamp()-interval '20 minutes',last_activity=clock_timestamp()-CASE WHEN key_digest=encode(sha256(convert_to($1,'UTF8')),'hex') THEN interval '10 minutes' WHEN principal_key=$2 THEN interval '15 minutes' ELSE interval '5 minutes' END"
                [| box unused; box (PrincipalKey.naturalKey other) |]

        let! created = create store SessionResults.principal

        Expect.equal
            created.Ended
            [ SessionEndReason.PersonLimit ]
            "The 21st sign-in ends one session and says why"

        let! remaining = live store (created.Value :: own)

        Expect.equal
            remaining
            (created.Value :: List.except [ unused ] own)
            "The session with the oldest activity is the one that ends"

        let! untouched = live store others
        Expect.equal untouched others "Another person's older sessions stay"
    }

let private expiredTakesNoPlace database store lifetime =
    task {
        do! execute database "DELETE FROM claimgrind.sessions" [||]
        let! own = createMany store SessionResults.principal 20

        // Creation removes 128 expired sessions; these come before the person's own expired one.
        do!
            execute
                database
                "INSERT INTO claimgrind.sessions(key_digest,protected_ticket,payload_version,created_at,absolute_expiry,last_activity,idle_seconds,principal_key,recovery_generation) SELECT lpad(to_hex(n),64,'0'),decode('01','hex'),2,clock_timestamp()-interval '3 hours',clock_timestamp()-interval '2 hours',clock_timestamp()-interval '3 hours',1800,repeat('b',64),(SELECT generation FROM claimgrind.recovery_generation) FROM generate_series(1,128) n"
                [||]

        do!
            execute
                database
                $"UPDATE claimgrind.sessions SET created_at=clock_timestamp()-interval '2 hours',{lifetime} WHERE key_digest=encode(sha256(convert_to($1,'UTF8')),'hex')"
                [| box own.Head |]

        let! created = create store SessionResults.principal

        Expect.equal
            created.Ended
            (List.replicate 128 SessionEndReason.Expired)
            "An expired session that is still stored takes no place"

        let! remaining = live store own.Tail
        Expect.equal remaining own.Tail "Every live session stays"
    }

let private waitForBoth (database: PostgresFixture.Database) =
    task {
        // The statements of a session are shown to its own role only.
        use! connection = database.RuntimeSource.OpenConnectionAsync()
        let until = DateTime.UtcNow.AddSeconds 3.
        let mutable waiting = 0L

        while waiting < 2L && DateTime.UtcNow < until do
            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type='Lock' AND query LIKE '%browser_flow_order FOR UPDATE%' AND pid<>pg_backend_pid()"
                    [||]
                    token

            waiting <- DatabaseSession.value<int64> 0 rows.Head

            if waiting < 2L then
                do! Task.Delay 10

        Expect.equal waiting 2L "Both sign-ins are under way at the same moment"
    }

let private simultaneousSignIns (database: PostgresFixture.Database) store =
    task {
        do! execute database "DELETE FROM claimgrind.sessions" [||]
        let! own = createMany store SessionResults.principal 19
        use! holder = database.OwnerSource.OpenConnectionAsync()
        use! transaction = holder.BeginTransactionAsync()

        let! _ =
            DatabaseSession.rows
                holder
                "SELECT position FROM claimgrind.browser_flow_order FOR UPDATE"
                [||]
                token

        let first = create store SessionResults.principal
        let second = create store SessionResults.principal
        do! waitForBoth database
        do! transaction.CommitAsync()
        let! created = Task.WhenAll(first, second)

        Expect.equal
            (created |> List.ofArray |> List.collect _.Ended)
            [ SessionEndReason.PersonLimit ]
            "Two sign-ins for the last place end one session between them"

        let! remaining = live store ((created |> List.ofArray |> List.map _.Value) @ own)

        Expect.equal
            remaining
            ((created |> List.ofArray |> List.map _.Value) @ own.Tail)
            "Both new sessions stay and the oldest one ends"
    }

/// One kind of session has a credential and the other has none; a sign-in counts only its own kind.
let private kindsCountApart () =
    task {
        let! database = PostgresFixture.create ()

        try
            let! _ = StoreFixtures.bootstrap database.Fixture
            let owner = database.Fixture.Owner

            let store =
                SessionStore(database.RuntimeSource, database.Installation) :> ISessionStore

            // A sign-in counts for the account once it is later than it by the clock allowance.
            do! Task.Delay(TimeSpan.FromSeconds 3.)

            let signIn proven =
                task {
                    let! flow = store.StartFlow token
                    let now = DateTimeOffset.UtcNow

                    let authentication =
                        {
                            IssuedAt = now
                            AuthenticatedAt = now
                        }

                    let person =
                        if proven then
                            PersonSignIn.Proven authentication
                        else
                            PersonSignIn.Unproven authentication

                    let mutable credential = false

                    let! changes =
                        store.Create(
                            owner,
                            Some(SessionResults.completed (flow, person)),
                            (fun binding _ ->
                                credential <- binding.CredentialActor.IsSome
                                [| 1uy |]),
                            None,
                            TimeSpan.FromMinutes 30.,
                            TimeSpan.FromHours 8.,
                            token
                        )

                    Expect.equal credential proven "Only a proven sign-in has a credential"
                    return changes
                }

            let signInMany proven number =
                task {
                    let keys = ResizeArray<string>()

                    for _ in 1..number do
                        let! created = signIn proven
                        Expect.isEmpty created.Ended "The other kind takes none of these places"
                        keys.Add created.Value

                    return List.ofSeq keys
                }

            let! proven = signInMany true 20
            let! unproven = signInMany false 20
            let! beyond = signIn false

            Expect.equal
                beyond.Ended
                [ SessionEndReason.PersonLimit ]
                "The 21st unproven sign-in ends one of its own kind"

            let! remaining = live store proven
            Expect.equal remaining proven "Unproven sign-ins end no proven session"
            let unproven = beyond.Value :: unproven.Tail
            let! next = signIn true

            Expect.equal
                next.Ended
                [ SessionEndReason.PersonLimit ]
                "The 21st proven sign-in ends one of its own kind"

            let! remaining = live store unproven
            Expect.equal remaining unproven "A proven sign-in ends no unproven session"
        finally
            database.Fixture.Dispose()
    }

let run (database: PostgresFixture.Database) =
    task {
        let store =
            SessionStore(database.RuntimeSource, database.Installation) :> ISessionStore

        do! oldestActivityEnds database store

        do!
            expiredTakesNoPlace
                database
                store
                "last_activity=clock_timestamp()-interval '5 minutes',absolute_expiry=clock_timestamp()-interval '1 minute'"

        do! expiredTakesNoPlace database store "last_activity=clock_timestamp()-interval '1 hour'"
        do! simultaneousSignIns database store
        do! kindsCountApart ()
    }
