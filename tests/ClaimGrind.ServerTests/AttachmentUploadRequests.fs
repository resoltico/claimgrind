/// Uploads as a signed-in browser sends them: their frames, slow bodies and headers, and how
/// each one ended.
module internal ClaimGrind.ServerTests.AttachmentUploadRequests

open System
open System.IO
open System.Net
open System.Net.Http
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
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection

let boundary = "claimgrind-test-boundary"

let uploadManifest length digest =
    $"""{{"operationId":"10000000-0000-7000-8000-000000000001","task":"attachment.add","binding":{{"kind":"ATTACHMENT","target":{{"kind":"REFERENCE","caseReference":"CC-55KW-SSJ4-8HMS-G1BH-73"}}}},"inputs":{{"input:attachmentName":"Arrival Photo.jpg","input:attachmentLength":"{length}","input:attachmentDigest":"{digest}"}}}}"""

let abcDigest = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"

let part name filename media extra value =
    $"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"; filename=\"{filename}\"\r\nContent-Type: {media}\r\n{extra}\r\n{value}\r\n"

let manifest value =
    part "manifest" "manifest.json" "application/json; charset=utf-8" "" value

let file value =
    part "file" "payload.bin" "application/octet-stream" "" value

let final = $"--{boundary}--\r\n"

/// Simulate a small-chunk non-seekable body with no declared Content-Length.
type ChunkedBody(bytes: byte array) =
    inherit MemoryStream(bytes)
    override _.CanSeek = false

    override this.ReadAsync(buffer: Memory<byte>, token) =
        base.ReadAsync(buffer.Slice(0, min buffer.Length 7), token)

/// A streaming upload whose client controls when its bytes become available.
type DeferredBody(release: Task, bytes: byte array) =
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
type PausingBody(first: byte array, release: Task) =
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

let headerCookies (response: HttpResponseMessage) =
    match response.Headers.TryGetValues "Set-Cookie" with
    | true, values -> nonNull values |> Seq.map (fun value -> value.Split(';', 2)[0]) |> Seq.toList
    | _ -> []

type BrowserTransfer = { Cookie: string; Token: string }

let browserTransfer (host: TestServerFixture.Host) subject =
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

let directUpload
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

let transferKey subject =
    PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri subject
    |> Result.defaultWith (string >> failtest)

/// Only a transfer that was carried out names its installation in the reply.
let carriedOut (response: HttpResponse) =
    response.Headers.ContainsKey "ClaimGrind-Installation"

/// A transfer's status, whether it was carried out, and whether its person's transfer place is free at
/// the moment the reply starts.
let placeAtStart (host: TestServerFixture.Host) subject browser body change =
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

let completeFrame =
    manifest (uploadManifest 3 abcDigest) + file "abc" + final
    |> Encoding.UTF8.GetBytes

let readRequest (path: string) (request: HttpRequest) =
    request.Path <- PathString path
    request.ContentType <- "application/json"

let fileSelector caseId attachmentId =
    AttachmentTransport.request.Write
        {
            Target = CaseSelector.Id caseId
            AttachmentId = attachmentId
        }
    |> WireWriter.bytes
