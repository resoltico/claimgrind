module ClaimGrind.IntegrationTests.RequesterContextTests

open System
open System.Threading.Tasks
open Expecto
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private read =
    function
    | Outcome.Succeeded value -> value
    | other -> failtestf "Expected successful request administration: %A" other

let private principal kind subject =
    PrincipalKey.ofKind kind "https://issuer.example/" subject
    |> Result.defaultWith (string >> failtest)

let private rows (database: PostgresFixture.Database) statement =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        return! DatabaseSession.rows connection statement [||] token
    }

/// Recomputes every stored request's MAC, as the writer would after recording these values.
let private resealed (database: PostgresFixture.Database) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()

        let! stored =
            DatabaseSession.rows
                connection
                $"SELECT {AccessRequests.columns} FROM claimgrind.access_request"
                [||]
                token

        for row in stored do
            let! _ =
                DatabaseSession.execute
                    connection
                    "UPDATE claimgrind.access_request SET mac=$1 WHERE principal_key=$2"
                    [| box (AccessRequests.mac database.Cipher row); row[9] |]
                    token

            ()
    }

let private unregistered claims outcome =
    match outcome with
    | Outcome.Succeeded {
                            Requester = RequesterState.NotRegistered requester
                        } ->
        Expect.equal
            requester.Claims
            claims
            "Only independently admitted authentication hints are returned"
    | other -> failtestf "Expected NOT_REGISTERED requester: %A" other

let private lifecycle (database: PostgresFixture.Database) =
    task {
        let! owner = bootstrap database.Fixture
        let human = principal PrincipalKind.Human "requesting"
        let service = principal PrincipalKind.Service "requesting"

        let claims =
            RequesterClaims.admit
                (Some "Author hint")
                (Some "username")
                (Some "hint@example.invalid")
                true

        let caller = core database.Fixture human |> Service.withClaims claims
        let! initial = Service.context caller () token
        unregistered claims initial
        let! serviceInitial = Service.context (core database.Fixture service) () token
        unregistered RequesterClaims.empty serviceInitial

        let! beforeRequest =
            Service.accessRequests
                owner
                {
                    AfterCursor = None
                    Limit = 10
                    Traversal = None
                }
                token

        Expect.isEmpty (read beforeRequest).Items "Reading status does not submit a request"
        let! humanRequest = Service.requestAccess caller () token
        let! serviceRequest = Service.requestAccess (core database.Fixture service) () token
        Expect.equal humanRequest (Outcome.Succeeded()) "A never-bound human can request access"
        Expect.equal serviceRequest (Outcome.Succeeded()) "A never-bound service can request access"
        let! pending = Service.context caller () token

        match pending with
        | Outcome.Succeeded {
                                Requester = RequesterState.AccessPending _
                            } -> ()
        | other -> failtestf "Expected pending access request: %A" other

        let! before =
            rows
                database
                "SELECT principal_kind,name,first_seen,last_seen FROM claimgrind.access_request ORDER BY principal_kind"

        Expect.equal
            before.Length
            2
            "Human and service requests with the same issuer/subject remain distinct"

        let! listed =
            Service.accessRequests
                owner
                {
                    AfterCursor = None
                    Limit = 10
                    Traversal = None
                }
                token

        let humanRequest =
            (read listed).Items |> List.find (fun item -> item.Principal = human)

        Expect.isTrue
            humanRequest.Claims.EmailVerified
            "Verified email is stored and returned to the owner"

        let! refreshed = Service.requestAccess (core database.Fixture human) () token
        Expect.equal refreshed (Outcome.Succeeded()) "Explicit refresh updates the current request"

        let! after =
            rows
                database
                "SELECT principal_kind,name,first_seen,last_seen FROM claimgrind.access_request ORDER BY principal_kind"

        Expect.isNone
            (DatabaseSession.optional<string> 1 after.Head)
            "Missing refreshed hints clear older hints"

        Expect.equal after.Head[2] before.Head[2] "Refresh preserves first-seen time"

        let! registered =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (database.Fixture.Store)
                        ((id database.Fixture 710))
                        (human)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (DomainInputs.ownerProfile))

                return! ApprovedService.executeSubmission (owner) submission (token)
            })

        match registered.Outcome with
        | ExecuteResult.Accepted _ -> ()
        | other -> failtestf "Registration failed: %A" other

        let! remaining = rows database "SELECT principal_kind FROM claimgrind.access_request"

        Expect.equal
            (remaining |> List.map (DatabaseSession.value<string> 0))
            [ "SERVICE" ]
            "Registration deletes exactly the matching kind-aware request"

        let! noRoles = Service.context (core database.Fixture human) () token

        match noRoles with
        | Outcome.Succeeded {
                                Requester = RequesterState.NoRoles value
                            } ->
            Expect.equal
                value.Self.PrincipalKind
                PrincipalKind.Human
                "Registered identity is retained"
        | other -> failtestf "Expected NO_ROLES: %A" other

        let! denied =
            Service.actors
                (core database.Fixture human)
                {
                    Role = None
                    Text = None
                    AfterCursor = None
                    Limit = 10
                }
                token

        Expect.equal
            denied
            (Outcome.Rejected(
                Refusal.Access(AccessRefusal.RequesterNotActive RequesterKind.NoRoles)
            ))
            "Own requester state does not disclose any other endpoint"

        let! _ = verified database
        return ()
    }

