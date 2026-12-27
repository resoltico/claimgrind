module ClaimGrind.IntegrationTests.ProviderSignOutTests

open System
open System.Threading
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.TestSupport

let private token = CancellationToken.None
let private tag = SessionResults.providerSessionTag

let private person subject =
    PrincipalKey.human "https://issuer.example/" subject
    |> Result.toOption
    |> Option.get

let private now () =
    let instant = DateTimeOffset.UtcNow

    PersonSignIn.Proven
        {
            IssuedAt = instant
            AuthenticatedAt = instant
        }

let private complete (store: ISessionStore) principal provider flow =
    store.Create(
        principal,
        Some
            {
                Flow = flow
                Person = now ()
                ProviderSession = provider |> Option.map tag
            },
        (fun _ _ -> [| 1uy |]),
        None,
        TimeSpan.FromMinutes 30.,
        TimeSpan.FromHours 8.,
        token
    )

let private signIn (store: ISessionStore) principal provider =
    task {
        let! flow = store.StartFlow token
        return! complete store principal provider flow |> SessionResults.value
    }

let private anna = person "anna"
let private berta = person "berta"

/// Two people, each with a session from two of the provider's sessions and one that names none.
let private open' store =
    task {
        let opened = ResizeArray<string * string>()

        for name, principal in [ "anna", anna; "berta", berta ] do
            for provider in [ Some "first"; Some "second"; None ] do
                let! key = signIn store principal provider
                opened.Add(name + "/" + defaultArg provider "none", key)

        return List.ofSeq opened
    }

let private live (store: ISessionStore) opened =
    task {
        let found = ResizeArray<string>()

        for name, key in opened do
            let! payload = store.Retrieve(key, None, token) |> SessionResults.payload

            if payload.IsSome then
                found.Add name

        return List.ofSeq found
    }

let private clear (database: PostgresFixture.Database) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()

        let! _ =
            DatabaseSession.execute connection "DELETE FROM claimgrind.sessions" [||] token

        return ()
    }

let private endsExactly database (store: ISessionStore) =
    task {
        for signOut, expected, message in
            [
                ProviderSignOut.Session(tag "first", Some anna),
                [ "anna/first" ],
                "A person and a session"
                ProviderSignOut.Session(tag "first", None),
                [ "anna/first"; "berta/first" ],
                "Only a session"
                ProviderSignOut.Person anna,
                [ "anna/first"; "anna/second"; "anna/none" ],
                "Only a person"
                ProviderSignOut.Session(tag "first", Some(person "carla")),
                [],
                "A session under another person's name"
                ProviderSignOut.Session(tag "third", None), [], "An unknown session"
                ProviderSignOut.Person(person "carla"), [], "A person without sessions"
            ] do
            do! clear database
            let! opened = open' store
            let! first = store.EndFromProvider(signOut, token)

            Expect.equal
                first.Ended
                (List.replicate expected.Length SessionEndReason.ProviderSignOut)
                $"{message}: each ended session is counted with its reason"

            Expect.isEmpty first.Value $"{message}: nobody here has an account"
            let! remaining = live store opened

            Expect.equal
                remaining
                (opened |> List.map fst |> List.except expected)
                $"{message}: exactly the named sessions end"

            let! repeated = store.EndFromProvider(signOut, token)
            Expect.isEmpty repeated.Ended $"{message}: the same message again ends nothing more"
            let! unchanged = live store opened
            Expect.equal unchanged remaining $"{message}: the others stay after the repetition"
    }

let private signInUnderWay database (store: ISessionStore) =
    task {
        do! clear database
        let! before = store.StartFlow token
        let! others = store.StartFlow token
        let! ended = store.EndFromProvider(ProviderSignOut.Person anna, token)
        Expect.isEmpty ended.Ended "The person has no session yet"

        let! refused =
            task {
                try
                    let! _ = complete store anna (Some "first") before
                    return false
                with :? Security.Authentication.AuthenticationException ->
                    return true
            }

        Expect.isTrue refused "A sign-in that started before the sign-out cannot complete"
        let! other = complete store berta (Some "first") others |> SessionResults.value
        let! again = signIn store anna (Some "third")
        let! remaining = live store [ "berta", other; "anna", again ]

        Expect.equal
            remaining
            [ "berta"; "anna" ]
            "Another person's sign-in and a later one of the same person complete"
    }

