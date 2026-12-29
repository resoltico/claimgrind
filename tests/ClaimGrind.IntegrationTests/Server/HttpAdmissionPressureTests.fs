module ClaimGrind.IntegrationTests.HttpAdmissionPressureTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Npgsql
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Wire
open ClaimGrind.Json
open ClaimGrind.Presentation
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.TestSupport.TestServerFixture
open ClaimGrind.Server

type private SlowBody() =
    inherit HttpContent()

    let entered =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    do base.Headers.ContentType <- MediaTypeHeaderValue "application/json"
    member _.Entered = entered.Task
    member _.Release() = release.TrySetResult() |> ignore

    override _.TryComputeLength(length) =
        length <- 2L
        true

    override _.SerializeToStreamAsync(stream, _) =
        task {
            do! stream.WriteAsync(ReadOnlyMemory(Encoding.UTF8.GetBytes "{")).AsTask()
            entered.TrySetResult() |> ignore
            do! release.Task
            do! stream.WriteAsync(ReadOnlyMemory(Encoding.UTF8.GetBytes "}")).AsTask()
        }
        :> Task

type private StoreProbe(storage: IStore) =
    let tokens = ConcurrentBag<CancellationToken>()
    let mutable ignoreCancellation = false
    let mutable contextRelease: Task option = None
    let mutable holdWrite = None

    member _.HoldNextWrite entered release = holdWrite <- Some(entered, release)

    member _.ContextRelease
        with set value = contextRelease <- value

    member _.IgnoreCancellation
        with set value = ignoreCancellation <- value

    member _.ObservedReads = tokens.Count
    member _.CancelledReads = tokens |> Seq.filter _.IsCancellationRequested |> Seq.length

    interface IStore with
        member _.KeyAttachment attachment = storage.KeyAttachment attachment

        member _.RecordDisclosure(event, token) = storage.RecordDisclosure(event, token)

        member _.Context query =
            task {
                match contextRelease with
                | Some waiting -> do! waiting
                | None -> ()

                if ignoreCancellation then
                    tokens.Add query.CancellationToken

                    return!
                        storage.Context
                            { query with
                                CancellationToken = CancellationToken.None
                            }
                else
                    return! storage.Context query
            }

        member _.Read operation =
            if ignoreCancellation then
                tokens.Add operation.CancellationToken

                storage.Read
                    { operation with
                        CancellationToken = CancellationToken.None
                    }
            else
                storage.Read operation

        member _.Write operation =
            task {
                match holdWrite with
                | Some((entered: TaskCompletionSource), (release: Task)) ->
                    holdWrite <- None
                    entered.SetResult()
                    do! release
                | None -> ()

                return! storage.Write operation
            }

type private Cookie =
    {
        Value: string
        Token: string
        /// The client address the request arrives from, when not the test server's own.
        Address: string
    }

/// Sets a request's client address from X-Synthetic-Client-Address, ahead of the host's pipeline,
/// so requests can arrive from distinct clients as they would through the front.
type private SyntheticClientAddress() =
    interface Microsoft.AspNetCore.Hosting.IStartupFilter with
        member _.Configure(next) =
            Action<Microsoft.AspNetCore.Builder.IApplicationBuilder>(fun application ->
                application.Use(fun (inner: Microsoft.AspNetCore.Http.RequestDelegate) ->
                    Microsoft.AspNetCore.Http.RequestDelegate(fun context ->
                        match string context.Request.Headers["X-Synthetic-Client-Address"] with
                        | "" -> ()
                        | address ->
                            context.Connection.RemoteIpAddress <- IPAddress.Parse address

                        inner.Invoke context))
                |> ignore

                next.Invoke application)

let private cookies (response: HttpResponseMessage) =
    match response.Headers.TryGetValues "Set-Cookie" with
    | true, values ->
        (nonNull values)
        |> Seq.map (fun value -> value.Split(';')[0])
        |> String.concat "; "
    | _ -> ""