let private bounded (database: PostgresFixture.Database) =
    task {
        do!
            sql
                database
                "INSERT INTO claimgrind.access_request(principal_key,principal_kind,issuer,subject,first_seen,last_seen,mac) SELECT key,'HUMAN','https://issuer.example/','expired-'||n,clock_timestamp()-INTERVAL '31 days',clock_timestamp()-INTERVAL '31 days',decode(repeat('00',32),'hex') FROM unnest($1::text[]) WITH ORDINALITY AS seed(key,n)"
                [|
                    box (
                        Array.init 120 (fun index ->
                            humanPrincipalKey "https://issuer.example/" ($"expired-{index + 1}"))
                    )
                |]

        let! _ =
            Service.requestAccess
                (core database.Fixture (principal PrincipalKind.Human "fresh"))
                ()
                token

        let! aged =
            rows
                database
                "SELECT count(*) FROM claimgrind.access_request WHERE last_seen<clock_timestamp()-INTERVAL '30 days'"

        Expect.equal
            (DatabaseSession.value<int64> 0 aged.Head)
            120L
            "Refreshing a request does not run housekeeping"

        do! sql database "TRUNCATE claimgrind.access_request" [||]

        do!
            sql
                database
                "INSERT INTO claimgrind.access_request(principal_key,principal_kind,issuer,subject,first_seen,last_seen,mac) SELECT key,'HUMAN','https://issuer.example/','capacity-'||n,clock_timestamp()-INTERVAL '1 hour',clock_timestamp()-INTERVAL '1 hour',decode(repeat('00',32),'hex') FROM unnest($1::text[]) WITH ORDINALITY AS seed(key,n)"
                [|
                    box (
                        Array.init 1000 (fun index ->
                            humanPrincipalKey "https://issuer.example/" ($"capacity-{index + 1}"))
                    )
                |]

        let callers =
            [ 1..12 ]
            |> List.map (fun n ->
                Service.requestAccess
                    (core database.Fixture (principal PrincipalKind.Human ($"concurrent-{n}")))
                    ()
                    token)

        let! results = Task.WhenAll callers

        results
        |> Array.iter (fun result -> Expect.equal result (Outcome.Succeeded()) "Concurrent request")

        let! capped = rows database "SELECT count(*) FROM claimgrind.access_request"

        Expect.equal
            (DatabaseSession.value<int64> 0 capped.Head)
            1000L
            "Concurrent different principals cannot exceed the global request cap"
    }