let private renewalKeepsTheName database (store: ISessionStore) =
    task {
        do! clear database
        let! key = signIn store anna (Some "first")
        let mutable sealed' = None

        let! renewed =
            store.Renew(
                key,
                anna,
                (fun binding ->
                    sealed' <- Some binding
                    [| 2uy |]),
                (fun _ _ -> true),
                token
            )

        ignore renewed

        Expect.equal
            (sealed' |> Option.bind _.ProviderSession)
            (Some(tag "first"))
            "A renewed ticket is sealed to the provider's session"

        let! ended = store.EndFromProvider(ProviderSignOut.Session(tag "first", None), token)

        Expect.equal
            ended.Ended
            [ SessionEndReason.ProviderSignOut ]
            "A renewed session ends with the provider's"
    }

let private namesTheAccount (database: PostgresFixture.Database) (store: ISessionStore) =
    task {
        do! clear database
        let! _ = StoreFixtures.bootstrap database.Fixture
        // A sign-in counts for the account once it is later than the account by the clock allowance.
        do! Threading.Tasks.Task.Delay(TimeSpan.FromSeconds 3.)
        let! _ = signIn store database.Fixture.Owner (Some "first")
        let! _ = signIn store database.Fixture.Owner (Some "first")
        let! ended = store.EndFromProvider(ProviderSignOut.Session(tag "first", None), token)
        Expect.equal ended.Ended.Length 2 "Both sessions of the provider's one end"
        Expect.equal ended.Value.Length 1 "Their account is named once"
        Expect.notEqual ended.Value [ Guid.Empty ] "It is an account ID"
    }

/// Proven sign-outs take turns at a place of their own, so waiting ones leave sessions usable.
let private takesTurns (database: PostgresFixture.Database) (store: ISessionStore) =
    task {
        do! clear database
        let! key = signIn store anna (Some "first")

        let! opened =
            ClaimGrind.Server.Composition.Runtime.openConnection
                (PostgresFixture.runtimeConnectionString database)
                database.MasterKey
                PostgresFixture.ledgerKey
                token

        use runtime =
            match opened with
            | Ok runtime -> runtime
            | Error fault -> failtestf "The runtime did not open: %A" fault

        use! holder = database.OwnerSource.OpenConnectionAsync()
        use! transaction = holder.BeginTransactionAsync()

        let! _ =
            DatabaseSession.rows
                holder
                "SELECT position FROM claimgrind.browser_flow_order FOR UPDATE"
                [||]
                token

        let signOut = ProviderSignOut.Session(tag "first", None)
        let first = runtime.Sessions.EndFromProvider(signOut, token)
        let watch = Diagnostics.Stopwatch.StartNew()
        let second = runtime.Sessions.EndFromProvider(signOut, token)

        let! retrieved =
            runtime.Sessions.Retrieve(key, None, token) |> SessionResults.payload

        Expect.isSome retrieved "A session is still usable while sign-outs wait"

        let! refused =
            task {
                try
                    let! _ = second
                    return false
                with :? ClaimGrind.Server.AdmissionRejectedException ->
                    return true
            }

        Expect.isTrue refused "A proven sign-out does not wait for ever"

        Expect.isGreaterThan
            watch.Elapsed
            (TimeSpan.FromSeconds 2.9)
            "It waits 3 seconds, because the provider does not repeat it"

        do! transaction.CommitAsync()
        let! ended = first
        Expect.equal ended.Ended.Length 1 "The one whose turn it was ends the session"
    }

let private suite () =
    task {
        let! database = PostgresFixture.create ()

        try
            let store =
                SessionStore(database.RuntimeSource, database.Installation) :> ISessionStore

            do! endsExactly database store
            do! signInUnderWay database store
            do! renewalKeepsTheName database store
            do! namesTheAccount database store
            do! takesTurns database store
        finally
            database.Fixture.Dispose()
    }

[<Tests>]
let tests =
    testCaseAsync
        "a sign-out at the provider ends exactly the sessions it names"
        (async { do! suite () |> Async.AwaitTask })