/// Signs in from a client address, or from the test server's own when address is empty.
let private loginFrom (host: Host) (subject: string) (address: string) =
    task {
        use signIn =
            new HttpRequestMessage(
                HttpMethod.Post,
                "/__test/login?subject=" + Uri.EscapeDataString subject,
                Content = new ByteArrayContent(Array.empty)
            )

        if address <> "" then
            signIn.Headers.Add("X-Synthetic-Client-Address", address)

        use! response = host.Client.SendAsync signIn

        Expect.equal (int response.StatusCode) 200 "Independent synthetic cookie login"
        let initial = cookies response
        use request = new HttpRequestMessage(HttpMethod.Get, "/api/session")
        request.Headers.Add("Cookie", initial)
        request.Headers.Add("X-Synthetic-Caller", Guid.NewGuid().ToString("D"))
        request.Headers.Add("ClaimGrind-Contract", ContractIdentity.value)

        if address <> "" then
            request.Headers.Add("X-Synthetic-Client-Address", address)

        use! bootstrap = host.Client.SendAsync request
        Expect.equal (int bootstrap.StatusCode) 200 "Independent antiforgery bootstrap"
        let! body = bootstrap.Content.ReadAsByteArrayAsync()
        use parsed = JsonDocument.Parse body

        return
            {
                Value = initial + "; " + cookies bootstrap
                Address = address
                Token =
                    parsed.RootElement
                        .GetProperty("outcome")
                        .GetProperty("data")
                        .GetProperty("antiforgeryToken")
                        .GetString()
                    |> nonNull
            }
    }

let private login host subject = loginFrom host subject ""

/// Sends a request and returns its status, the Retry-After it advises and its body.
let private sendAdvised
    (host: Host)
    (cookie: Cookie)
    (installation: Guid)
    (endpoint: string)
    (body: HttpContent)
    (cancellation: CancellationToken)
    : Task<int * TimeSpan option * byte array> =
    task {
        use request = new HttpRequestMessage(HttpMethod.Post, "/api/" + endpoint)
        request.Headers.Add("Cookie", cookie.Value)
        request.Headers.Add("X-Synthetic-Caller", Guid.NewGuid().ToString("D"))
        request.Headers.Add("ClaimGrind-Contract", ContractIdentity.value)
        request.Headers.Add("ClaimGrind-Installation", string installation)
        request.Headers.Add("Origin", origin.AbsoluteUri.TrimEnd('/'))
        request.Headers.Add("X-ClaimGrind-Antiforgery", cookie.Token)

        if cookie.Address <> "" then
            request.Headers.Add("X-Synthetic-Client-Address", cookie.Address)

        request.Content <- body
        use! response = host.Client.SendAsync(request, cancellation)
        let! bytes = response.Content.ReadAsByteArrayAsync()

        let advised =
            Option.ofObj response.Headers.RetryAfter
            |> Option.bind (_.Delta >> Option.ofNullable)

        return int response.StatusCode, advised, bytes
    }

let private send host cookie installation endpoint body cancellation =
    task {
        let! status, _, bytes =
            sendAdvised host cookie installation endpoint body cancellation

        return status, bytes
    }

let private json text =
    let body = new ByteArrayContent(Encoding.UTF8.GetBytes(text: string))
    body.Headers.ContentType <- MediaTypeHeaderValue "application/json"
    body :> HttpContent

let private awaitCondition message predicate =
    task {
        let watch = Stopwatch.StartNew()

        while not (predicate ()) && watch.Elapsed < TimeSpan.FromSeconds 5. do
            do! Task.Delay 10

        Expect.isTrue (predicate ()) message
    }