let private lockRace (database: PostgresFixture.Database) =
    task {
        let! _ = bootstrap database.Fixture
        let target = principal PrincipalKind.Human "waiting-registration"

        let entered =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let release =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let original = database.Fixture.Store

        let held =
            { new IStore with
                member _.RecordDisclosure(event, token) = original.RecordDisclosure(event, token)

                member _.KeyAttachment attachment = original.KeyAttachment attachment
                member _.Context query = original.Context query
                member _.Read operation = original.Read operation

                member _.Write operation =
                    original.Write
                        { operation with
                            Work =
                                fun tx ->
                                    task {
                                        let! result = operation.Work tx
                                        entered.SetResult()
                                        do! release.Task
                                        return result
                                    }
                        }
            }

        let fixture = { database.Fixture with Store = held }

        let registering =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (database.Fixture.Store)
                        ((id database.Fixture 711))
                        (target)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (DomainInputs.ownerProfile))

                return!
                    ApprovedService.executeSubmission
                        ((core fixture fixture.Owner))
                        submission
                        (token)
            })

        do! entered.Task.WaitAsync(TimeSpan.FromSeconds 10.)
        let waiting = Service.requestAccess (core database.Fixture target) () token

        try
            let mutable blocked = false
            let deadline = DateTimeOffset.UtcNow.AddSeconds 5.

            use! observer = database.RuntimeSource.OpenConnectionAsync()

            while not blocked && DateTimeOffset.UtcNow < deadline do
                let! locks =
                    DatabaseSession.rows
                        observer
                        "SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock'"
                        [||]
                        token

                blocked <- DatabaseSession.value<int64> 0 locks.Head > 0L

                if not blocked then
                    do! Task.Delay 10

            Expect.isTrue blocked "The explicit request waits for the in-flight registration"
        finally
            release.TrySetResult() |> ignore

        let! accepted = registering

        match accepted.Outcome with
        | ExecuteResult.Accepted _ -> ()
        | other -> failtestf "Registration: %A" other

        let! context = waiting.WaitAsync(TimeSpan.FromSeconds 5.)

        Expect.equal
            context
            (Outcome.Rejected(Refusal.People PeopleRefusal.ActorAlreadyRegistered))
            "The post-lock request sees the committed registration"

        let! retained =
            rows
                database
                "SELECT count(*) FROM claimgrind.access_request WHERE subject='waiting-registration'"

        Expect.equal
            (DatabaseSession.value<int64> 0 retained.Head)
            0L
            "No stale snapshot can reinsert the deleted registration request"
    }

let private administration (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = bootstrap fixture
        let human = principal PrincipalKind.Human "admin-target"
        let service = principal PrincipalKind.Service "admin-target"
        let audit = principal PrincipalKind.Human "request-auditor"

        let! registered =
            (task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (database.Fixture.Store)
                        ((id database.Fixture 720))
                        (audit)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (DomainInputs.ownerProfile))

                return! ApprovedService.executeSubmission (owner) submission (token)
            })

        acceptedPeople registered

        let! granted =
            grant
                owner
                (id database.Fixture 721)
                audit
                {
                    Role = Role.Auditor
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople granted

        for target in [ human; service ] do
            let! _ = Service.requestAccess (core fixture target) () token
            ()

        do!
            sql
                database
                "INSERT INTO claimgrind.access_request(principal_key,principal_kind,issuer,subject,first_seen,last_seen,mac) VALUES ($1,'HUMAN','https://issuer.example/','expired-admin',clock_timestamp()-INTERVAL '31 days',clock_timestamp()-INTERVAL '31 days',decode(repeat('00',32),'hex'))"
                [| box (humanPrincipalKey "https://issuer.example/" "expired-admin") |]

        let! before = verified database

        let! first =
            Service.accessRequests
                owner
                {
                    AfterCursor = None
                    Limit = 1
                    Traversal = None
                }
                token

        let first = read first
        Expect.equal first.Items.Length 1 "Owner page uses the requested limit"

        let cursor =
            first.NextCursor
            |> Option.defaultWith (fun () -> failtest "Two live requests need a continuation")

        let! second =
            Service.accessRequests
                owner
                {
                    AfterCursor = Some cursor
                    Limit = 1
                    Traversal = None
                }
                token

        let second = read second
        Expect.equal second.Items.Length 1 "Cursor reaches the second identity"

        Expect.equal
            (first.Items @ second.Items |> List.map _.Principal |> Set.ofList)
            (set[human
                 service])
            "Kind-aware cursor traversal hides expired requests and visits both identities"

        Expect.isTrue
            (first.Items.Head.LastSeen >= second.Items.Head.LastSeen)
            "Requests are newest first"

        Expect.isNone second.NextCursor "The live traversal ends"

        let! foreign =
            Service.accessRequests
                (Service.create
                    ignore
                    BuildIdentity.current.Version
                    (id database.Fixture 999)
                    fixture.Store
                    fixture.Calendar
                    fixture.Owner)
                {
                    AfterCursor = Some cursor
                    Limit = 1
                    Traversal = None
                }
                token

        Expect.equal
            foreign
            (Outcome.Rejected Refusal.InvalidCursor)
            "Cursor binds the installation"

        for target, refusal in
            [
                audit, AccessRefusal.NotAuthorized Capability.ManageAccess
                human, AccessRefusal.RequesterNotActive RequesterKind.AccessPending
                principal PrincipalKind.Human "unknown-manager",
                AccessRefusal.RequesterNotActive RequesterKind.NotRegistered
            ] do
            let actor = core fixture target

            let! denied =
                Service.accessRequests
                    actor
                    {
                        AfterCursor = Some "malformed"
                        Limit = 0
                        Traversal = None
                    }
                    token

            Expect.equal
                denied
                (Outcome.Rejected(Refusal.Access refusal))
                "Only MANAGE_ACCESS may inspect requests, including diagnostics"

            let! denied = Service.dismissAccessRequest actor (PrincipalKey.toInput human) token

            Expect.equal
                denied
                (Outcome.Rejected(Refusal.Access refusal))
                "READ_ACCESS and an authenticated identity do not permit dismissal"

        let! dismissed =
            Service.dismissAccessRequest owner (PrincipalKey.toInput human) token

        Expect.equal dismissed (Outcome.Succeeded()) "Owner dismisses one key"

        let! listed =
            Service.accessRequests
                owner
                {
                    AfterCursor = None
                    Limit = 50
                    Traversal = None
                }
                token

        Expect.equal
            ((read listed).Items |> List.map _.Principal)
            [ service ]
            "Dismiss does not remove the other principal kind"

        let! replay = Service.dismissAccessRequest owner (PrincipalKey.toInput human) token
        Expect.equal replay (Outcome.Succeeded()) "Repeated dismissal is harmless"
        let! after = verified database
        Expect.equal after before "Request listing and dismissal never append a ledger entry"
        let! _ = Service.requestAccess (core fixture human) () token

        let! revisited =
            Service.accessRequests
                owner
                {
                    AfterCursor = None
                    Limit = 50
                    Traversal = None
                }
                token

        Expect.equal
            (read revisited).Items.Length
            2
            "A dismissed caller may request access on a later visit"
    }

