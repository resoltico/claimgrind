module ClaimGrind.ServerTests.AttachmentTransportTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Security.Claims
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Json
open ClaimGrind.Server
open ClaimGrind.TestSupport
open ClaimGrind.Wire
open Expecto
open Microsoft.AspNetCore.Antiforgery
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.Primitives
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging

let private boundary = "claimgrind-test-boundary"

let private uploadManifest length digest =
    $"""{{"operationId":"10000000-0000-7000-8000-000000000001","task":"attachment.add","binding":{{"kind":"ATTACHMENT","target":{{"kind":"REFERENCE","caseReference":"CC-55KW-SSJ4-8HMS-G1BH-73"}}}},"inputs":{{"input:attachmentName":"Arrival Photo.jpg","input:attachmentLength":"{length}","input:attachmentDigest":"{digest}"}}}}"""

let private abcDigest =
    "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"

let private emptyDigest =
    "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"

let private part name filename media extra value =
    $"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"; filename=\"{filename}\"\r\nContent-Type: {media}\r\n{extra}\r\n{value}\r\n"

let private manifest value =
    part "manifest" "manifest.json" "application/json; charset=utf-8" "" value

let private file value =
    part "file" "payload.bin" "application/octet-stream" "" value

let private final = $"--{boundary}--\r\n"

/// Simulate a small-chunk non-seekable body with no declared Content-Length.
type private ChunkedBody(bytes: byte array) =
    inherit MemoryStream(bytes)
    override _.CanSeek = false

    override this.ReadAsync(buffer: Memory<byte>, token) =
        base.ReadAsync(buffer.Slice(0, min buffer.Length 7), token)

/// A streaming upload whose client controls when its bytes become available.
type private DeferredBody(release: Task, bytes: byte array) =
    inherit Stream()

    let source = ReadOnlyMemory<byte> bytes
    let mutable position = 0

    let entered =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    member _.ReadStarted = entered.Task


    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())

    override _.Position
        with get () = raise (NotSupportedException())
        and set _ = raise (NotSupportedException())

    override _.Flush() = raise (NotSupportedException())
    override _.Read(_, _, _) = raise (NotSupportedException())
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength(_) = raise (NotSupportedException())
    override _.Write(_, _, _) = raise (NotSupportedException())

    override this.ReadAsync(buffer: byte array, offset, count, token) =
        this.ReadAsync(Memory<byte>(buffer, offset, count), token).AsTask()

    override _.ReadAsync(buffer: Memory<byte>, token) =
        ValueTask<int>(
            task {
                entered.TrySetResult() |> ignore
                do! release.WaitAsync token
                let count = min buffer.Length (source.Length - position)
                source.Slice(position, count).CopyTo buffer
                position <- position + count
                return count
            }
        )

/// A client that sends the first bytes at once and the end only when released.
type private PausingBody(first: byte array, release: Task) =
    inherit MemoryStream(first)

    let awaited =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    /// Ends once the service waits for the bytes after the first ones.
    member _.Awaited = awaited.Task
    override _.CanSeek = false

    override this.ReadAsync(buffer: byte array, offset, count, token) =
        this.ReadAsync(Memory<byte>(buffer, offset, count), token).AsTask()

    override this.ReadAsync(buffer: Memory<byte>, token) =
        ValueTask<int>(
            task {
                match this.Read buffer.Span with
                | 0 ->
                    awaited.TrySetResult() |> ignore
                    do! release.WaitAsync token
                    return 0
                | count -> return count
            }
        )

let private parse (value: string) token =
    task {
        use body = new ChunkedBody(Encoding.UTF8.GetBytes value)

        return!
            AttachmentMultipart.read
                boundary
                Limits.MaximumRequestBytes
                Service.attachmentUploadIntent
                body
                token
    }

let private valid () =
    task {
        for length, digest, content in [ 3, abcDigest, "abc"; 0, emptyDigest, "" ] do
            let! result =
                parse
                    (manifest (uploadManifest length digest) + file content + final)
                    CancellationToken.None

            match result with
            | Ok(submission, bytes) ->
                Expect.equal
                    submission.OperationId
                    (Guid.Parse "10000000-0000-7000-8000-000000000001")
                    "Admits the complete upload manifest"

                Expect.sequenceEqual
                    (bytes.ToArray())
                    (Encoding.ASCII.GetBytes content)
                    "Preserves exact bytes, including an explicitly present empty part"
            | Error problem -> failtestf "Expected complete upload, got %A." problem
    }

let private invalid () =
    task {
        let header = manifest (uploadManifest 3 abcDigest)
        let payload = file "abc"

        for description, request in
            [
                "missing closing delimiter", header + payload
                "invalid closing delimiter", header + payload + $"--{boundary}-\r\n"
                "short file", header + file "ab" + final
                "extra byte", header + file "abcd" + final
                "missing file part", header + final
                "file before manifest", payload + header + final
                "duplicate manifest", header + header + payload + final
                "extra file", header + payload + payload + final
                "wrong filename",
                header + part "file" "arbitrary.txt" "application/octet-stream" "" "abc" + final
                "wrong file media type",
                header + part "file" "payload.bin" "text/html" "" "abc" + final
                "duplicate media type",
                header
                + part
                    "file"
                    "payload.bin"
                    "application/octet-stream"
                    "Content-Type: application/octet-stream\r\n"
                    "abc"
                + final
                "part encoding",
                header
                + part
                    "file"
                    "payload.bin"
                    "application/octet-stream"
                    "Content-Transfer-Encoding: base64\r\n"
                    "abc"
                + final
                "unbounded epilogue", header + payload + final + String('x', 15_000)
            ] do
            let! result = parse request CancellationToken.None
            Expect.isError result description
    }

let private headers () =
    let context = DefaultHttpContext()
    context.Request.ContentType <- "multipart/form-data; boundary=\"short-123\""

    Expect.equal
        (AttachmentMultipart.boundary context)
        (Some "short-123")
        "Quoted boundary parameter"

    for value in
        [
            "multipart/form-data"
            "multipart/form-data; boundary=x; boundary=y"
            "multipart/form-data; boundary=x; other=y"
            "multipart/form-data; boundary=" + String('x', 71)
        ] do
        context.Request.ContentType <- value
        Expect.isNone (AttachmentMultipart.boundary context) "Invalid boundary parameters"

    Expect.isTrue (AttachmentMultipart.acceptsIdentity context) "Unencoded representation is valid"
    context.Request.Headers.ContentEncoding <- "identity"

    Expect.isTrue
        (AttachmentMultipart.acceptsIdentity context)
        "An explicit identity encoding is valid"

    context.Request.Headers.ContentEncoding <- "gzip"
    Expect.isFalse (AttachmentMultipart.acceptsIdentity context) "Compressed multipart is refused"
    context.Request.Headers.ContentEncoding <- StringValues([| "identity"; "identity" |])
    Expect.isFalse (AttachmentMultipart.acceptsIdentity context) "Duplicated encoding is refused"