/// Opens the pressure fixture: an owner and a case handler signed in to one in-process host over
/// PostgreSQL, and one case to write to.
let private withPressureHost body =
    task {
        let owner =
            PrincipalKey.human oidc.Issuer.AbsoluteUri "synthetic-human"
            |> Result.defaultWith (string >> failtest)

        let! database = PostgresFixture.createForPool owner 16

        try
            let fixture = database.Fixture
            let! actor = caseWorker fixture

            let other =
                PrincipalKey.human oidc.Issuer.AbsoluteUri "normal-reader"
                |> Result.defaultWith (string >> failtest)

            let! registered =
                (task {
                    let! submission =
                        ClaimGrind.TestSupport.StoreFixtures.personSubmission
                            (database.Fixture.Store)
                            ((id database.Fixture 10))
                            (other)
                            (None)
                            "people.register"
                            (ClaimGrind.TestSupport.Submissions.profile (
                                ClaimGrind.TestSupport.DomainInputs.actorProfile
                            ))

                    return!
                        ApprovedService.executeSubmission
                            (actor)
                            submission
                            (CancellationToken.None)
                })

            acceptedPeople registered

            let! granted =
                grant
                    actor
                    (id database.Fixture 11)
                    other
                    {
                        Role = Role.CaseHandler
                        Scope = GrantTarget.Installation
                    }
                    true

            acceptedPeople granted

            let! opened =
                ApprovedService.executeSubmission
                    actor
                    (((request
                        (database.Fixture)
                        (50)
                        ("PRESSURE-CASE")
                        (0L)
                        "case.open"
                        (ClaimGrind.TestSupport.Submissions.fields (
                            RegistrationInput.values (registration)
                        )))))
                    CancellationToken.None

            accepted opened |> ignore
            let probe = StoreProbe(fixture.Store)
            let! ownerCredential = protectedBrowserCredential database owner
            let! otherCredential = protectedBrowserCredential database other

            let browserCredentialFor subject =
                match subject with
                | "synthetic-human" -> ownerCredential
                | "normal-reader" -> otherCredential
                | _ -> BrowserCredential.StatusOnly

            use host =
                new Host(
                    true,
                    forActor =
                        (fun principal ->
                            Service.create
                                ignore
                                "synthetic"
                                fixture.InstallationId
                                probe
                                fixture.Calendar
                                principal),
                    installationId = fixture.InstallationId,
                    browserCredentialFor = browserCredentialFor,
                    serviceSetup =
                        (fun services ->
                            services.AddTransient<
                                Microsoft.AspNetCore.Hosting.IStartupFilter,
                                SyntheticClientAddress
                             >()
                            |> ignore)
                )

            let! noisy = login host "synthetic-human"
            let! normal = login host "normal-reader"
            do! body database fixture probe host noisy normal
        finally
            database.Fixture.Dispose()
    }

