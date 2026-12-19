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

type private Cookie = { Value: string; Token: string }

let private cookies (response: HttpResponseMessage) =
    match response.Headers.TryGetValues "Set-Cookie" with
    | true, values ->
        (nonNull values)
        |> Seq.map (fun value -> value.Split(';')[0])
        |> String.concat "; "
    | _ -> ""

let private login (host: Host) (subject: string) =
    task {
        use! response =
            host.Client.PostAsync(
                "/__test/login?subject=" + Uri.EscapeDataString subject,
                new ByteArrayContent(Array.empty)
            )

        Expect.equal (int response.StatusCode) 200 "Independent synthetic cookie login"
        let initial = cookies response
        use request = new HttpRequestMessage(HttpMethod.Get, "/api/session")
        request.Headers.Add("Cookie", initial)
        request.Headers.Add("X-Synthetic-Caller", Guid.NewGuid().ToString("D"))
        request.Headers.Add("ClaimGrind-Contract", ContractIdentity.value)
        use! bootstrap = host.Client.SendAsync request
        Expect.equal (int bootstrap.StatusCode) 200 "Independent antiforgery bootstrap"
        let! body = bootstrap.Content.ReadAsByteArrayAsync()
        use parsed = JsonDocument.Parse body

        return
            {
                Value = initial + "; " + cookies bootstrap
                Token =
                    parsed.RootElement
                        .GetProperty("outcome")
                        .GetProperty("data")
                        .GetProperty("antiforgeryToken")
                        .GetString()
                    |> nonNull
            }
    }

let private send
    (host: Host)
    (cookie: Cookie)
    (installation: Guid)
    (endpoint: string)
    (body: HttpContent)
    (cancellation: CancellationToken)
    : Task<int * byte array> =
    task {
        use request = new HttpRequestMessage(HttpMethod.Post, "/api/" + endpoint)
        request.Headers.Add("Cookie", cookie.Value)
        request.Headers.Add("X-Synthetic-Caller", Guid.NewGuid().ToString("D"))
        request.Headers.Add("ClaimGrind-Contract", ContractIdentity.value)
        request.Headers.Add("ClaimGrind-Installation", string installation)
        request.Headers.Add("Origin", origin.AbsoluteUri.TrimEnd('/'))
        request.Headers.Add("X-ClaimGrind-Antiforgery", cookie.Token)
        request.Content <- body
        use! response = host.Client.SendAsync(request, cancellation)
        let! bytes = response.Content.ReadAsByteArrayAsync()
        return int response.StatusCode, bytes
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

let private qualify () =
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

                    return! Service.executeSubmission (actor) submission (CancellationToken.None)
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
                Service.executeSubmission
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
                    browserCredentialFor = browserCredentialFor
                )

            let! noisy = login host "synthetic-human"
            let! normal = login host "normal-reader"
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

                Expect.equal admission.ActiveReads 4L "Queued reads retain the process permit bound"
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
                Expect.isFalse second.IsCompleted "The same principal waits behind its first writer"
                release.TrySetResult() |> ignore
                let! samePrincipal = Task.WhenAll(first, second)
                Array.iter verifyAccepted samePrincipal
            finally
                release.TrySetResult() |> ignore

        finally
            database.Fixture.Dispose()
    }

[<Tests>]
let tests =
    testCaseAsync
        "PostgreSQL HTTP pressure isolates principals and recovery through slow bodies and ignored provider cancellation"
        (async { do! qualify () |> Async.AwaitTask })