let private csrf () =
    task {
        let origin = Uri "https://localhost:5443"

        let oidc =
            {
                Issuer = Uri "https://issuer.example.test/realms/claimgrind"
                TrustRoot = None
                ClientId = "claimgrind-web"
                ClientSecret = "synthetic-client-secret"
                ApiAudience = "claimgrind-api"
                CliClientId = "claimgrind-cli"
                CliApprovalClientId = "claimgrind-cli-approval"
                WebApprovalClientId = "claimgrind-web-approval"
                WebApprovalClientSecret = "synthetic"
                AcceptedMethods = ClaimGrind.TestSupport.SyntheticMethod.accepted
                ServiceClientIds = Set.singleton "service"
            }

        let antiforgery =
            { new IAntiforgery with
                member _.GetAndStoreTokens _ = invalidOp "Not used"
                member _.GetTokens _ = invalidOp "Not used"
                member _.IsRequestValidAsync _ = invalidOp "Not used"

                member _.ValidateRequestAsync _ =
                    failtest "An invalid header must never invoke framework antiforgery."

                member _.SetCookieTokenAndHeader _ = ()
            }

        let authentication =
            { new IAuthenticationService with
                member _.AuthenticateAsync(_, _) =
                    let scheme = "Cookies"
                    let identity = ClaimsIdentity([ Claim("sub", "synthetic-upload") ], scheme)
                    let properties = AuthenticationProperties()

                    BrowserTicket.bind
                        properties
                        (BrowserAdmission.Proven BrowserCredential.StatusOnly)

                    let ticket = AuthenticationTicket(ClaimsPrincipal identity, properties, scheme)
                    Task.FromResult(AuthenticateResult.Success ticket)

                member _.ChallengeAsync(_, _, _) = Task.CompletedTask
                member _.ForbidAsync(_, _, _) = Task.CompletedTask
                member _.SignInAsync(_, _, _, _) = Task.CompletedTask
                member _.SignOutAsync(_, _, _) = Task.CompletedTask
            }

        let services = ServiceCollection()
        services.AddSingleton<IAuthenticationService>(authentication) |> ignore
        use provider = services.BuildServiceProvider()

        for tokens in
            [
                StringValues.Empty
                StringValues " "
                StringValues "token,token"
                StringValues [| "token"; "token" |]
            ] do
            let context = DefaultHttpContext()
            context.RequestServices <- provider
            context.Request.Scheme <- "https"
            context.Connection.RemoteIpAddress <- IPAddress.Loopback
            context.Request.Headers.Host <- origin.Authority
            context.Request.Headers.Cookie <- "__Host-ClaimGrindSession=opaque"
            context.Request.Headers.Origin <- origin.GetLeftPart UriPartial.Authority
            context.Request.ContentType <- "multipart/form-data; boundary=x"
            context.Request.Headers[RequestGate.antiforgeryHeader] <- tokens

            let! result =
                RequestGate.actorUpload
                    (fun ctx -> (AttachmentMultipart.boundary ctx).IsSome)
                    oidc
                    (WebBindings.create origin "127.0.0.1" origin.Port)
                    (AttachmentTransport.maximumUploadBytes Limits.MaximumRequestBytes)
                    antiforgery
                    context

            Expect.equal
                result
                (Error GateFailure.AntiforgeryRejected)
                "Antiforgery rejects before form fallback"
    }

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

let private delivery () =
    task {
        let installation = Guid.Parse "10000000-0000-7000-8000-000000000001"

        let requester =
            Guid.Parse "10000000-0000-7000-8000-000000000002"
            |> ActorId.create
            |> Option.get

        let name = AttachmentName.parse "Résumé.pdf" |> Option.get

        let intent =
            AttachmentIntent.create name 3L (AttachmentDigest.parse abcDigest |> Option.get)
            |> Option.get

        let content =
            {
                AttachmentContent.AuthorizedFor = requester
                CaseId = CaseId.create installation |> Option.get
                AttachmentId = AttachmentId.create installation |> Option.get
                Bytes =
                    VerifiedAttachment.verify
                        intent
                        (ReadOnlyMemory<byte>(Encoding.ASCII.GetBytes "abc"))
                    |> Option.get
                Preview = None
            }

        let builder = WebApplication.CreateBuilder()
        builder.WebHost.UseTestServer() |> ignore
        use application = builder.Build()

        application.Run(
            RequestDelegate(fun context ->
                HttpHeaders.register (Uri "https://localhost:5443") context

                let transfer, kind =
                    match context.Request.Path.Value with
                    | "/png" -> AttachmentTransfer.Preview, Some AttachmentPreview.Png
                    | "/jpeg" -> AttachmentTransfer.Preview, Some AttachmentPreview.Jpeg
                    | "/pdf" -> AttachmentTransfer.Preview, Some AttachmentPreview.Pdf
                    | _ -> AttachmentTransfer.Download, None

                WebWire.attachment transfer { content with Preview = kind } installation
                |> fun response -> response.ExecuteAsync context)
        )

        do! application.StartAsync()
        use client = application.GetTestClient()
        use! response = client.PostAsync("/api/attachment.download", null)
        let! bytes = response.Content.ReadAsByteArrayAsync()

        Expect.equal response.StatusCode HttpStatusCode.OK "Complete verified response"

        Expect.equal
            (nonNull response.Content.Headers.ContentType).MediaType
            "application/octet-stream"
            "Download media"

        Expect.equal response.Content.Headers.ContentLength (Nullable 3L) "Exact length"

        Expect.sequenceEqual
            response.Content.Headers.ContentEncoding
            [ "identity" ]
            "Identity encoding"

        Expect.equal
            ((nonNull response.Content.Headers.ContentDisposition).ToString())
            "attachment; filename*=UTF-8''R%C3%A9sum%C3%A9.pdf"
            "Only the encoded canonical Unicode filename is sent"

        let header name =
            response.Headers.GetValues name |> Seq.exactlyOne

        Expect.equal
            (header "Content-Digest")
            "sha-256=:ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0=:"
            "RFC 9530 digest"

        Expect.equal
            (header "ClaimGrind-Installation")
            (installation.ToString "D")
            "Confirmed installation"

        Expect.equal
            (header "ClaimGrind-Requester")
            ((ActorId.value requester).ToString "D")
            "The person whom the bytes were authorized for"

        let cache = nonNull response.Headers.CacheControl
        Expect.isTrue cache.NoStore "Private bytes are not cacheable"
        Expect.isTrue cache.NoTransform "Private bytes cannot be transformed"

        Expect.equal (header "X-Content-Type-Options") "nosniff" "Binary response is not sniffed"
        Expect.sequenceEqual bytes [ 97uy; 98uy; 99uy ] "Bytes reach the socket unchanged"

        for path, mediaType in
            [ "/png", "image/png"; "/jpeg", "image/jpeg"; "/pdf", "application/pdf" ] do
            use! preview = client.PostAsync(path, null)
            let! payload = preview.Content.ReadAsByteArrayAsync()
            Expect.equal preview.StatusCode HttpStatusCode.OK "Complete preview response"

            Expect.equal
                (nonNull preview.Content.Headers.ContentType).MediaType
                mediaType
                "Preview media follows the Core kind"

            Expect.isNull
                preview.Content.Headers.ContentDisposition
                "Preview is delivered without a save name"

            Expect.equal
                preview.Content.Headers.ContentLength
                (Nullable 3L)
                "Preview has an exact length"

            Expect.equal
                (preview.Headers.GetValues("Content-Digest") |> Seq.exactlyOne)
                (header "Content-Digest")
                "Preview has the verified digest"

            Expect.equal
                (preview.Headers.GetValues("ClaimGrind-Installation") |> Seq.exactlyOne)
                (header "ClaimGrind-Installation")
                "Preview has its installation"

            Expect.equal
                (preview.Headers.GetValues("ClaimGrind-Requester") |> Seq.exactlyOne)
                (header "ClaimGrind-Requester")
                "Preview names its person"

            Expect.sequenceEqual
                preview.Content.Headers.ContentEncoding
                [ "identity" ]
                "Preview is untransformed"

            let previewCache = nonNull preview.Headers.CacheControl

            Expect.isTrue
                (previewCache.NoStore && previewCache.NoTransform)
                "Preview keeps binary cache controls"

            Expect.sequenceEqual payload bytes "Preview retains exact verified bytes"
    }

let private headerCookies (response: HttpResponseMessage) =
    match response.Headers.TryGetValues "Set-Cookie" with
    | true, values -> nonNull values |> Seq.map (fun value -> value.Split(';', 2)[0]) |> Seq.toList
    | _ -> []