let private qualify () =
    withPressureHost (fun database fixture probe host noisy normal ->
        task {
            let admission = host.Services.GetRequiredService<PrincipalAdmission>()
            use firstBody = new SlowBody()
            use secondBody = new SlowBody()

            let first =
                send host noisy fixture.InstallationId "context" firstBody CancellationToken.None

            let second =
                send host noisy fixture.InstallationId "context" secondBody CancellationToken.None


            try
                do!
                    Task
                        .WhenAll(firstBody.Entered, secondBody.Entered)
                        .WaitAsync(TimeSpan.FromSeconds 5.)

                Expect.equal admission.ActiveReads 0L "Incomplete bodies do not hold provider work"

                Expect.equal
                    admission.ActivePartitions
                    0
                    "Incomplete bodies do not retain provider partitions"

                let! samePrincipal, _ =
                    send
                        host
                        noisy
                        fixture.InstallationId
                        "context"
                        (json "{}")
                        CancellationToken.None

                Expect.equal
                    samePrincipal
                    200
                    "A complete request by the same principal still reaches storage"

                let! lookupStatus, lookupBytes =
                    send
                        host
                        noisy
                        fixture.InstallationId
                        "operation.get"
                        (json (
                            JsonSerializer.Serialize
                                {|
                                    operationId = OperationIds.fresh ()
                                |}
                        ))
                        CancellationToken.None

                Expect.equal lookupStatus 200 "Incomplete input does not hold lookup's read budget"
                use lookup = JsonDocument.Parse lookupBytes

                Expect.equal
                    (lookup.RootElement.GetProperty("outcome").GetProperty("kind").GetString())
                    "PENDING"
                    "The lookup retains its independently observed settlement"

                let! readStatus, readBytes =
                    send
                        host
                        normal
                        fixture.InstallationId
                        "case.list"
                        (json "{\"limit\":1}")
                        CancellationToken.None

                Expect.equal readStatus 200 "Another principal still reaches ordinary reads"
                use listing = JsonDocument.Parse readBytes

                Expect.equal
                    (listing.RootElement
                        .GetProperty("outcome")
                        .GetProperty("data")
                        .GetProperty("items")
                        .GetArrayLength())
                    1
                    "The normal reader observes the independently created PostgreSQL case"
            finally
                firstBody.Release()
                secondBody.Release()

            let! completed = Task.WhenAll(first, second)

            Expect.isTrue
                (completed |> Array.forall (fst >> (=) 200))
                "Admitted slow-body reads finish after their actual input completes"

            do!
                awaitCondition "Completed HTTP work releases every principal partition" (fun () ->
                    admission.ActivePartitions = 0)

            probe.IgnoreCancellation <- true
            use! locker = database.OwnerSource.OpenConnectionAsync()
            use! observer = database.OwnerSource.OpenConnectionAsync()
            use! transaction = locker.BeginTransactionAsync()

            use block =
                new NpgsqlCommand(
                    "LOCK TABLE claimgrind.cases IN ACCESS EXCLUSIVE MODE",
                    locker,
                    transaction
                )

            let! _ = block.ExecuteNonQueryAsync()
            use cancellation = new CancellationTokenSource()

            let heldFirst =
                send
                    host
                    noisy
                    fixture.InstallationId
                    "case.list"
                    (json "{\"limit\":1}")
                    cancellation.Token

            let heldSecond =
                send
                    host
                    noisy
                    fixture.InstallationId
                    "case.list"
                    (json "{\"limit\":1}")
                    cancellation.Token

            let watch = Stopwatch.StartNew()
            let mutable waiting = 0L

            while waiting < 2L && watch.Elapsed < TimeSpan.FromSeconds 5. do
                use command =
                    new NpgsqlCommand(
                        "SELECT count(*) FROM pg_locks l JOIN pg_stat_activity a ON a.pid=l.pid WHERE l.relation='claimgrind.cases'::regclass AND NOT l.granted AND a.usename='claimgrind_runtime'",
                        observer
                    )

                let! value = command.ExecuteScalarAsync()
                waiting <- unbox<int64> value

                if waiting < 2L then
                    do! Task.Delay 10

            Expect.equal
                waiting
                2L
                "Both actual PostgreSQL readers are independently observed waiting for the owned relation lock"

            cancellation.Cancel()

            do!
                awaitCondition
                    "Cancellation reaches the deliberately uncooperative provider boundary"
                    (fun () -> probe.CancelledReads = 2)

            Expect.equal
                admission.ActiveReads
                2L
                "Client cancellation cannot reuse capacity before actual provider cleanup"

            let busy =
                send host noisy fixture.InstallationId "context" (json "{}") CancellationToken.None

            do!
                awaitCondition "New work queues behind canceled but unfinished reads" (fun () ->
                    admission.QueuedReads = 1L)

            Expect.isFalse busy.IsCompleted "No capacity is reused before actual provider cleanup"
            do! transaction.CommitAsync()
            let! busyStatus, _ = busy
            Expect.equal busyStatus 200 "Queued work runs only after the blocked readers finish"

            for pending in [ heldFirst; heldSecond ] do
                try
                    let! _ = pending in ()
                with :? OperationCanceledException ->
                    ()

            do!
                awaitCondition
                    "Provider completion finally releases capacity and partition state"
                    (fun () -> admission.ActiveReads = 0L && admission.ActivePartitions = 0)

            let holders = ResizeArray<NpgsqlConnection>()
            let beforeReads = probe.ObservedReads
            let beforeCancelled = probe.CancelledReads
            use poolCancellation = new CancellationTokenSource()
            let mutable pooled: Task<int * byte array> list = []
            let mutable passivePool: Task<int * byte array> option = None
            let mutable excessPool: Task<int * byte array> option = None
            let mutable physicalConnections = 0L

            try
                for _ in 1..16 do
                    let! connection = database.RuntimeSource.OpenConnectionAsync()
                    holders.Add connection

                Expect.isTrue
                    (holders
                     |> Seq.forall (fun connection ->
                         connection.State = System.Data.ConnectionState.Open))
                    "Every configured runtime-pool connection is genuinely held"

                use connections =
                    new NpgsqlCommand(
                        "SELECT count(*) FROM pg_stat_activity WHERE usename='claimgrind_runtime'",
                        observer
                    )

                let! count = connections.ExecuteScalarAsync()
                physicalConnections <- unbox<int64> count

                Expect.equal
                    physicalConnections
                    16L
                    "Independent PostgreSQL state confirms the actual pool boundary"

                pooled <-
                    [
                        send
                            host
                            noisy
                            fixture.InstallationId
                            "case.list"
                            (json "{\"limit\":1}")
                            poolCancellation.Token
                        send
                            host
                            noisy
                            fixture.InstallationId
                            "case.list"
                            (json "{\"limit\":1}")
                            poolCancellation.Token
                    ]

                do!
                    awaitCondition
                        "Both noisy pool waiters have passed authentication and reached storage"
                        (fun () -> probe.ObservedReads = beforeReads + 2)

                let passive =
                    send
                        host
                        normal
                        fixture.InstallationId
                        "operation.get"
                        (json (
                            JsonSerializer.Serialize
                                {|
                                    operationId = OperationIds.fresh ()
                                |}
                        ))
                        CancellationToken.None

                passivePool <- Some passive

                do!
                    awaitCondition
                        "Readers and lookup reach the actual exhausted provider pool"
                        (fun () -> probe.ObservedReads = beforeReads + 3)

                Expect.isFalse
                    passive.IsCompleted
                    "Reserved admission does not fabricate an outcome when every physical connection is held"

                poolCancellation.Cancel()

                do!
                    awaitCondition
                        "Pool-wait cancellation reaches both deliberately uncooperative provider calls"
                        (fun () -> probe.CancelledReads = beforeCancelled + 2)

                Expect.equal
                    admission.ActiveReads
                    3L
                    "Both pool waiters and lookup retain their ordinary read permits"

                let excess =
                    send
                        host
                        noisy
                        fixture.InstallationId
                        "context"
                        (json "{}")
                        CancellationToken.None

                excessPool <- Some excess

                do!
                    awaitCondition
                        "New work queues until the canceled pool waiters finish"
                        (fun () -> admission.QueuedReads = 1L)

                Expect.isFalse
                    excess.IsCompleted
                    "Cancellation cannot dispatch another read before provider cleanup"
            finally
                for connection in holders do
                    connection.Dispose()

            for pending in pooled do
                try
                    let! _ = pending in ()
                with :? OperationCanceledException ->
                    ()

            let! excessStatus, _ = excessPool.Value
            Expect.equal excessStatus 200 "Queued context resumes after actual pool cleanup"

            let! poolStatus, poolBytes = passivePool.Value

            Expect.equal
                poolStatus
                200
                "Recovery completes truthfully after the physical pool is released"

            use recovered = JsonDocument.Parse poolBytes

            Expect.equal
                (recovered.RootElement.GetProperty("outcome").GetProperty("kind").GetString())
                "PENDING"
                "Pool pressure has created no final promise"

            do!
                awaitCondition
                    "All pool waiters release their partition and workload ownership"
                    (fun () -> admission.ActiveReads = 0L && admission.ActivePartitions = 0)

            let release =
                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let principalRequests = ResizeArray<Task<int * byte array>>()
            probe.ContextRelease <- Some release.Task

            try
                for index in 0..3 do
                    let! cookie = login host ("bounded-holder-" + string index)

                    principalRequests.Add(
                        send
                            host
                            cookie
                            fixture.InstallationId
                            "context"
                            (json "{}")
                            CancellationToken.None
                    )

                    do!
                        awaitCondition
                            "The next distinct principal has acquired workload capacity"
                            (fun () -> admission.ActiveReads = int64 (index + 1))

                Expect.equal
                    admission.ActiveReads
                    4L
                    "Four distinct authenticated identities reach the process read bound"

                Expect.equal
                    admission.ActivePartitions
                    4
                    "Only admitted provider holders remain resident"

                let! cookie = login host "queued-process-reader"

                let queued =
                    send
                        host
                        cookie
                        fixture.InstallationId
                        "context"
                        (json "{}")
                        CancellationToken.None

                let lookup =
                    send
                        host
                        normal
                        fixture.InstallationId
                        "operation.get"
                        (json (
                            JsonSerializer.Serialize
                                {|
                                    operationId = OperationIds.fresh ()
                                |}
                        ))
                        CancellationToken.None

                do!
                    awaitCondition "Distinct principals queue at the process read gate" (fun () ->
                        admission.ActivePartitions = 6)

                Expect.equal
                    admission.ActiveReads
                    4L
                    "Queued reads retain the process permit bound"

                Expect.isFalse queued.IsCompleted "The extra reader still waits for a permit"
                Expect.isFalse lookup.IsCompleted "Lookup cannot bypass the process read queue"
                release.TrySetResult() |> ignore

                let! queuedStatus, _ = queued
                let! lookupStatus, _ = lookup
                Expect.equal queuedStatus 200 "An ordinary queued read runs after promotion"
                Expect.equal lookupStatus 200 "Lookup runs after promotion"
            finally
                probe.ContextRelease <- None
                release.TrySetResult() |> ignore

            let! principalResults = Task.WhenAll(principalRequests)

            Expect.isTrue
                (principalResults |> Array.forall (fst >> (=) 200))
                "Admitted synthetic identities reach the independent actor-policy boundary after release"

            do!
                awaitCondition
                    "Principal churn and actual HTTP cleanup leave no retained identities"
                    (fun () -> admission.ActivePartitions = 0)

            let entered =
                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let release =
                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            probe.HoldNextWrite entered release.Task

            let write cookie number =
                let submission =
                    Submissions.create
                        "note.add"
                        (id fixture number)
                        (Binding.NoteNew(caseTarget fixture "PRESSURE-CASE"))
                        (Map.ofList
                            [
                                TaskInputId.Target InputTarget.NoteText,
                                SubmissionValue.Text $"Writer {number}"
                            ])

                let source = Codec.encode OperationSubmissionCodecs.submission submission

                send
                    host
                    cookie
                    fixture.InstallationId
                    "operation.execute"
                    (json (Encoding.UTF8.GetString source))
                    CancellationToken.None

            let verifyAccepted (status, bytes: byte array) =
                Expect.equal status 200 "An admitted write returns an HTTP outcome"
                use parsed = JsonDocument.Parse bytes

                Expect.equal
                    (parsed.RootElement.GetProperty("outcome").GetProperty("kind").GetString())
                    "ACCEPTED"
                    "Each concurrent note is recorded"

            let first = write noisy 51

            try
                do! entered.Task.WaitAsync(TimeSpan.FromSeconds 2.)
                let second = write noisy 52
                let! other = write normal 53
                verifyAccepted other

                Expect.isFalse
                    second.IsCompleted
                    "The same principal waits behind its first writer"

                release.TrySetResult() |> ignore
                let! samePrincipal = Task.WhenAll(first, second)
                Array.iter verifyAccepted samePrincipal
            finally
                release.TrySetResult() |> ignore

        })

