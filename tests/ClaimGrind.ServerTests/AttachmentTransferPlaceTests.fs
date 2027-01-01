/// The place that a transfer holds: how many there are, who gets one, and when it is free again.
module ClaimGrind.ServerTests.AttachmentTransferPlaceTests

open System
open System.IO
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Server
open ClaimGrind.TestSupport
open ClaimGrind.Wire
open Expecto
open Microsoft.AspNetCore.Antiforgery
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.ServerTests.AttachmentUploadRequests

let private reserves () =
    let admission = AttachmentTransferAdmission()

    let principal name =
        PrincipalIdentity.human (Uri "https://issuer.example.test/") name
        |> function
            | Ok value -> ClaimGrind.Server.AuthenticatedPrincipals.key value
            | Error failure -> failtestf "Fixture identity invalid: %A" failure

    let first = principal "first"
    let second = principal "second"
    let third = principal "third"

    use one = admission.TryAcquire first |> Option.get
    Expect.isTrue (admission.TryAcquire(first).IsNone) "One complete transfer per principal"
    use _two = admission.TryAcquire second |> Option.get
    Expect.isTrue (admission.TryAcquire(third).IsNone) "Two transfers per process and no queue"
    one.Dispose()
    use _replacement = admission.TryAcquire third |> Option.get
    one.Dispose()
    Expect.isTrue (admission.TryAcquire(first).IsNone) "Disposing twice cannot release another slot"

let private authenticatedTransferLimit () =
    task {
        use host = new TestServerFixture.Host(true)
        let! first = browserTransfer host "pressure-first"
        let! second = browserTransfer host "pressure-second"
        let! third = browserTransfer host "pressure-third"
        let origin = TestServerFixture.origin
        let admission = host.Services.GetRequiredService<AttachmentTransferAdmission>()
        let server = host.Services.GetRequiredService<IServer>() :?> TestServer

        let principal subject =
            PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri subject
            |> Result.defaultWith (string >> failtest)

        let slotAvailable key =
            match admission.TryAcquire key with
            | Some lease ->
                lease.Dispose()
                true
            | None -> false

        let waitForSlot key expected =
            task {
                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                while slotAvailable key <> expected do
                    do! Task.Delay(10, deadline.Token)
            }

        let send credentials (body: Stream) (cancellation: CancellationToken) =
            task {
                use request = new HttpRequestMessage(HttpMethod.Post, "/api/attachment.upload")
                request.Headers.Host <- origin.Authority
                request.Headers.Add("Origin", origin.GetLeftPart UriPartial.Authority)
                request.Headers.Add("Cookie", credentials.Cookie)
                request.Headers.Add("X-ClaimGrind-Antiforgery", credentials.Token)
                request.Headers.Add("ClaimGrind-Contract", ContractIdentity.value)

                request.Headers.Add(
                    "ClaimGrind-Installation",
                    HandlerStub.operationId.ToString("D")
                )

                use content = new StreamContent(body)

                content.Headers.ContentType <-
                    MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}")

                request.Content <- content
                use! response = host.Client.SendAsync(request, cancellation)
                return int response.StatusCode
            }

        let withheld =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let hold credentials body (cancelled: CancellationTokenSource) =
            task {
                try
                    let! _ = directUpload server credentials body ignore cancelled.Token
                    return false
                with
                | :? OperationCanceledException
                | :? IOException -> return true
            }

        let frame = Encoding.ASCII.GetBytes "incomplete frame"
        let firstKey = principal "pressure-first"
        let secondKey = principal "pressure-second"
        use releaseFirst = new CancellationTokenSource()
        use releaseSecond = new CancellationTokenSource()
        use bodyFirst = new DeferredBody(withheld.Task, Array.empty)
        use bodySecond = new DeferredBody(withheld.Task, Array.empty)
        let waitingFirst = hold first bodyFirst releaseFirst
        let waitingSecond = hold second bodySecond releaseSecond

        try
            // A server-side body read independently observes admission without trying to acquire a slot.
            do!
                Task
                    .WhenAll(bodyFirst.ReadStarted, bodySecond.ReadStarted)
                    .WaitAsync(TimeSpan.FromSeconds 5.)

            use retryDeadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
            let! excess = send third (new ChunkedBody(frame)) retryDeadline.Token

            Expect.equal
                excess
                429
                "Two distinct authenticated uploads leave no global slot or queue"

            releaseFirst.Cancel()
            let! firstAborted = waitingFirst

            Expect.isTrue
                firstAborted
                "The first client canceled while the second still occupies a slot"

            do! waitForSlot firstKey true

            let! retry = send third (new ChunkedBody(frame)) retryDeadline.Token

            Expect.equal
                retry
                400
                "The third principal reaches parsing after the first slot releases"
        finally
            releaseFirst.Cancel()
            releaseSecond.Cancel()

        let! secondAborted = waitingSecond
        Expect.isTrue secondAborted "The second blocked client also cancels"
        do! waitForSlot secondKey true
    }