type private BrowserTransfer = { Cookie: string; Token: string }

let private browserTransfer (host: TestServerFixture.Host) subject =
    task {
        use! login =
            host.SendResponse(HttpMethod.Post, "/__test/login?subject=" + subject, None, [])

        Expect.equal login.StatusCode HttpStatusCode.OK "Signed-in browser session"

        // Bootstrap each signed cookie independently so a prior test principal's cookie
        // cannot affect the antiforgery context of another.
        let loginCookies = headerCookies login
        use request = new HttpRequestMessage(HttpMethod.Get, "/api/session")
        request.Headers.Host <- TestServerFixture.origin.Authority
        request.Headers.Add("Cookie", String.concat "; " loginCookies)
        request.Headers.Add("ClaimGrind-Contract", ContractIdentity.value)
        use! bootstrap = host.Client.SendAsync request

        Expect.equal
            bootstrap.StatusCode
            HttpStatusCode.OK
            "Independently bootstrapped browser session"

        let! bytes = bootstrap.Content.ReadAsByteArrayAsync()
        use json = JsonDocument.Parse bytes

        return
            {
                Cookie = loginCookies @ headerCookies bootstrap |> String.concat "; "
                Token =
                    json.RootElement
                        .GetProperty("outcome")
                        .GetProperty("data")
                        .GetProperty("antiforgeryToken")
                        .GetString()
                    |> nonNull
            }
    }

type private CountedBody(bytes: byte array) =
    inherit MemoryStream(bytes)

    let mutable reads = 0

    member _.Reads = Volatile.Read &reads

    override _.Read(buffer: byte array, offset, count) =
        Interlocked.Increment &reads |> ignore
        base.Read(buffer, offset, count)

    override _.ReadAsync(buffer: byte array, offset, count, token) =
        Interlocked.Increment &reads |> ignore
        base.ReadAsync(buffer, offset, count, token)

    override _.ReadAsync(buffer: Memory<byte>, token) =
        Interlocked.Increment &reads |> ignore
        base.ReadAsync(buffer, token)

let private directUpload
    (server: TestServer)
    browser
    (requestBody: Stream)
    (change: HttpRequest -> unit)
    (cancellation: CancellationToken)
    =
    let origin = TestServerFixture.origin

    server.SendAsync(
        (fun context ->
            let request = context.Request
            request.Method <- "POST"
            request.Path <- PathString "/api/attachment.upload"
            request.Scheme <- "https"
            request.Headers.Host <- origin.Authority
            request.Headers.Origin <- origin.GetLeftPart UriPartial.Authority
            request.Headers["ClaimGrind-Contract"] <- ContractIdentity.value
            request.Headers["ClaimGrind-Installation"] <- HandlerStub.operationId.ToString("D")
            request.Headers.Cookie <- browser.Cookie
            request.Headers[RequestGate.antiforgeryHeader] <- browser.Token
            request.ContentType <- $"multipart/form-data; boundary={boundary}"
            request.Body <- requestBody
            change request),
        cancellation
    )

let private protectedIngress () =
    task {
        let installation = Guid.NewGuid()

        use host = new TestServerFixture.Host(true)

        let! browser = browserTransfer host "synthetic-ingress"
        let server = host.Services.GetRequiredService<IServer>() :?> TestServer

        let send change =
            task {
                use requestBody =
                    new CountedBody(Encoding.ASCII.GetBytes "not a complete multipart frame")

                let! context = directUpload server browser requestBody change CancellationToken.None

                use reply = context.Response.Body
                do! reply.CopyToAsync(Stream.Null)
                return context.Response.StatusCode, requestBody.Reads
            }

        for label, change, status in
            [
                "wrong contract",
                (fun (request: HttpRequest) -> request.Headers["ClaimGrind-Contract"] <- "foreign"),
                409
                "installation mismatch",
                (fun request ->
                    request.Headers["ClaimGrind-Installation"] <- installation.ToString("D")),
                409
                "wrong Origin",
                (fun request -> request.Headers.Origin <- "https://foreign.invalid"),
                403
                "missing credentials",
                (fun request -> request.Headers.Remove "Cookie" |> ignore),
                401
                "mixed credentials",
                (fun request -> request.Headers.Authorization <- "Bearer synthetic"),
                401
                "missing antiforgery",
                (fun request -> request.Headers.Remove RequestGate.antiforgeryHeader |> ignore),
                403
                "duplicated antiforgery",
                (fun request ->
                    request.Headers[RequestGate.antiforgeryHeader] <-
                        StringValues [| browser.Token; browser.Token |]),
                403
            ] do
            let! observed, reads = send change
            Expect.equal observed status label
            Expect.equal reads 0 (label + " must refuse before reading even one body byte")

        let! invalidFrame, reads = send ignore
        Expect.equal invalidFrame 400 "Valid admission reaches multipart validation"
        Expect.isGreaterThan reads 0 "Independent control proves the route reads the counted body"
    }

let private uploadBudget () =
    task {
        use host = new TestServerFixture.Host(true)
        let! drained = browserTransfer host "budget-drained"
        let! fresh = browserTransfer host "budget-fresh"
        let server = host.Services.GetRequiredService<IServer>() :?> TestServer

        let key subject =
            PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri subject
            |> Result.defaultWith (string >> failtest)

        // One full case plus one maximum file: the whole budget.
        Expect.equal
            (host.Services
                .GetRequiredService<UploadBudget>()
                .TryCharge(key "budget-drained", 294_649_856L))
            (Ok())
            "The budget is drained ahead of the request"

        let send browser =
            task {
                use requestBody =
                    new CountedBody(Encoding.ASCII.GetBytes "not a complete multipart frame")

                let! context =
                    directUpload
                        server
                        browser
                        requestBody
                        (fun request -> request.ContentLength <- 26_214_400L)
                        CancellationToken.None

                use reply = context.Response.Body
                do! reply.CopyToAsync(Stream.Null)

                return
                    context.Response.StatusCode,
                    string context.Response.Headers.RetryAfter,
                    requestBody.Reads
            }

        let! status, retryAfter, reads = send drained
        Expect.equal status 429 "An upload over its principal's budget is refused"
        // 26,214,400 bytes at 745,654.04 bytes a second take 35.2 seconds.
        Expect.equal retryAfter "36" "The refusal names when the budget holds the upload"
        Expect.equal reads 0 "The refusal reads no body byte"
        let! status, _, reads = send fresh
        Expect.equal status 400 "Another principal's upload reaches multipart validation"
        Expect.isGreaterThan reads 0 "The control reads the counted body"
    }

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

let private transferKey subject =
    PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri subject
    |> Result.defaultWith (string >> failtest)

/// Only a transfer that was carried out names its installation in the reply.
let private carriedOut (response: HttpResponse) =
    response.Headers.ContainsKey "ClaimGrind-Installation"

/// A transfer's status, whether it was carried out, and whether its person's transfer place is free at
/// the moment the reply starts.
let private placeAtStart (host: TestServerFixture.Host) subject browser body change =
    task {
        let admission = host.Services.GetRequiredService<AttachmentTransferAdmission>()
        let server = host.Services.GetRequiredService<IServer>() :?> TestServer
        let mutable free = None

        let! context =
            directUpload
                server
                browser
                body
                (fun request ->
                    change request

                    request.HttpContext.Response.OnStarting(fun () ->
                        match admission.TryAcquire(transferKey subject) with
                        | Some place ->
                            place.Dispose()
                            free <- Some true
                        | None -> free <- Some false

                        Task.CompletedTask))
                CancellationToken.None

        use reply = context.Response.Body
        do! reply.CopyToAsync Stream.Null
        return context.Response.StatusCode, carriedOut context.Response, free
    }