/// A batch that has drained its change budget is slowed, not broken: each refusal names a wait the
/// shipped clients take before their one resend, the resend is accepted, and every change is
/// recorded exactly once.
let private drainedBatch () =
    withPressureHost (fun database fixture _ host _ _ ->
        task {
            let! batch = loginFrom host "normal-reader" "127.0.0.3"
            let budget = host.Services.GetRequiredService<ChangeBudget>()

            let principal =
                PrincipalKey.human oidc.Issuer.AbsoluteUri "normal-reader"
                |> Result.defaultWith (string >> failtest)

            for charge in [ 65_536L; 1L ] do
                while budget.TryCharge(principal, charge) = Ok() do
                    ()

            let notes = 20
            let mutable refusals = 0

            for number in 1..notes do
                let source =
                    Submissions.create
                        "note.add"
                        (id fixture (2000 + number))
                        (Binding.NoteNew(caseTarget fixture "PRESSURE-CASE"))
                        (Map.ofList
                            [
                                TaskInputId.Target InputTarget.NoteText,
                                SubmissionValue.Text $"Batch {number}"
                            ])
                    |> Codec.encode OperationSubmissionCodecs.submission
                    |> Encoding.UTF8.GetString

                let write () =
                    sendAdvised
                        host
                        batch
                        fixture.InstallationId
                        "operation.execute"
                        (json source)
                        CancellationToken.None

                match! write () with
                | 200, _, _ -> ()
                | 429, Some(advised: TimeSpan), _ ->
                    refusals <- refusals + 1

                    Expect.isLessThanOrEqual
                        advised
                        (TimeSpan.FromSeconds 5.)
                        "Clients resend after the named wait"

                    do! Task.Delay advised
                    let! resent, _, body = write ()

                    Expect.equal
                        resent
                        200
                        $"The resend is accepted: {Encoding.UTF8.GetString body}"
                | status, _, body ->
                    failtestf "A batch write returned %d: %s" status (Encoding.UTF8.GetString body)

            Expect.isGreaterThan refusals 0 "The drained budget slows the batch"

            use! connection = database.SuperuserSource.OpenConnectionAsync()

            use command =
                new NpgsqlCommand(
                    "SELECT count(*), count(DISTINCT text) FROM claimgrind.notes WHERE text LIKE 'Batch %'",
                    connection
                )

            use! reader = command.ExecuteReaderAsync()
            let! _ = reader.ReadAsync()

            Expect.equal
                (reader.GetInt64 0, reader.GetInt64 1)
                (int64 notes, int64 notes)
                "Every change is recorded exactly once"
        })