let private refusedSlowUpload () =
    task {
        use host = new TestServerFixture.Host(true)
        let admission = host.Services.GetRequiredService<AttachmentTransferAdmission>()

        let signedIn subject =
            task {
                let! browser = browserTransfer host subject

                let key =
                    PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri subject
                    |> Result.defaultWith (string >> failtest)

                return key, browser
            }

        let! first = signedIn "refused-slow-first"
        let! second = signedIn "refused-slow-second"
        let! other = signedIn "refused-slow-other"
        let server = host.Services.GetRequiredService<IServer>() :?> TestServer
        let wait = TimeSpan.FromSeconds 5.

        let released =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let invalid =
            part "wrong" "manifest.json" "application/json" "" "{}"
            |> Encoding.ASCII.GetBytes

        /// Checks the refusal's status, and gives its body and its text once the exchange has ended.
        let refuse (key, browser) =
            task {
                let mutable freeBeforeReply = false
                let body = new PausingBody(invalid, released.Task)

                let observeStart (request: HttpRequest) =
                    request.HttpContext.Response.OnStarting(fun () ->
                        match admission.TryAcquire key with
                        | Some place ->
                            place.Dispose()
                            freeBeforeReply <- true
                        | None -> ()

                        Task.CompletedTask)

                let! context =
                    (directUpload server browser body observeStart CancellationToken.None).WaitAsync
                        wait

                Expect.equal context.Response.StatusCode 400 "The refusal precedes the body's end"
                Expect.isTrue freeBeforeReply "The transfer place is free before the reply starts"

                let text =
                    task {
                        use reader = new StreamReader(context.Response.Body)
                        return! reader.ReadToEndAsync()
                    }

                return body, text
            }

        /// A refusal whose body the service still receives. It takes the place for that after its
        /// reply, so the next upload could otherwise take it first.
        let refuseReceiving browser =
            task {
                let! body, text = refuse browser
                do! body.Awaited.WaitAsync wait
                return text
            }

        try
            let! refusedFirst = refuseReceiving first
            let! refusedSecond = refuseReceiving second
            // Two transfers are the whole process's places, and one is all that a person has.
            let! refusedOther = refuseReceiving other
            let received = ResizeArray [ refusedFirst; refusedSecond; refusedOther ]

            for _ in 2 .. AdmissionPolicy.refusedBodiesPerOwner do
                let! again = refuseReceiving first
                received.Add again

            let! _, beyond = refuse first
            let! reply = beyond.WaitAsync wait
            Expect.stringContains reply "INPUT_INVALID" "A person's further refusal ends at once"

            for exchange in received do
                Expect.isFalse exchange.IsCompleted "The service still receives this body"

            released.TrySetResult() |> ignore

            for exchange in received do
                let! reply = exchange.WaitAsync wait
                Expect.stringContains reply "INPUT_INVALID" "The reason"

            let! _, after = refuse first
            let! _ = after.WaitAsync wait
            Expect.isEmpty host.HandlerStub.Calls "No refused upload was dispatched"
        finally
            released.TrySetResult() |> ignore
    }