let private completeFrame =
    manifest (uploadManifest 3 abcDigest) + file "abc" + final
    |> Encoding.UTF8.GetBytes

let private readRequest (path: string) (request: HttpRequest) =
    request.Path <- PathString path
    request.ContentType <- "application/json"

let private fileSelector caseId attachmentId =
    AttachmentTransport.request.Write
        {
            Target = CaseSelector.Id caseId
            AttachmentId = attachmentId
        }
    |> WireWriter.bytes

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

let private oversizedUnread () =
    task {
        use host = new TestServerFixture.Host(true)
        let! browser = browserTransfer host "synthetic-oversized"
        let server = host.Services.GetRequiredService<IServer>() :?> TestServer
        let size = 1_048_577

        for valid in [ false; true ] do
            use body = new CountedBody(Array.zeroCreate size)

            let! response =
                directUpload
                    server
                    browser
                    body
                    (fun request ->
                        request.Path <- PathString "/api/case.list"
                        request.ContentType <- "application/json"
                        request.ContentLength <- Nullable(int64 size)

                        if not valid then
                            request.Headers[RequestGate.antiforgeryHeader] <- "invalid")
                    CancellationToken.None

            use reply = response.Response.Body
            do! reply.CopyToAsync Stream.Null
            Expect.equal response.Response.StatusCode 413 "Oversize is refused in either case"
            Expect.equal body.Position 0L "The declared length alone refuses it"

        Expect.isEmpty host.HandlerStub.Calls "Refused bodies never reach the handler"
    }

/// The front holds a body back until the writer asks for it, and sends it after an early success, which
/// can fail. So no route may answer 2xx to a body that it has not read; a GET has none to read.
let private bodiesReadBeforeSuccess () =
    task {
        use host = new TestServerFixture.Host(true)
        let! browser = browserTransfer host "synthetic-reading"
        let server = host.Services.GetRequiredService<IServer>() :?> TestServer
        let mutable posts = 0

        for path, method, route in ApiRouting.routes do
            let shape (request: HttpRequest) =
                request.Method <- method.Method
                request.Path <- PathString path

                if path <> AttachmentTransport.uploadPath then
                    request.ContentType <- "application/json"

                let representation =
                    match route with
                    | ApiRouting.Endpoint endpoint -> Api.requiresRepresentation endpoint
                    | ApiRouting.Export -> false
                    | ApiRouting.Attachment transfer -> transfer = AttachmentTransfer.Upload

                if representation then
                    request.Headers[Representation.HeaderName] <-
                        Representation.token Representation.Data

            use cleanup = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

            if method = HttpMethod.Get then
                use body = new CountedBody(Array.zeroCreate 16)
                let! response = directUpload server browser body shape cleanup.Token
                Expect.equal response.Response.StatusCode 200 path
                Expect.equal body.Reads 0 $"{path} ignores a body"
            else
                Expect.equal method HttpMethod.Post path
                posts <- posts + 1

                let withheld =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                use body = new DeferredBody(withheld.Task, Array.empty)
                let pending = directUpload server browser body shape cleanup.Token
                let! first = Task.WhenAny(body.ReadStarted, pending)

                if obj.ReferenceEquals(first, pending) then
                    let! response = pending
                    failtest $"{path} answered {response.Response.StatusCode} without its body"

                cleanup.Cancel()
                withheld.TrySetResult() |> ignore

                try
                    let! _ = pending
                    ()
                with :? OperationCanceledException ->
                    ()

        Expect.isGreaterThan posts 10 "The declared routes were tried"
    }

let private shutdownBody upload () =
    task {
        use host = new TestServerFixture.Host(true)
        let subject = "synthetic-shutdown"
        let! browser = browserTransfer host subject
        let server = host.Services.GetRequiredService<IServer>() :?> TestServer
        let lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>()
        let admission = host.Services.GetRequiredService<AttachmentTransferAdmission>()

        let principal =
            PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri subject
            |> Result.defaultWith (string >> failtest)

        let withheld =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        use body = new DeferredBody(withheld.Task, Array.empty)
        use cleanup = new CancellationTokenSource()

        let shape (request: HttpRequest) =
            if not upload then
                request.Path <- PathString "/api/operation.execute"
                request.ContentType <- "application/json"

        let request = directUpload server browser body shape cleanup.Token
        let wait = TimeSpan.FromSeconds 5.

        try
            do! body.ReadStarted.WaitAsync wait

            if upload then
                match admission.TryAcquire principal with
                | Some lease ->
                    lease.Dispose()
                    failtest "The test must reach a body read while holding its transfer slot."
                | None -> ()

            Expect.isFalse request.IsCompleted "The streaming request is still waiting on its body"

            Expect.isFalse
                lifetime.ApplicationStopping.IsCancellationRequested
                "The host is initially running"

            lifetime.StopApplication()

            let! response = request.WaitAsync wait
            use returned = response.Response.Body
            use payload = new MemoryStream()
            do! returned.CopyToAsync(payload).WaitAsync wait

            Expect.equal response.Response.StatusCode 503 "Interrupted intake status"
            use reply = JsonDocument.Parse(payload.ToArray())
            let failure = reply.RootElement.GetProperty("hostFailure")

            Expect.equal
                (failure.GetProperty("code").GetString())
                "RUNTIME_STOPPING"
                "Host shutdown code"

            Expect.equal (failure.GetProperty("phase").GetString()) "NOT_STARTED" "No dispatch"
            Expect.isEmpty host.HandlerStub.Calls "Neither body reader dispatched its request"
            Expect.isFalse cleanup.IsCancellationRequested "The client did not cancel the request"
            Expect.isFalse withheld.Task.IsCompleted "The client never sent the rest of the body"

            use releaseDeadline = new CancellationTokenSource(wait)
            let mutable released = false

            while not released do
                match admission.TryAcquire principal with
                | None -> do! Task.Delay(10, releaseDeadline.Token)
                | Some lease ->
                    lease.Dispose()
                    released <- true
        finally
            cleanup.Cancel()
            withheld.TrySetResult() |> ignore
    }