let private mutableContinuation (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = bootstrap fixture
        let make = principal PrincipalKind.Human
        let newest, middle, oldest = make "audit-a", make "audit-b", make "audit-c"

        for caller in [ newest; middle; oldest ] do
            let! _ = Service.requestAccess (core fixture caller) () token
            ()

        do!
            sql
                database
                "UPDATE claimgrind.access_request SET first_seen=clock_timestamp()-INTERVAL '1 day',last_seen=clock_timestamp()-CASE subject WHEN 'audit-a' THEN INTERVAL '1 hour' WHEN 'audit-b' THEN INTERVAL '2 hours' ELSE INTERVAL '3 hours' END"
                [||]

        do! resealed database

        let! first =
            Service.accessRequests
                owner
                {
                    AfterCursor = None
                    Limit = 1
                    Traversal = None
                }
                token

        let first = read first
        Expect.equal (first.Items |> List.map _.Principal) [ newest ] "Fixture starts at A"
        let! _ = Service.requestAccess (core fixture middle) () token

        let! continued =
            Service.accessRequests
                owner
                {
                    AfterCursor = first.NextCursor
                    Limit = 3
                    Traversal = None
                }
                token

        let! fresh =
            Service.accessRequests
                owner
                {
                    AfterCursor = None
                    Limit = 3
                    Traversal = None
                }
                token

        Expect.equal
            continued
            (Outcome.Rejected Refusal.TraversalChanged)
            "A normal refresh changes the authorized traversal"

        Expect.equal
            ((read fresh).Items |> List.map _.Principal)
            [ middle; newest; oldest ]
            "Fresh access-requests page has B, A and C"
    }