let private nearestRank (values: float array) (fraction: float) =
    let sorted = Array.sort values
    sorted[max 0 (int (ceil (fraction * float sorted.Length)) - 1)]

/// Measures whether one principal sending writes from many parallel clients delays another
/// principal's sequential writes. Prints the sequential principal's latency alone and under that
/// load, and the noisy principal's admitted and refused writes. Opt-in with
/// CLAIMGRIND_FAIRNESS_WRITES=<sequential writes per phase> and optionally
/// CLAIMGRIND_FAIRNESS_NOISY=<parallel clients> (default 100).
let private fairness () =
    match Environment.GetEnvironmentVariable "CLAIMGRIND_FAIRNESS_WRITES" with
    | null ->
        task { skiptest "Set CLAIMGRIND_FAIRNESS_WRITES to measure principal write fairness." }
    | value ->
        let count = Int32.Parse(value, Globalization.CultureInfo.InvariantCulture)

        let clients =
            match Environment.GetEnvironmentVariable "CLAIMGRIND_FAIRNESS_NOISY" with
            | null -> 100
            | text -> Int32.Parse(text, Globalization.CultureInfo.InvariantCulture)

        // Built-in clients wait for Retry-After; a hostile client resends at once.
        let backOff = Environment.GetEnvironmentVariable "CLAIMGRIND_FAIRNESS_BACKOFF" = "1"

        withPressureHost (fun _ fixture _ host _ _ ->
            task {
                // Each principal arrives from its own client, as distinct users do through the front.
                let! noisy = loginFrom host "synthetic-human" "127.0.0.2"
                let! normal = loginFrom host "normal-reader" "127.0.0.3"

                let mutable serial = 1000

                let note cookie =
                    let number = Interlocked.Increment &serial

                    let submission =
                        Submissions.create
                            "note.add"
                            (id fixture number)
                            (Binding.NoteNew(caseTarget fixture "PRESSURE-CASE"))
                            (Map.ofList
                                [
                                    TaskInputId.Target InputTarget.NoteText,
                                    SubmissionValue.Text $"Writer {number}"
                                ])

                    let source = Codec.encode OperationSubmissionCodecs.submission submission

                    send
                        host
                        cookie
                        fixture.InstallationId
                        "operation.execute"
                        (json (Encoding.UTF8.GetString source))
                        CancellationToken.None

                let sequential writes =
                    task {
                        let timings = ResizeArray()
                        let mutable refused = 0

                        for _ in 1..writes do
                            let watch = Stopwatch.StartNew()
                            let! status, body = note normal

                            match status with
                            | 200 -> timings.Add watch.Elapsed.TotalMilliseconds
                            | 429 ->
                                if refused = 0 then
                                    printfn
                                        "fairness first refusal: %s"
                                        (Encoding.UTF8.GetString body)

                                refused <- refused + 1
                            | other ->
                                failtestf
                                    "The sequential principal's write returned %d: %s."
                                    other
                                    (Encoding.UTF8.GetString body)

                        return timings.ToArray(), refused
                    }

                let report phase (timings: float array, refused) =
                    printfn
                        "fairness %s: admitted=%d refused=%d p50=%.1fms p99=%.1fms max=%.1fms"
                        phase
                        timings.Length
                        refused
                        (nearestRank timings 0.5)
                        (nearestRank timings 0.99)
                        (Array.max timings)

                let! _ = sequential (max 1 (count / 10))
                let! solo = sequential count
                report "solo" solo
                use stop = new CancellationTokenSource()
                let mutable admitted = 0
                let mutable rateLimited = 0

                let noisyClient () =
                    task {
                        while not stop.IsCancellationRequested do
                            let! status, _ = note noisy

                            match status with
                            | 200 -> Interlocked.Increment &admitted |> ignore
                            | 429 ->
                                Interlocked.Increment &rateLimited |> ignore

                                if backOff then
                                    do! Task.Delay 1000
                            | other -> failtestf "The noisy principal's write returned %d." other
                    }

                let watch = Stopwatch.StartNew()
                let load = Array.init clients (fun _ -> Task.Run<unit>(fun () -> noisyClient ()))
                do! Task.Delay 1000

                let! contended = sequential count
                stop.Cancel()
                let! _ = Task.WhenAll load
                report "contended" contended

                printfn
                    "fairness noisy: clients=%d admitted=%d refused=%d over %.1fs; p99 ratio=%.2f"
                    clients
                    admitted
                    rateLimited
                    watch.Elapsed.TotalSeconds
                    (nearestRank (fst contended) 0.99 / nearestRank (fst solo) 0.99)
            })

[<Tests>]
let tests =
    testList
        "HTTP admission pressure"
        [
            testCaseAsync
                "PostgreSQL HTTP pressure isolates principals and recovery through slow bodies and ignored provider cancellation"
                (async { do! qualify () |> Async.AwaitTask })
            testCaseAsync
                "a batch over its change budget is slowed and records every change once"
                (async { do! drainedBatch () |> Async.AwaitTask })
            testCaseAsync
                "opt-in principal write fairness"
                (async { do! fairness () |> Async.AwaitTask })
        ]