let private maximumKestrelFrame () =
    task {
        use certificate = ProbeHttpsFixture.certificate ()
        let origin = Uri "https://probe.localhost:9443"
        let baseConfiguration = TestServerFixture.configuration

        let configuration =
            { baseConfiguration with
                Binding = WebBindings.create origin "127.0.0.1" 9443
            }

        let builder = WebApplication.CreateBuilder()
        builder.Logging.ClearProviders() |> ignore

        builder.WebHost.ConfigureKestrel(fun options ->
            // Match the ordinary production body limit. This test never pre-lifts it.
            options.Limits.MaxRequestBodySize <- int64 Limits.MaximumRequestBytes

            options.Listen(
                IPAddress.Loopback,
                0,
                fun listen ->
                    listen.Protocols <-
                        Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2

                    listen.UseHttps certificate |> ignore
            ))
        |> ignore

        builder.Services.AddAntiforgery() |> ignore
        RateLimits.configure configuration.RequestGate builder.Services

        builder.Services.AddSingleton(PrincipalTagger(fun _ -> "synthetic-tag"))
        |> ignore

        let authentication =
            { new IAuthenticationService with
                member _.AuthenticateAsync(context, scheme) =
                    if
                        scheme = AuthMiddleware.BearerScheme
                        && string context.Request.Headers.Authorization = "Bearer synthetic-kestrel"
                    then
                        let identity =
                            ClaimsIdentity(
                                [
                                    Claim("sub", "synthetic-kestrel")
                                    Claim("azp", "cli")
                                    Claim("typ", "Bearer")
                                    Claim("claimgrind_principal", "human")
                                    Claim("iat", "1800000000", ClaimValueTypes.Integer64)
                                    Claim("auth_time", "1800000000", ClaimValueTypes.Integer64)
                                    ClaimGrind.TestSupport.SyntheticMethod.claim ()
                                ],
                                scheme
                            )

                        Task.FromResult(
                            AuthenticateResult.Success(
                                AuthenticationTicket(
                                    ClaimsPrincipal identity,
                                    AuthMiddleware.BearerScheme
                                )
                            )
                        )
                    else
                        Task.FromResult(AuthenticateResult.NoResult())

                member _.ChallengeAsync(_, _, _) = Task.CompletedTask
                member _.ForbidAsync(_, _, _) = Task.CompletedTask
                member _.SignInAsync(_, _, _, _) = Task.CompletedTask
                member _.SignOutAsync(_, _, _) = Task.CompletedTask
            }

        builder.Services.AddSingleton<IAuthenticationService>(authentication) |> ignore
        let stub = HandlerStub.Stub()
        use application = builder.Build()
        use uploadReturned = new SemaphoreSlim(0, 1)

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(fun context next ->
                task {
                    context.Response.Headers["Test-Connection"] <- context.Connection.Id

                    try
                        do! next.Invoke context
                    finally
                        if context.Request.Headers.ContainsKey "Test-Await-Upload" then
                            uploadReturned.Release() |> ignore
                })
        )
        |> ignore

        let invoke
            (principal: PrincipalKey)
            (_: CancellationToken)
            (action: ServiceContext -> Task<Result<RouteReply, IResult>>)
            =
            task {
                let! accepted = action (stub.InvocationContext principal)
                return Ok accepted
            }

        application.MapPost(
            "/api/case.list",
            Func<HttpContext, Task>(fun context ->
                task {
                    match! ApiRoutes.admit configuration context with
                    | Error reason ->
                        do! (RouteSupport.gateFailure context reason).ExecuteAsync context
                    | Ok _ ->
                        match! HttpBody.readRequest Limits.MaximumRequestBytes context with
                        | Error problem ->
                            do! (RouteSupport.inputFailure context problem).ExecuteAsync context
                        | Ok _ ->
                            failtest "An oversized JSON request must never enter the handler."
                })
        )
        |> ignore

        application.MapPost(
            "/api/attachment.upload",
            Func<HttpContext, Task>(
                AttachmentRoutes.handle
                    AttachmentTransfer.Upload
                    configuration
                    HandlerStub.operationId
                    invoke
            )
        )
        |> ignore

        do! application.StartAsync()

        try
            let port = application.Urls |> Seq.exactlyOne |> Uri |> _.Port

            let socket =
                { configuration.Binding with
                    ListenPort = port
                }

            use transport = WebProbeTransport.create socket (Some certificate)
            use client = new HttpClient(transport, BaseAddress = origin)

            let expectedFileLength = 26_214_400
            let digest = "394c345f0b0c63ee652627a62eed069244d35c4d5134e4f07d4eabb51afda47e"
            let partHeader = file ""

            let prefix declared digest =
                manifest (uploadManifest declared digest)
                + partHeader.Substring(0, partHeader.Length - 2)
                |> Encoding.ASCII.GetBytes

            let suffix = Encoding.ASCII.GetBytes("\r\n" + final)

            let frameWithDigest declared length digest =
                let start = prefix declared digest
                let bytes = Array.zeroCreate<byte>(start.Length + length + suffix.Length)
                start.CopyTo(bytes, 0)
                suffix.CopyTo(bytes, start.Length + length)
                bytes

            let frame declared length = frameWithDigest declared length digest

            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 25.)

            let send (body: HttpContent) (expectContinue: bool) =
                task {
                    use request = new HttpRequestMessage(HttpMethod.Post, "/api/attachment.upload")
                    request.Headers.Add("Authorization", "Bearer synthetic-kestrel")
                    request.Headers.Add("ClaimGrind-Contract", ContractIdentity.value)
                    request.Headers.Add("Test-Await-Upload", "true")

                    request.Headers.Add(
                        "ClaimGrind-Installation",
                        HandlerStub.operationId.ToString("D")
                    )

                    request.Headers.ExpectContinue <- Nullable expectContinue

                    body.Headers.ContentType <-
                        MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}")

                    request.Content <- body

                    use! response = client.SendAsync(request, deadline.Token)
                    let! reply = response.Content.ReadAsByteArrayAsync deadline.Token

                    // A client can receive the response while the handler still owns the
                    // transfer permit. Each size case needs to begin with the permit available.
                    do! uploadReturned.WaitAsync deadline.Token
                    return int response.StatusCode, reply
                }

            use request = new HttpRequestMessage(HttpMethod.Post, "/api/case.list")
            request.Headers.Add("Authorization", "Bearer synthetic-kestrel")
            use oversized = new ByteArrayContent(Array.zeroCreate 1_048_576)
            oversized.Headers.ContentType <- MediaTypeHeaderValue.Parse "application/json"
            request.Content <- oversized
            // The front asks before it sends, as every request to this server does.
            request.Headers.ExpectContinue <- Nullable true
            use! refused = client.SendAsync(request, deadline.Token)
            let! reply = refused.Content.ReadAsByteArrayAsync deadline.Token

            Expect.equal
                refused.StatusCode
                HttpStatusCode.RequestEntityTooLarge
                "Complete 1 MiB reply"

            Expect.equal refused.Headers.ConnectionClose (Nullable true) "Refusal closes HTTP/1"
            use json = JsonDocument.Parse reply
            let failure = json.RootElement.GetProperty("hostFailure")
            Expect.equal (failure.GetProperty("code").GetString()) "BODY_TOO_LARGE" "Typed refusal"
            Expect.equal (failure.GetProperty("phase").GetString()) "NOT_STARTED" "No dispatch"

            let earlyRefusal
                version
                ((path: string), size, headers: (string * string) list)
                (status, code, close)
                =
                task {
                    use request = new HttpRequestMessage(HttpMethod.Post, path)
                    request.Version <- version
                    request.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
                    request.Headers.ExpectContinue <- Nullable true
                    use body = new ByteArrayContent(Array.zeroCreate size)

                    body.Headers.ContentType <-
                        MediaTypeHeaderValue.Parse(
                            if path = "/api/case.list" then
                                "application/json"
                            else
                                $"multipart/form-data; boundary={boundary}"
                        )

                    request.Content <- body

                    for name, value in headers do
                        request.Headers.Add(name, value)

                    use! response = client.SendAsync(request, deadline.Token)
                    let! reply = response.Content.ReadAsByteArrayAsync deadline.Token
                    use json = JsonDocument.Parse reply
                    let failure = json.RootElement.GetProperty("hostFailure")

                    Expect.equal response.Version version "Expected HTTP version"
                    Expect.equal (int response.StatusCode) status "Original refusal status"

                    Expect.equal
                        (failure.GetProperty("code").GetString())
                        code
                        "Original refusal code"

                    Expect.equal
                        (failure.GetProperty("phase").GetString())
                        "NOT_STARTED"
                        "No dispatch"

                    Expect.equal
                        response.Headers.ConnectionClose
                        close
                        "Connection close follows the active transport cap and HTTP version"

                    return response.Headers.GetValues("Test-Connection") |> Seq.exactlyOne
                }

            let upload = "/api/attachment.upload"

            let uploadHeaders =
                [
                    "ClaimGrind-Contract", ContractIdentity.value
                    "ClaimGrind-Installation", HandlerStub.operationId.ToString("D")
                ]

            let wrongInstallation =
                [
                    "Authorization", "Bearer synthetic-kestrel"
                    "ClaimGrind-Contract", ContractIdentity.value
                    "ClaimGrind-Installation", "20000000-0000-4000-8000-000000000001"
                ]

            let http11 = HttpVersion.Version11
            let http2 = HttpVersion.Version20
            let close = Nullable true
            let noClose = Nullable<bool>()

            let! _ =
                earlyRefusal http11 ("/api/case.list", 70_000, []) (401, "SESSION_REJECTED", close)

            let! _ =
                earlyRefusal
                    http11
                    (upload, 65_536, uploadHeaders)
                    (401, "SESSION_REJECTED", noClose)

            let! _ =
                earlyRefusal http11 (upload, 70_000, uploadHeaders) (401, "SESSION_REJECTED", close)

            let! _ = earlyRefusal http11 (upload, 70_000, []) (409, "CONTRACT_MISMATCH", close)

            let! _ =
                earlyRefusal
                    http11
                    (upload, 70_000, wrongInstallation)
                    (409, "INSTALLATION_MISMATCH", close)

            let! refusedHttp2 =
                earlyRefusal
                    http2
                    (upload, 70_000, uploadHeaders)
                    (401, "SESSION_REJECTED", noClose)

            let! nextHttp2 =
                earlyRefusal http2 (upload, 16, uploadHeaders) (401, "SESSION_REJECTED", noClose)

            Expect.equal
                nextHttp2
                refusedHttp2
                "The refused HTTP/2 stream leaves its connection usable"

            use chunked = new HttpRequestMessage(HttpMethod.Post, "/api/case.list")
            chunked.Headers.Add("Authorization", "Bearer synthetic-kestrel")
            chunked.Headers.TransferEncodingChunked <- Nullable true

            use payload =
                new StreamContent(new DeferredBody(Task.CompletedTask, Array.zeroCreate 70_000))

            payload.Headers.ContentType <- MediaTypeHeaderValue.Parse "application/json"
            chunked.Content <- payload

            use! chunkedRefusal = client.SendAsync(chunked, deadline.Token)
            let! chunkedReply = chunkedRefusal.Content.ReadAsByteArrayAsync deadline.Token

            Expect.equal
                chunkedRefusal.StatusCode
                HttpStatusCode.RequestEntityTooLarge
                "Chunked overage returns 413"

            Expect.equal
                chunkedRefusal.Headers.ConnectionClose
                (Nullable true)
                "Read-time refusal closes HTTP/1"

            use chunkedJson = JsonDocument.Parse chunkedReply
            let chunkedFailure = chunkedJson.RootElement.GetProperty("hostFailure")

            Expect.equal
                (chunkedFailure.GetProperty("code").GetString())
                "BODY_TOO_LARGE"
                "Typed refusal"

            Expect.equal
                (chunkedFailure.GetProperty("phase").GetString())
                "NOT_STARTED"
                "No dispatch"

            let stream declared length =
                new StreamContent(new DeferredBody(Task.CompletedTask, frame declared length))

            let declaredUpload =
                frameWithDigest
                    "70000"
                    70_000
                    "f51b279903037b37ea1828a1021499995718d38016cad6c0da30962a41be052f"

            let! declaredStatus, declaredReply = send (new ByteArrayContent(declaredUpload)) true

            Expect.equal
                declaredStatus
                503
                "Authorized declared upload passes the initial transport cap"

            match
                Codec.decode Limits.MaximumResponseBytes Api.operationExecute.Output declaredReply
            with
            | Ok(RepresentationReply.Data {
                                              Outcome = ExecuteResult.Failed CoreFault.StoreUnavailable
                                          }) -> ()
            | _ ->
                failtest "A declared upload above the initial transport cap reaches the application"

            let! accepted, acceptedBody = send (stream "26214400" expectedFileLength) false

            Expect.equal
                accepted
                503
                "Real HTTPS Kestrel admits a chunked exact-maximum file to the unavailable test store"

            let result =
                Codec.decode Limits.MaximumResponseBytes Api.operationExecute.Output acceptedBody
                |> Result.defaultWith (string >> failtest)

            match result with
            | RepresentationReply.Data {
                                           Outcome = ExecuteResult.Failed CoreFault.StoreUnavailable
                                       } -> ()
            | _ ->
                failtest
                    "The exact-limit file reaches the application and retains the typed store failure"

            let! fileOver, fileFailure = send (stream "26214400" (expectedFileLength + 1)) false

            Expect.equal
                fileOver
                413
                "One extra streamed file byte crosses the independent file bound"

            Expect.isOk (HostFailureCodecs.decode fileFailure) "Over-file rejection stays typed"

            for declaration, length, expected in
                [
                    "26214401", expectedFileLength + 1, 413
                    "3", expectedFileLength + 1, 413
                    "3", 4, 400
                    "99999999999999999999999999999999", 0, 413
                    "+3", 3, 400
                    "3.0", 3, 400
                    "03", 3, 400
                    "3", 2, 400
                ] do
                let! status, reply = send (stream declaration length) false

                Expect.equal
                    status
                    expected
                    $"Real HTTPS admission for declaration {declaration} and length {length}"

                Expect.isOk (HostFailureCodecs.decode reply) "The failure has a typed host reply"

            let! frameOver, _ = send (new ByteArrayContent(Array.zeroCreate 26_284_573)) true

            Expect.equal
                frameOver
                413
                "A declared frame one byte above the default aggregate limit refuses"
        finally
            application.StopAsync().GetAwaiter().GetResult()
    }