let private keptPosition (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = bootstrap fixture
        let make = principal PrincipalKind.Human
        let newest, middle, oldest = make "audit-a", make "audit-b", make "audit-c"

        for caller in [ oldest; middle; newest ] do
            let! _ = Service.requestAccess (core fixture caller) () token
            ()

        let list traversal after limit =
            Service.accessRequests
                owner
                {
                    AfterCursor = after
                    Limit = limit
                    Traversal = traversal
                }
                token

        let keep = list (Some ListTraversal.KeepPosition)

        let shown (page: AccessRequestPage) =
            page.Items |> List.map _.Principal, page.ListChanged

        let! first = keep None 1
        let first = read first
        Expect.equal (shown first) ([ newest ], false) "The latest request comes first"
        let! unchanged = keep first.NextCursor 5
        Expect.equal (shown (read unchanged)) ([ middle; oldest ], false) "The next page"

        let! _ = Service.requestAccess (core fixture middle) () token
        let! moved = keep first.NextCursor 5

        Expect.equal
            (shown (read moved))
            ([ oldest ], true)
            "The page keeps its place, and says that a request moved to the front"

        let! _ = Service.dismissAccessRequest owner (PrincipalKey.toInput newest) token
        let! gone = keep first.NextCursor 5

        Expect.equal
            (shown (read gone))
            ([ oldest ], true)
            "The page goes on after the place of a request that is gone"

        let! crossed = list None first.NextCursor 5

        Expect.equal
            crossed
            (Outcome.Rejected Refusal.InvalidCursor)
            "The default takes no cursor that keeps its position"

        let nextDay =
            { owner with
                Calendar =
                    { new IBusinessCalendar with
                        member _.TimeZoneId = owner.Calendar.TimeZoneId
                        member _.CivilTime = owner.Calendar.CivilTime

                        member _.DateAt instant =
                            (owner.Calendar.DateAt instant).AddDays 1
                    }
            }

        let! strict = list None None 1

        for traversal, cursor in
            [
                Some ListTraversal.KeepPosition, first.NextCursor
                None, (read strict).NextCursor
            ] do
            let! ended =
                Service.accessRequests
                    nextDay
                    {
                        AfterCursor = cursor
                        Limit = 5
                        Traversal = traversal
                    }
                    token

            Expect.equal
                ended
                (Outcome.Rejected Refusal.TraversalChanged)
                "A cursor ends with its business date, as for cases and reminders"
    }

let private utcExpiry (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = bootstrap fixture
        let oldest = principal PrincipalKind.Human "dst-oldest"
        let newest = principal PrincipalKind.Human "dst-newest"
        let seen = DateTimeOffset(2026, 2, 6, 7, 30, 0, TimeSpan.Zero)
        let equality = DateTimeOffset(2026, 3, 8, 7, 30, 0, TimeSpan.Zero)

        for caller in [ oldest; newest ] do
            let! _ = Service.requestAccess (core fixture caller) () token
            ()

        do!
            sql
                database
                "UPDATE claimgrind.access_request SET first_seen=$1,last_seen=CASE subject WHEN 'dst-oldest' THEN $1 ELSE $2 END"
                [| box seen; box (seen.AddDays 1.) |]

        do! resealed database

        let at instant =
            Service.mapStore
                (fun original ->
                    { new IStore with
                        member _.KeyAttachment attachment = original.KeyAttachment attachment
                        member _.Context request = original.Context request
                        member _.Write request = original.Write request
                        member _.RecordDisclosure(event, ct) = original.RecordDisclosure(event, ct)

                        member _.Read request =
                            original.Read
                                { request with
                                    Work =
                                        fun tx ->
                                            task {
                                                let! _ =
                                                    DatabaseSession.execute
                                                        tx.Connection
                                                        "SET LOCAL TIME ZONE 'America/New_York'"
                                                        [||]
                                                        tx.CancellationToken

                                                tx.ObservedAt <- instant
                                                return! request.Work tx
                                            }
                                }
                    })
                owner

        let! first =
            Service.accessRequests
                (at (equality.AddTicks(-10L)))
                {
                    AfterCursor = None
                    Limit = 1
                    Traversal = None
                }
                token

        let page = read first

        Expect.equal
            (page.Items |> List.map _.Principal)
            [ newest ]
            "The first page is ordered newest first"

        Expect.isSome page.NextCursor "Both identities are visible immediately before expiry"

        let next =
            {
                AfterCursor = page.NextCursor
                Limit = 1
                Traversal = None
            }

        let! exact = Service.accessRequests (at equality) next token

        Expect.equal
            ((read exact).Items |> List.map _.Principal)
            [ oldest ]
            "Exact UTC equality is still visible across spring forward"

        let! after = Service.accessRequests (at (equality.AddTicks(10L))) next token

        Expect.equal
            after
            (Outcome.Rejected Refusal.TraversalChanged)
            "Expiry changes membership without a database write"
    }