/// Every way a transfer can end without a file gives the place back before its reply starts.
let private placeFreeBeforeReply () =
    task {
        use host = new TestServerFixture.Host(true)
        let uploads = host.Services.GetRequiredService<UploadBudget>()
        let changes = host.Services.GetRequiredService<ChangeBudget>()
        let work = host.Services.GetRequiredService<PrincipalAdmission>()
        let id = Guid.Parse "10000000-0000-7000-8000-000000000001"

        let read =
            fileSelector (CaseId.create id |> Option.get) (AttachmentId.create id |> Option.get)

        let endings = ResizeArray<string * bool option>()

        let expect label subject outcome frame change =
            task {
                let! browser = browserTransfer host subject
                use body = new ChunkedBody(frame)
                let key = (subject: string).Split('&')[0]
                let! status, executed, free = placeAtStart host key browser body change

                Expect.equal
                    (status, executed)
                    outcome
                    (label + ": the status and whether it was carried out")

                endings.Add((label, free))
            }

        Expect.isOk
            (uploads.TryCharge(transferKey "ending-budget", AdmissionPolicy.uploadBurstBytes))
            "The upload budget is spent ahead of the request"

        do! expect "spent upload budget" "ending-budget" (429, false) completeFrame ignore

        do!
            expect
                "refused part-way"
                "ending-invalid"
                (400, false)
                (Encoding.ASCII.GetBytes "invalid")
                ignore

        Expect.isOk
            (changes.TryCharge(transferKey "ending-changes", AdmissionPolicy.changeBurstBytes))
            "The change budget is spent ahead of the request"

        do! expect "spent change budget" "ending-changes" (429, false) completeFrame ignore

        use wait = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

        let! held =
            work.Acquire(transferKey "ending-permit", RequestWorkload.Write, wait.Token)

        use _held =
            held |> Option.defaultWith (fun () -> failtest "The write permit is free")

        do! expect "no core permit" "ending-permit" (429, false) completeFrame ignore

        do!
            expect
                "unproven sign-in"
                "ending-unproven&unproven=true"
                (200, true)
                completeFrame
                ignore

        do! expect "answered by the core" "ending-core" (503, true) completeFrame ignore

        for path in [ "/api/attachment.download"; "/api/attachment.preview" ] do
            do! expect path "ending-read" (503, true) read (readRequest path)

        host.HandlerStub.RuntimeAvailable <- false
        do! expect "stopping runtime" "ending-stopping" (503, false) completeFrame ignore

        Expect.equal
            (List.ofSeq endings)
            [ for label, _ in endings -> label, Some true ]
            "The place is free when each reply starts"
    }

/// Work that throws, or whose client leaves, gives the place back once: both of the process's places
/// are then free, and no third one.
let private placeReturnedOnce () =
    task {
        let mutable fail = true

        use host =
            new TestServerFixture.Host(
                true,
                forActor =
                    fun principal ->
                        if fail then
                            invalidOp "Synthetic failure."

                        HandlerStub.Stub().InvocationContext principal
            )

        let admission = host.Services.GetRequiredService<AttachmentTransferAdmission>()
        let work = host.Services.GetRequiredService<PrincipalAdmission>()
        let server = host.Services.GetRequiredService<IServer>() :?> TestServer
        let subject = "returned-once"
        let! browser = browserTransfer host subject

        let places label =
            let taken =
                [ subject; "returned-second"; "returned-third" ]
                |> List.map (transferKey >> admission.TryAcquire)

            taken |> List.iter (Option.iter (fun place -> place.Dispose()))

            Expect.equal
                (taken |> List.map Option.isSome)
                [ true; true; false ]
                (label + ": exactly the process's two places are free")

        let! failed =
            task {
                try
                    use body = new ChunkedBody(completeFrame)
                    let! context = directUpload server browser body ignore CancellationToken.None
                    return context.Response.StatusCode >= 500
                with :? InvalidOperationException ->
                    return true
            }

        Expect.isTrue failed "The control reaches the failing work"
        places "after a failure"
        fail <- false

        use wait = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
        let! held = work.Acquire(transferKey subject, RequestWorkload.Write, wait.Token)

        use held =
            held |> Option.defaultWith (fun () -> failtest "The write permit is free")

        use client = new CancellationTokenSource()

        let waiting =
            task {
                try
                    use body = new ChunkedBody(completeFrame)
                    let! _ = directUpload server browser body ignore client.Token
                    return false
                with
                | :? OperationCanceledException
                | :? IOException -> return true
            }

        let until expected =
            task {
                let mutable reached = false

                while not reached do
                    match admission.TryAcquire(transferKey subject) with
                    | Some place ->
                        place.Dispose()
                        reached <- expected
                    | None -> reached <- not expected

                    if not reached then
                        do! Task.Delay(10, wait.Token)
            }

        do! until false
        client.Cancel()
        let! cancelled = waiting
        Expect.isTrue cancelled "The client left while its upload waited for the core"
        do! until true
        places "after a cancellation"
        held.Dispose()

        use body = new ChunkedBody(completeFrame)
        let! status, executed, free = placeAtStart host subject browser body ignore

        Expect.equal
            (status, executed, free)
            (503, true, Some true)
            "The next transfer is carried out; the stand-in core has no storage"
    }