let private uploadOperation caseId (operation: Guid) =
    (uploadManifest 3 abcDigest)
        .Replace("10000000-0000-7000-8000-000000000001", operation.ToString "D")
        .Replace(
            "\"kind\":\"REFERENCE\",\"caseReference\":\"CC-55KW-SSJ4-8HMS-G1BH-73\"",
            "\"kind\":\"ID\",\"caseId\":\"" + CaseId.format caseId + "\""
        )

let private hostTransfer () =
    task {
        let origin = ClaimGrind.TestSupport.TestServerFixture.origin
        let issuer = ClaimGrind.TestSupport.TestServerFixture.oidc.Issuer
        use! database = OidcCoreFixture.createFor issuer.AbsoluteUri "synthetic-human"
        do! database.WaitForFreshBrowserProof()

        let mutable cut = None
        let mutable withholdAcknowledgement = false

        let actorWithWriteCut principal =
            database.Actor principal
            |> Service.mapStore (fun store ->
                { new ClaimGrind.Application.Storage.IStore with
                    member _.KeyAttachment value = store.KeyAttachment value
                    member _.Context operation = store.Context operation
                    member _.Read operation = store.Read operation

                    member _.RecordDisclosure(event, ct) =
                        if withholdAcknowledgement then
                            Task.FromResult(
                                Error ClaimGrind.Application.Storage.StoreFailure.Unavailable
                            )
                        else
                            store.RecordDisclosure(event, ct)

                    member _.Write operation =
                        task {
                            match cut with
                            | Some(arrived: TaskCompletionSource, resume: TaskCompletionSource) ->
                                cut <- None
                                arrived.TrySetResult() |> ignore
                                do! resume.Task
                            | None -> ()

                            return! store.Write operation
                        }
                })

        use host =
            new ClaimGrind.TestSupport.TestServerFixture.Host(
                true,
                forActor = actorWithWriteCut,
                installationId = database.InstallationId,
                sessions = database.Sessions
            )

        use! login =
            host.SendResponse(HttpMethod.Post, "/__test/login?protected=true", None, [])

        Expect.equal login.StatusCode HttpStatusCode.OK "Browser session is admitted"

        use! bootstrap =
            host.SendResponse(
                HttpMethod.Get,
                "/api/session",
                None,
                [ "ClaimGrind-Contract", ContractIdentity.value ]
            )

        let cookies = headerCookies login @ headerCookies bootstrap |> String.concat "; "
        let! bootstrapBytes = bootstrap.Content.ReadAsByteArrayAsync()
        use bootstrapJson = JsonDocument.Parse bootstrapBytes

        let token =
            bootstrapJson.RootElement
                .GetProperty("outcome")
                .GetProperty("data")
                .GetProperty("antiforgeryToken")
                .GetString()
            |> nonNull

        let operation = Guid.Parse "10000000-0000-7000-8000-000000000022"
        let canonicalPreview = uploadOperation database.CaseId operation

        let paddedPreview =
            canonicalPreview.Replace(
                "\"input:attachmentLength\":\"3\"",
                "\"input:attachmentLength\":\"03\"",
                StringComparison.Ordinal
            )

        for preview, expected in [ canonicalPreview, "REVIEWED"; paddedPreview, "REJECTED" ] do
            let! status, raw =
                host.Call("operation.preview", Encoding.UTF8.GetBytes preview, token)

            Expect.equal status 200 "Preview keeps the application reply"
            use response = JsonDocument.Parse raw
            let outcome = response.RootElement.GetProperty("outcome")

            Expect.equal
                (outcome.GetProperty("kind").GetString())
                expected
                "Only the canonical byte count is reviewed"

        let transmit (installation: Guid) (stream: Stream) (cancellation: CancellationToken) =
            task {
                use request = new HttpRequestMessage(HttpMethod.Post, "/api/attachment.upload")
                request.Headers.Host <- origin.Authority
                request.Headers.Add("Origin", origin.GetLeftPart UriPartial.Authority)
                request.Headers.Add("Cookie", cookies)
                request.Headers.Add("X-ClaimGrind-Antiforgery", token)
                request.Headers.Add("ClaimGrind-Contract", ContractIdentity.value)
                request.Headers.Add("ClaimGrind-Installation", installation.ToString("D"))

                use content = new StreamContent(stream)

                content.Headers.ContentType <-
                    MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}")

                request.Content <- content

                use! response = host.Client.SendAsync(request, cancellation)
                let! reply = response.Content.ReadAsByteArrayAsync(cancellation)
                return response.StatusCode, reply
            }

        let encode operation body =
            manifest (uploadOperation database.CaseId operation) + file body + final
            |> Encoding.UTF8.GetBytes

        let upload operation body installation =
            transmit installation (new ChunkedBody(encode operation body)) CancellationToken.None

        let admission = host.Services.GetRequiredService<AttachmentTransferAdmission>()
        let server = host.Services.GetRequiredService<IServer>() :?> TestServer
        let browser = { Cookie = cookies; Token = token }

        let directBody body cancellation =
            directUpload
                server
                browser
                body
                (fun request ->
                    request.Headers["ClaimGrind-Installation"] <-
                        database.InstallationId.ToString("D"))
                cancellation

        let actor =
            PrincipalKey.human issuer.AbsoluteUri "synthetic-human"
            |> Result.defaultWith (string >> failtest)

        let slotAvailable () =
            match admission.TryAcquire actor with
            | Some lease ->
                lease.Dispose()
                true
            | None -> false

        let waitForSlot expected =
            task {
                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                while slotAvailable () <> expected do
                    do! Task.Delay(10, deadline.Token)
            }

        let before = database.EntryCount

        use cancelled = new CancellationTokenSource()

        let withheld =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        use stalledBody = new DeferredBody(withheld.Task, Array.empty)

        let stalled =
            task {
                try
                    let! _ = directBody stalledBody cancelled.Token
                    return false
                with
                | :? OperationCanceledException
                | :? IOException -> return true
            }

        try
            do! stalledBody.ReadStarted.WaitAsync(TimeSpan.FromSeconds 5.)
            Expect.isFalse (slotAvailable ()) "A server-side body read holds the transfer slot"
            let! competing, _ = upload (Guid.CreateVersion7()) "abc" database.InstallationId

            Expect.equal
                competing
                HttpStatusCode.TooManyRequests
                "Same principal cannot start a second transfer"

            let work = host.Services.GetRequiredService<PrincipalAdmission>()

            use writeWait = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
            let! writePermit = work.Acquire(actor, RequestWorkload.Write, writeWait.Token)

            match writePermit with
            | None ->
                failtest
                    "A stalled transfer must leave the same principal's storage write permit available."
            | Some permit -> permit.Dispose()

            let! ordinary, _ = host.Call("context", Encoding.UTF8.GetBytes "{}", token)

            Expect.equal
                ordinary
                200
                "A body waiting on the client leaves ordinary case capacity available"

            let! oversized, _ =
                host.Call("context", Array.zeroCreate (Limits.MaximumRequestBytes + 1), token)

            Expect.equal oversized 413 "Transfer admission leaves the ordinary body limit intact"
        finally
            cancelled.Cancel()

        let! aborted = stalled
        Expect.isTrue aborted "A stalled transfer is cancellable"
        do! waitForSlot true
        Expect.equal database.EntryCount before "A cancelled transfer cannot append"

        let operation = Guid.CreateVersion7()
        let! wrongStatus, _ = upload operation "abc" (Guid.NewGuid())

        Expect.equal
            wrongStatus
            HttpStatusCode.Conflict
            "Installation mismatch is refused before the transfer"

        let uploads = host.Services.GetRequiredService<UploadBudget>()
        let changes = host.Services.GetRequiredService<ChangeBudget>()

        Expect.equal
            (uploads.Retained, changes.Retained)
            (0, 0)
            "Cancelled, competing and misdirected uploads are not charged"

        let! mismatchStatus, mismatchBytes = upload operation "xyz" database.InstallationId

        Expect.equal
            (uploads.Retained, changes.Retained)
            (1, 1)
            "An executed upload is charged as an upload and as a change"

        // The body declared no length. Charged the largest upload, the budget would need 35 seconds
        // to hold this again.
        Expect.equal
            (uploads.SecondsUntil(actor, 293_649_856L))
            None
            "The charge is the file's bytes, not the largest upload"

        Expect.equal
            mismatchStatus
            HttpStatusCode.OK
            "A complete transfer with a wrong digest returns a typed refusal"

        let decode expectedOperation bytes =
            match Codec.decode Limits.MaximumResponseBytes Api.operationExecute.Output bytes with
            | Ok(RepresentationReply.Data reply) ->
                Expect.equal
                    reply.OperationId
                    expectedOperation
                    "Multipart shares the operation identity echo"

                reply.Outcome
            | _ -> failtest "Expected a represented execute reply."

        match decode operation mismatchBytes with
        | ExecuteResult.Rejected(Refusal.InvalidInput _) -> ()
        | result -> failtestf "Digest mismatch was not rejected: %A" result

        Expect.equal database.EntryCount before "A refused transfer cannot append"

        let blockedOperation = Guid.CreateVersion7()

        let blockedManifest =
            (uploadOperation database.CaseId blockedOperation)
                .Replace("Arrival Photo.jpg", "Arrival.exe")

        let blockedFrame =
            manifest blockedManifest + file "abc" + final |> Encoding.UTF8.GetBytes

        let! blockedStatus, blockedBytes =
            transmit database.InstallationId (new ChunkedBody(blockedFrame)) CancellationToken.None

        Expect.equal
            blockedStatus
            HttpStatusCode.OK
            "Filename policy is not a multipart framing failure"

        Expect.equal
            (decode blockedOperation blockedBytes)
            (ExecuteResult.Rejected(
                Refusal.invalidInput (InputTarget.AttachmentName, Violation.AttachmentTypeRefused)
            ))
            "A blocked name reaches the authorized execution decision"

        Expect.equal database.EntryCount before "A blocked filename cannot append"

        let release =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        use slowDeadline = new CancellationTokenSource(TimeSpan.FromSeconds 35.)

        use slowBody = new DeferredBody(release.Task, encode operation "abc")
        let slowUpload = directBody slowBody slowDeadline.Token

        try
            do! slowBody.ReadStarted.WaitAsync(TimeSpan.FromSeconds 5.)
            do! Task.Delay(TimeSpan.FromSeconds 21., slowDeadline.Token)

            Expect.isFalse
                (slotAvailable ())
                "The transfer survives the ordinary transfer deadlines"
        finally
            release.TrySetResult() |> ignore

        let! completed = slowUpload
        use responseBody = completed.Response.Body
        use output = new MemoryStream()
        do! responseBody.CopyToAsync(output, slowDeadline.Token)

        Expect.equal
            completed.Response.StatusCode
            200
            "Complete authenticated multipart is admitted within its own deadline"

        match decode operation (output.ToArray()) with
        | ExecuteResult.Accepted _ -> ()
        | result -> failtestf "Expected upload acceptance: %A" result

        do! waitForSlot true
        let! _, replay = upload operation "abc" database.InstallationId

        match decode operation replay with
        | ExecuteResult.AlreadyAccepted _ -> ()
        | result -> failtestf "Expected repeat upload to replay: %A" result

        Expect.equal database.EntryCount (before + 1) "Retries record one operation"

        let disconnectedOperation = Guid.CreateVersion7()

        let arrived =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let resume =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let differentBytes = "xyz"

        let differentDigest =
            Encoding.UTF8.GetBytes differentBytes
            |> System.Security.Cryptography.SHA256.HashData
            |> Convert.ToHexStringLower

        let disconnectedFrame =
            manifest (
                (uploadOperation database.CaseId disconnectedOperation)
                    .Replace("Arrival Photo.jpg", "Second Photo.jpg")
                    .Replace(abcDigest, differentDigest)
            )
            + file differentBytes
            + final
            |> Encoding.UTF8.GetBytes

        use disconnected = new CancellationTokenSource()
        cut <- Some(arrived, resume)
        host.ClearLog()

        let inFlight =
            transmit database.InstallationId (new ChunkedBody(disconnectedFrame)) disconnected.Token

        try
            do! arrived.Task.WaitAsync(TimeSpan.FromSeconds 5.)
            disconnected.Cancel()
        finally
            resume.TrySetResult() |> ignore

        try
            let! _ = inFlight
            failtest "A disconnected client did not receive a normal response."
        with :? OperationCanceledException ->
            ()

        do! waitForSlot true

        Expect.equal
            database.EntryCount
            (before + 2)
            "An upload already dispatched can settle after disconnect"

        use settlementLogDeadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

        while not (host.Log.Contains "\"outcome\":\"ACCEPTED\"") do
            do! Task.Delay(10, settlementLogDeadline.Token)

        Expect.stringContains
            host.Log
            "\"outcome\":\"ACCEPTED\""
            "The host records settlement before attempting delivery"


        let selector =
            AttachmentTransport.request.Write
                {
                    Target = CaseSelector.Id database.CaseId
                    AttachmentId = AttachmentId.create operation |> Option.get
                }
            |> WireWriter.bytes

        use! response = host.CallResponse("attachment.download", selector, token)
        let! saved = response.Content.ReadAsByteArrayAsync()
        Expect.equal response.StatusCode HttpStatusCode.OK "Complete byte read"

        Expect.equal
            ((nonNull response.Content.Headers.ContentType).MediaType)
            "application/octet-stream"
            "Verified media"

        Expect.sequenceEqual saved [ 97uy; 98uy; 99uy ] "Protected download preserves exact bytes"

        let png =
            Convert.FromBase64String
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg=="

        let pictured = Guid.CreateVersion7()

        let pictureManifest =
            (uploadOperation database.CaseId pictured)
                .Replace("Arrival Photo.jpg", "Picture.png")
                .Replace(
                    "\"input:attachmentLength\":\"3\"",
                    $"\"input:attachmentLength\":\"{png.Length}\""
                )
                .Replace(
                    abcDigest,
                    png |> System.Security.Cryptography.SHA256.HashData |> Convert.ToHexStringLower
                )

        let pictureFrame =
            let empty = file ""
            let start = empty.Length - 2

            Array.concat
                [
                    Encoding.UTF8.GetBytes(manifest pictureManifest + empty.Substring(0, start))
                    png
                    Encoding.UTF8.GetBytes("\r\n" + final)
                ]

        let! _, picture =
            transmit database.InstallationId (new ChunkedBody(pictureFrame)) CancellationToken.None

        match decode pictured picture with
        | ExecuteResult.Accepted _ -> ()
        | result -> failtestf "Expected the picture to be accepted: %A" result

        let pictureSelector =
            fileSelector database.CaseId (AttachmentId.create pictured |> Option.get)

        for path, request in
            [
                "/api/attachment.download", selector
                "/api/attachment.preview", pictureSelector
            ] do
            use body = new ChunkedBody(request)

            let! outcome =
                placeAtStart host "synthetic-human" browser body (fun request ->
                    readRequest path request

                    request.Headers["ClaimGrind-Installation"] <-
                        database.InstallationId.ToString("D"))

            Expect.equal
                outcome
                (200, true, Some false)
                (path + " keeps its place while the file is written")

            do! waitForSlot true

        withholdAcknowledgement <- true
        use! denied = host.CallResponse("attachment.download", selector, token)
        withholdAcknowledgement <- false
        let! withheldBytes = denied.Content.ReadAsByteArrayAsync()

        Expect.equal
            denied.StatusCode
            HttpStatusCode.ServiceUnavailable
            "Storage loss after actor admission is a typed 503"

        Expect.equal
            (Codec.decode Limits.MaximumResponseBytes AttachmentTransport.failure withheldBytes)
            (Ok(AttachmentTransferFailure.Failed CoreFault.StoreUnavailable))
            "Missing acknowledgement withholds protected bytes"

        use! preview = host.CallResponse("attachment.preview", selector, token)
        let! previewBytes = preview.Content.ReadAsByteArrayAsync()

        Expect.equal
            ((nonNull preview.Content.Headers.ContentType).MediaType)
            "application/json"
            "Unavailable preview remains a typed refusal"

        match Codec.decode Limits.MaximumResponseBytes AttachmentTransport.failure previewBytes with
        | Ok(AttachmentTransferFailure.Rejected rejection) ->
            Expect.equal
                (DiagnosticCodecs.code rejection.Diagnostic)
                "ATTACHMENT_PREVIEW_UNAVAILABLE"
                "Preview refusal has its own Core wording"
        | other -> failtestf "Expected preview-unavailable refusal: %A" other
    }