/// A request the writer did not record, or one rewritten in storage, is neither listed to the
/// owner nor reported to its requester as pending; a refresh replaces it with a verified row.
let private unverifiedRequests (database: PostgresFixture.Database) =
    task {
        let! owner = bootstrap database.Fixture
        let genuine = principal PrincipalKind.Human "genuine"
        let planted = principal PrincipalKind.Human "planted"
        let claims = RequesterClaims.admit (Some "Genuine hint") None None false
        let caller = core database.Fixture genuine |> Service.withClaims claims
        let! requested = Service.requestAccess caller () token
        Expect.equal requested (Outcome.Succeeded()) "A never-bound human can request access"

        use! runtime = database.RuntimeSource.OpenConnectionAsync()

        let! _ =
            DatabaseSession.execute
                runtime
                "INSERT INTO claimgrind.access_request(principal_key,principal_kind,issuer,subject,first_seen,last_seen,name,mac) VALUES ($1,'HUMAN','https://issuer.example/','planted',clock_timestamp(),clock_timestamp(),'Chief Executive',decode(repeat('00',32),'hex'))"
                [| box (PrincipalKey.naturalKey planted) |]
                token

        let listedPrincipals () =
            task {
                let! listed =
                    Service.accessRequests
                        owner
                        {
                            AfterCursor = None
                            Limit = 10
                            Traversal = None
                        }
                        token

                return (read listed).Items |> List.map _.Principal
            }

        let observed = Collections.Concurrent.ConcurrentQueue<SecurityObservation>()
        use _events = Runtime.subscribeSecurityEvents observed.Enqueue
        let! listed = listedPrincipals ()
        Expect.equal listed [ genuine ] "A planted request is not listed"

        Expect.exists
            observed
            (fun value -> value.Event = SecurityEvent.AccessRequestUnverified && value.Count = 1)
            "The omission is reported as a security event"

        let! plantedState = Service.context (core database.Fixture planted) () token
        unregistered RequesterClaims.empty plantedState

        let! _ =
            DatabaseSession.execute
                runtime
                "UPDATE claimgrind.access_request SET name='Chief Executive' WHERE subject='genuine'"
                [||]
                token

        let! rewritten = listedPrincipals ()
        Expect.isEmpty rewritten "A rewritten request is not listed"
        let! refreshed = Service.requestAccess caller () token
        Expect.equal refreshed (Outcome.Succeeded()) "The requester can refresh"
        let! restored = listedPrincipals ()
        Expect.equal restored [ genuine ] "A refresh records a verified row again"

        let! names =
            rows database "SELECT name FROM claimgrind.access_request WHERE subject='genuine'"

        Expect.equal
            (DatabaseSession.value<string> 0 names.Head)
            "Genuine hint"
            "The refresh keeps only verified values"
    }

/// Residual, recorded in SECURITY.md: the MAC proves a row was recorded by the writer, not that
/// it is current. The runtime login can put back a dismissed request verbatim while it is unexpired.
let private replayedRequest (database: PostgresFixture.Database) =
    task {
        let! owner = bootstrap database.Fixture
        let human = principal PrincipalKind.Human "replayed"
        let! requested = Service.requestAccess (core database.Fixture human) () token
        Expect.equal requested (Outcome.Succeeded()) "A never-bound human can request access"

        let columns =
            "principal_key,principal_kind,issuer,subject,first_seen,last_seen,name,preferred_username,email,email_verified,mac"

        let! kept = rows database $"SELECT {columns} FROM claimgrind.access_request"

        let! dismissed =
            Service.dismissAccessRequest owner (PrincipalKey.toInput human) token

        Expect.equal dismissed (Outcome.Succeeded()) "The owner dismisses the request"
        use! runtime = database.RuntimeSource.OpenConnectionAsync()

        let! _ =
            DatabaseSession.execute
                runtime
                $"INSERT INTO claimgrind.access_request({columns}) VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)"
                kept.Head
                token

        let! listed =
            Service.accessRequests
                owner
                {
                    AfterCursor = None
                    Limit = 10
                    Traversal = None
                }
                token

        Expect.equal
            ((read listed).Items |> List.map _.Principal)
            [ human ]
            "A verbatim replay within the expiry window is listed again"
    }

[<Tests>]
let tests =
    testList
        "requester context cache"
        [
            testCaseAsync
                "access-request continuation preserves UTC equality across a non-UTC DST transition"
                (run utcExpiry)
            testCaseAsync
                "access-request continuation requires restart after a requester refresh"
                (run mutableContinuation)
            testCaseAsync
                "an access request page keeps its place and says that the list changed"
                (run keptPosition)
            testCaseAsync
                "owner-only paging and dismissal retain privacy and no ledger effects"
                (run administration)
            testCaseAsync
                "own states refresh hints and preserve kind-aware identities"
                (run lifecycle)
            testCaseAsync "expiry is bounded and concurrent capacity stays capped" (run bounded)
            testCaseAsync
                "a planted or rewritten request is neither listed nor pending"
                (run unverifiedRequests)
            testCaseAsync
                "a dismissed request replayed verbatim is listed again (residual)"
                (run replayedRequest)
            testCaseAsync
                "people snapshot follows principal lock after registration commits"
                (run lockRace)
        ]