/// The largest upload's frame. Built apart, so that nothing it needs on the way outlives it.
[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices
                                                .MethodImplOptions.NoInlining)>]
let private largestFrame () =
    let content = Array.create AttachmentLimits.FileBytes (byte 'a')

    let digest =
        System.Security.Cryptography.SHA256.HashData content |> Convert.ToHexStringLower

    let empty = file ""

    Array.concat
        [
            manifest (uploadManifest content.Length digest)
            + empty.Substring(0, empty.Length - 2)
            |> Encoding.UTF8.GetBytes
            content
            Encoding.UTF8.GetBytes("\r\n" + final)
        ]

/// The largest upload, with its reply held open: the place is free, so its bytes must be too. The live
/// memory of the whole process shows it, so this runs apart from other tests.
let private heldReplyKeepsNoBytes () =
    task {
        use host = new TestServerFixture.Host(true)
        let! browser = browserTransfer host "held-reply"
        let server = host.Services.GetRequiredService<IServer>() :?> TestServer
        let half = int64 AttachmentLimits.FileBytes / 2L
        let frame = largestFrame ()

        let started =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let release =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        /// The least live memory over a second, as finished work lets go of it.
        let live () =
            task {
                let mutable least = Int64.MaxValue

                for _ in 1..10 do
                    do! Task.Delay 100
                    least <- min least (GC.GetTotalMemory true)

                return least
            }

        let! before = live ()
        use body = new MemoryStream(frame)

        let exchange =
            directUpload
                server
                browser
                body
                (fun request ->
                    request.HttpContext.Response.OnStarting(fun () ->
                        started.TrySetResult() |> ignore
                        release.Task))
                CancellationToken.None

        try
            do! started.Task.WaitAsync(TimeSpan.FromSeconds 20.)
            let! held = live ()

            Expect.isLessThan
                (held - before)
                half
                "An upload whose reply is still being written keeps none of its bytes"
        finally
            release.TrySetResult() |> ignore

        // The frame is counted on both sides.
        GC.KeepAlive frame
        let! context = exchange

        Expect.isTrue
            (carriedOut context.Response)
            "The upload was carried out before its reply was held"
    }

[<Tests>]
let tests =
    testList
        "attachment transfer place"
        [
            testCase "reserves the whole process transfer budget without queuing" reserves
            testCaseTask
                "two authenticated uploads exclude a third until cancellation"
                authenticatedTransferLimit
            testCaseTask
                "a refused upload that is still arriving takes no transfer place"
                refusedSlowUpload
            testCaseTask
                "every transfer without a file frees its place before the reply starts"
                placeFreeBeforeReply
            testCaseTask
                "failed and cancelled transfers give their place back once"
                placeReturnedOnce
            testSequenced (
                testCaseTask
                    "a held reply to an upload keeps none of its bytes"
                    heldReplyKeepsNoBytes
            )
        ]