[<Tests>]
let tests =
    testList
        "attachment transfer"
        [
            testCaseTask
                "authenticated multipart, upload replay and binary content use real storage"
                hostTransfer
            testCaseTask
                "admits exactly one manifest and file with complete streaming framing"
                valid
            testCaseTask "rejects invalid parts, lengths and terminal framing" invalid
            testCase "bounds recognized multipart headers and requires identity encoding" headers
            testCaseTask
                "rejects absent, duplicated and combined antiforgery headers before framework fallback"
                csrf
            testCase "reserves the whole process transfer budget without queuing" reserves
            testCaseTask
                "refuses an upload over its principal's byte budget before reading it"
                uploadBudget
            testCaseTask
                "protected upload refuses invalid admission with zero body reads"
                protectedIngress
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
            testCaseTask "delivers exact bytes with complete-object HTTP headers" delivery
            testCaseTask
                "ephemeral HTTPS Kestrel admits exact-max chunked payload and rejects over limits"
                maximumKestrelFrame
            testCaseTask
                "a declared length over the limit is refused without reading the body"
                oversizedUnread
            testTask "no declared route succeeds before it reads its body" {
                do! bodiesReadBeforeSuccess ()
            }
            testCaseTask
                "application shutdown replies 503 before dispatch during multipart body read"
                (shutdownBody true)
            testCaseTask
                "application shutdown replies 503 before dispatch during JSON body read"
                (shutdownBody false)
        ]
