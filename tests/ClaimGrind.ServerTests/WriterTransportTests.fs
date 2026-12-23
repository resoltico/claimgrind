module ClaimGrind.ServerTests.WriterTransportTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open ClaimGrind.Server
open ClaimGrind.Wire

[<DllImport("libc", EntryPoint = "geteuid")>]
extern uint32 private effectiveUserId()

[<DllImport("libc", EntryPoint = "getegid")>]
extern uint32 private effectiveGroupId()

/// This test process as the writer's admitted peer.
let private self () : PeerCredentials =
    {
        User = effectiveUserId ()
        Group = effectiveGroupId ()
    }

let private origin = Uri "https://claimgrind.example.test:8443/"

/// An upload body that keeps arriving, slowly, until its connection closes.
type private Dripping() =
    inherit HttpContent()

    let send (stream: Stream) (token: Threading.CancellationToken) =
        task {
            let chunk = Array.zeroCreate<byte> 1024

            while not token.IsCancellationRequested do
                do! stream.WriteAsync(chunk, token)
                do! stream.FlushAsync token
                do! Task.Delay(100, token)
        }
        :> Task

    override _.TryComputeLength(length) =
        length <- 0L
        false

    override _.SerializeToStreamAsync(stream, _) =
        send stream Threading.CancellationToken.None

    override _.SerializeToStreamAsync(stream, _, token) = send stream token

/// A writer stand-in behind the production listener guard and request facts; it echoes what
/// the writer pipeline observes.
let private startWriter
    (socket: string)
    (peer: PeerCredentials)
    (sink: TextWriter)
    (served: int ref)
    =
    task {
        let builder = WebApplication.CreateBuilder()
        builder.Logging.ClearProviders() |> ignore

        builder.WebHost.ConfigureKestrel(fun options ->
            options.Limits.MaxRequestHeadersTotalSize <- WriterTransport.writerHeaderBytes

            options.ListenUnixSocket(
                socket,
                fun listen -> listen.Use(WriterTransport.admitPeer sink peer) |> ignore
            ))
        |> ignore

        let application = builder.Build()

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(WriterTransport.requestFacts origin)
        )
        |> ignore

        application.Use(Func<HttpContext, RequestDelegate, Task>(WriterTransport.exactTarget))
        |> ignore

        application.Run(fun context ->
            task {
                served.Value <- served.Value + 1
                let request = context.Request

                match request.Path.Value with
                | "/signin-oidc" ->
                    // The writer's refused-callback reply: a marker and no document.
                    context.Response.StatusCode <- 401
                    context.Response.Headers[AuthMiddleware.RecoveryDocumentHeader] <- "sign-in"
                    context.Response.Headers["Referrer-Policy"] <- "no-referrer"
                    context.Response.Headers.CacheControl <- "no-store, max-age=0"
                    context.Response.ContentLength <- Nullable 0L
                | "/api/refused" ->
                    context.Response.StatusCode <- 409
                    context.Response.ContentType <- "application/json"
                    do! context.Response.WriteAsync """{"outcome":{"kind":"REFUSED"}}"""
                | "/api/cut" ->
                    // The writer stops part-way through an ordinary reply, as when it exits.
                    context.Response.ContentType <- "text/csv"
                    context.Response.ContentLength <- Nullable 1_048_576L
                    do! context.Response.Body.WriteAsync(Array.zeroCreate<byte> 4096)
                    do! context.Response.Body.FlushAsync()
                    // A flush reaches Kestrel's output pipe, not yet the socket; an immediate abort
                    // would discard the reply before the front received its headers.
                    do! Task.Delay 300
                    context.Abort()
                | "/api/challenge" ->
                    context.Response.StatusCode <- 401
                    context.Response.Headers.WWWAuthenticate <- "Bearer error=\"invalid_token\""
                    context.Response.Headers.Vary <- "Authorization"
                | path when
                    path = AttachmentTransport.uploadPath
                    || path = AttachmentTransport.downloadPath
                    ->
                    // The writer ends a transfer at its own deadline, given in milliseconds, by
                    // closing its connection: an upload while its body still arrives, a download
                    // part-way through its reply.
                    let closeAfter =
                        TimeSpan.FromMilliseconds(float (string request.Query["close"]))

                    if path = AttachmentTransport.downloadPath then
                        context.Response.ContentType <- AttachmentTransport.downloadMediaType
                        context.Response.ContentLength <- Nullable 1_048_576L
                        do! context.Response.Body.WriteAsync(Array.zeroCreate<byte> 4096)
                        do! context.Response.Body.FlushAsync()
                        do! Task.Delay closeAfter
                    else
                        let reading = request.Body.CopyToAsync Stream.Null
                        let! _ = Task.WhenAny(reading, Task.Delay closeAfter)
                        ()

                    context.Abort()
                | _ ->
                    use body = new MemoryStream()
                    do! request.Body.CopyToAsync body

                    context.Response.Headers["Set-Cookie"] <-
                        "__Host-ClaimGrindSession=synthetic; Secure"

                    context.Response.Headers["ClaimGrind-Installation"] <- "synthetic-installation"
                    context.Response.Headers["X-Writer-Internal"] <- "withheld"
                    context.Response.Headers.CacheControl <- "no-store, no-transform, max-age=0"
                    context.Response.ContentType <- "application/json"

                    do!
                        context.Response.WriteAsJsonAsync
                            {|
                                target = RequestTarget.raw context
                                bodyLength = body.Length
                                scheme = request.Scheme
                                host = request.Host.Value
                                client = string context.Connection.RemoteIpAddress
                                headers =
                                    request.Headers.Keys
                                    |> Seq.map (fun name -> name.ToLowerInvariant())
                                    |> Seq.sort
                                    |> Seq.toArray
                                // Each header's field lines, as the writer's checks read them.
                                lines =
                                    request.Headers
                                    |> Seq.map (fun pair ->
                                        pair.Key.ToLowerInvariant(),
                                        pair.Value.ToArray() |> Array.map string)
                                    |> dict
                                forwarded =
                                    WriterTransport.forwardedRequestId context |> Option.toObj
                            |}
            }
            :> Task)

        do! application.StartAsync()
        return application
    }

let private recoveryDocument = "<!doctype html><title>Synthetic recovery</title>"B

/// The front over the test server, or over Kestrel on loopback with a body limit and protocol.
let private startFrontWithin
    (transferDeadline: TimeSpan)
    (log: TextWriter)
    (socket: string)
    (kestrel: (int64 * Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols) option)
    =
    task {
        let builder = WebApplication.CreateBuilder()
        builder.Logging.ClearProviders() |> ignore

        match kestrel with
        | None -> builder.WebHost.UseTestServer() |> ignore
        | Some(limit, protocols) ->
            builder.WebHost.ConfigureKestrel(fun options ->
                options.Limits.MaxRequestBodySize <- Nullable limit
                options.Limits.MaxRequestHeadersTotalSize <- WriterTransport.frontHeaderBytes
                options.Listen(IPAddress.Loopback, 0, fun listen -> listen.Protocols <- protocols))
            |> ignore

        let application = builder.Build()
        let client = new WriterTransport.Client(socket)

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(fun context next ->
                HttpHeaders.register origin context
                next.Invoke context)
        )
        |> ignore

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(fun context next ->
                // The front's connection gate admitted this peer.
                context.Connection.RemoteIpAddress <- IPAddress.Parse "192.0.2.10"
                next.Invoke context)
        )
        |> ignore

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(
                RequestLog.middlewareWith RequestLog.Upstream.Edge (fun _ -> None) log
            )
        )
        |> ignore

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(
                RouteSupport.handleFailures log Threading.CancellationToken.None
            )
        )
        |> ignore

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(
                WriterTransport.relayWithin transferDeadline client recoveryDocument
            )
        )
        |> ignore

        application.Run(fun context ->
            context.Response.StatusCode <- 418
            Task.CompletedTask)

        do! application.StartAsync()
        return application, client
    }

let private startFrontWith socket kestrel =
    startFrontWithin AdmissionPolicy.attachmentTransferDeadline TextWriter.Null socket kestrel

let private http1 = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1
let private http2 = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2

let private withPairOn kestrel peer (action: HttpClient -> StringWriter -> int ref -> Task<unit>) =
    task {
        let directory = Directory.CreateTempSubdirectory "cgw-"
        let socket = Path.Combine(directory.FullName, "writer.sock")
        use sink = new StringWriter()
        let served = ref 0

        try
            let! writer = startWriter socket peer sink served
            let! front, client = startFrontWith socket kestrel

            try
                use http =
                    match kestrel with
                    | None ->
                        let http = front.GetTestClient()
                        http.BaseAddress <- origin
                        http
                    | Some _ -> new HttpClient(BaseAddress = Uri(Seq.head front.Urls))

                do! action http sink served
            finally
                (client :> IDisposable).Dispose()
                front.StopAsync().GetAwaiter().GetResult()
                writer.StopAsync().GetAwaiter().GetResult()
                (front :> IDisposable).Dispose()
                (writer :> IDisposable).Dispose()
        finally
            directory.Delete true
    }

let private withPair peer action = withPairOn None peer action

/// A writer and a front over loopback Kestrel, with the front's transfer deadline and a reader of
/// its log.
let private withTransferPair
    (transferDeadline: TimeSpan)
    (action: HttpClient -> (unit -> string) -> Task<unit>)
    =
    task {
        let directory = Directory.CreateTempSubdirectory "cgw-"
        let socket = Path.Combine(directory.FullName, "writer.sock")
        use sink = new StringWriter()
        use log = new StringWriter()
        let logged = TextWriter.Synchronized log

        try
            let! writer = startWriter socket (self ()) sink (ref 0)

            let! front, client =
                startFrontWithin
                    transferDeadline
                    logged
                    socket
                    (Some(int64 Limits.MaximumRequestBytes, http1))

            try
                use http = new HttpClient(BaseAddress = Uri(Seq.head front.Urls))
                do! action http (fun () -> lock logged (fun () -> string log))
            finally
                (client :> IDisposable).Dispose()
                front.StopAsync().GetAwaiter().GetResult()
                writer.StopAsync().GetAwaiter().GetResult()
                (front :> IDisposable).Dispose()
                (writer :> IDisposable).Dispose()
        finally
            directory.Delete true
    }

/// The front's request-log entry for the one request, once the front has written it.
let private loggedEntry (log: unit -> string) =
    task {
        let read () =
            log().Split('\n')
            |> Array.filter (fun line -> line.StartsWith "{" && line.Contains "\"delivery\"")
            |> Array.map (fun line -> JsonDocument.Parse(line).RootElement.Clone())
            |> Array.tryLast

        let mutable entry = read ()
        let mutable attempts = 0

        while entry.IsNone && attempts < 50 do
            do! Task.Delay 100
            attempts <- attempts + 1
            entry <- read ()

        return
            match entry with
            | Some value -> value
            | None -> failtest "The front logged the request"
    }

let private interruption (entry: JsonElement) =
    match entry.GetProperty("interruption").ValueKind with
    | JsonValueKind.String -> Some(entry.GetProperty("interruption").GetString() |> nonNull)
    | _ -> None

/// Production pairs the writer's deadline with the front's: the front's clock starts first, so a
/// transfer open at the deadline is interrupted for its client rather than reported unconfirmed.
let private uploadPastDeadline =
    testTask "an upload still open at the transfer deadline closes the client's connection" {
        do!
            withTransferPair (TimeSpan.FromSeconds 1.) (fun http log ->
                task {
                    use content = new Dripping()
                    let began = Diagnostics.Stopwatch.GetTimestamp()

                    let! outcome =
                        task {
                            try
                                use! response =
                                    http.PostAsync(
                                        AttachmentTransport.uploadPath + "?close=1000",
                                        content
                                    )

                                return Ok(int response.StatusCode)
                            with :? HttpRequestException as error ->
                                return Error error
                        }

                    Expect.isError outcome "The client sees its connection closed, not a reply"
                    let elapsed = Diagnostics.Stopwatch.GetElapsedTime began
                    Expect.isGreaterThanOrEqual elapsed (TimeSpan.FromSeconds 1.) "At the deadline"
                    let! entry = loggedEntry log

                    Expect.equal
                        (interruption entry)
                        (Some "TransferDeadline")
                        ("The front's record: " + string entry)

                    Expect.isFalse
                        ((log ()).Contains "\"kind\":\"exception\"")
                        "No unexpected failure"
                })
    }

/// The control: a writer that closes before the deadline, here once it has the whole body, leaves
/// the outcome unconfirmed.
let private uploadClosedEarly =
    testTask "an upload whose writer closes before the transfer deadline is unconfirmed" {
        do!
            withTransferPair (TimeSpan.FromSeconds 30.) (fun http _ ->
                task {
                    use content = new ByteArrayContent(Array.zeroCreate<byte> 4096)

                    use! response =
                        http.PostAsync(AttachmentTransport.uploadPath + "?close=30000", content)

                    let! body = response.Content.ReadAsStringAsync()
                    Expect.equal (int response.StatusCode) 500 body
                    Expect.stringContains body "STARTED_UNCONFIRMED" "The declared phase"
                })
    }

let private downloadPastDeadline =
    testTask "a download still sending at the transfer deadline is recorded as interrupted there" {
        do!
            withTransferPair (TimeSpan.FromSeconds 1.) (fun http log ->
                task {
                    use request =
                        new HttpRequestMessage(
                            HttpMethod.Post,
                            AttachmentTransport.downloadPath + "?close=1000"
                        )

                    use! response =
                        http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)

                    Expect.equal (int response.StatusCode) 200 "The writer's reply started"

                    let! read =
                        task {
                            try
                                let! bytes = response.Content.ReadAsByteArrayAsync()
                                return Ok bytes.Length
                            with
                            | :? HttpRequestException
                            | :? IOException as error -> return Error error
                        }

                    Expect.isError read "The client's download is cut short"
                    let! entry = loggedEntry log

                    Expect.equal
                        (interruption entry)
                        (Some "TransferDeadline")
                        ("The front's record: " + string entry)

                    Expect.isFalse
                        ((log ()).Contains "\"kind\":\"exception\"")
                        "No unexpected failure"
                })
    }

let private outcome (entry: JsonElement) =
    entry.GetProperty("outcome").GetString()

/// The writer's record classifies a reply; the front's record says only that the writer gave it.
let private relayedReplies =
    testTask "the front records every reply the writer gave as relayed, with its status" {
        do!
            withTransferPair (TimeSpan.FromSeconds 30.) (fun http log ->
                task {
                    use! refused = http.GetAsync "/api/refused"

                    Expect.equal
                        (int refused.StatusCode)
                        409
                        "The writer's refusal reaches the client"

                    let! entry = loggedEntry log
                    Expect.equal (outcome entry) "RELAYED" "The front's record of a refusal"
                    Expect.equal (entry.GetProperty("status").GetInt32()) 409 "With its status"
                    Expect.equal (interruption entry) None "Delivered whole"
                })
    }

/// A writer that stops part-way through an ordinary reply interrupts it for the client, which the
/// front records as such rather than as an unexpected failure.
let private writerCutsReply =
    testTask "a reply the writer stops sending is recorded as interrupted by the writer" {
        do!
            withTransferPair (TimeSpan.FromSeconds 30.) (fun http log ->
                task {
                    let! read =
                        task {
                            try
                                use! response = http.GetAsync "/api/cut"
                                let! bytes = response.Content.ReadAsByteArrayAsync()
                                return Ok(int response.StatusCode, bytes.Length)
                            with
                            | :? HttpRequestException
                            | :? IOException as error -> return Error error
                        }

                    Expect.isError read "The client's reply is cut short"
                    let! entry = loggedEntry log
                    Expect.equal (outcome entry) "RELAYED" "The writer gave the reply"

                    Expect.equal
                        (interruption entry)
                        (Some "WriterInterrupted")
                        "The front's record"

                    Expect.isFalse
                        ((log ()).Contains "\"kind\":\"exception\"")
                        "No unexpected failure"
                })
    }

let private refusedCallback =
    testTask "the front renders its recovery document for the writer's refused callback" {
        do!
            withPair (self ()) (fun http _ served ->
                task {
                    use! response = http.GetAsync "/signin-oidc?error=access_denied"
                    let! body = response.Content.ReadAsByteArrayAsync()

                    Expect.equal (int response.StatusCode) 401 "The writer's refusal status"
                    Expect.equal served.Value 1 "The writer decided the callback"
                    Expect.equal body recoveryDocument "The front's own recovery document"

                    Expect.equal
                        (string response.Content.Headers.ContentType)
                        "text/html; charset=utf-8"
                        "An HTML document"

                    Expect.isTrue (nonNull response.Headers.CacheControl).NoStore "Not cached"

                    Expect.isFalse
                        (response.Headers.Contains AuthMiddleware.RecoveryDocumentHeader)
                        "The marker stays between writer and front"
                })
    }

let private challenge =
    testTask "the writer's authentication challenge and variance reach the client" {
        do!
            withPair (self ()) (fun http _ _ ->
                task {
                    use! response = http.GetAsync "/api/challenge"
                    Expect.equal (int response.StatusCode) 401 "The writer's status"

                    Expect.equal
                        (string response.Headers.WwwAuthenticate)
                        "Bearer error=\"invalid_token\""
                        "The bearer challenge"

                    Expect.contains response.Headers.Vary "Authorization" "The variance"
                })
    }

let private oversizedBody =
    testTask "a body over the front's limit is refused as too large, not as a host failure" {
        do!
            withPairOn
                (Some(int64 Limits.MaximumRequestBytes, http1))
                (self ())
                (fun http _ served ->
                    task {
                        use content =
                            new ByteArrayContent(
                                Array.zeroCreate<byte>(Limits.MaximumRequestBytes + 1)
                            )

                        content.Headers.ContentType <-
                            Headers.MediaTypeHeaderValue "application/json"

                        use! response = http.PostAsync("/api/echo", content)
                        let! body = response.Content.ReadAsStringAsync()

                        Expect.equal (int response.StatusCode) 413 body
                        Expect.stringContains body "BODY_TOO_LARGE" "The declared refusal"

                        Expect.equal
                            served.Value
                            0
                            "The front refuses a declared length over the route's ceiling"
                    })
    }

/// Kestrel counts HTTP/1 chunk syntax toward its body limit, so the front leaves a chunked
/// body to the writer, which counts the entity bytes.
let private chunkedBodyAtLimit =
    testTask "a chunked body of the request limit reaches the writer whole" {
        do!
            withPairOn
                (Some(int64 Limits.MaximumRequestBytes, http1))
                (self ())
                (fun http _ served ->
                    task {
                        let body = Array.create Limits.MaximumRequestBytes (byte ' ')
                        use content = new StreamContent(new MemoryStream(body))

                        content.Headers.ContentType <-
                            Headers.MediaTypeHeaderValue "application/json"

                        use request =
                            new HttpRequestMessage(HttpMethod.Post, "/api/echo", Content = content)

                        request.Headers.TransferEncodingChunked <- Nullable true
                        use! response = http.SendAsync request
                        let! reply = response.Content.ReadAsStringAsync()

                        Expect.equal (int response.StatusCode) 200 reply
                        Expect.equal served.Value 1 "The writer served it"
                        use document = JsonDocument.Parse reply

                        Expect.equal
                            (document.RootElement.GetProperty("bodyLength").GetInt64())
                            (int64 Limits.MaximumRequestBytes)
                            "Every entity byte"
                    })
    }

/// Bytes on the wire, because an HTTP client normalizes what it sends.
let private rawExchange (address: Uri) (request: string) =
    task {
        use client = new TcpClient()
        do! client.ConnectAsync(address.Host, address.Port)
        use stream = client.GetStream()
        do! stream.WriteAsync(ReadOnlyMemory(Text.Encoding.Latin1.GetBytes request))
        use reader = new StreamReader(stream, Text.Encoding.Latin1)
        return! reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds 10.)
    }

let private targetsAsSent =
    testTask "a target reaches the writer as sent, and the writer refuses one it would normalize" {
        do!
            withPairOn (Some(1024L, http1)) (self ()) (fun http _ served ->
                task {
                    let get target =
                        rawExchange
                            (nonNull http.BaseAddress)
                            $"GET {target} HTTP/1.1\r\nHost: front\r\nConnection: close\r\n\r\n"

                    let exact = "/api/echo?x=%2e%2e&y=%252e&z=/../a"
                    let! reply = get exact
                    let start, finish = reply.IndexOf '{', reply.LastIndexOf '}'
                    use document = JsonDocument.Parse(reply.Substring(start, finish - start + 1))

                    Expect.equal
                        (document.RootElement.GetProperty("target").GetString())
                        exact
                        "The query keeps its escapes and dot segments"

                    Expect.equal served.Value 1 "The exact path is served"

                    for target in
                        [
                            "/api/%252e%252e/health/ready"
                            "/api/%65cho"
                            "/x/../api/echo"
                            "http://front/api/echo"
                            "/api/echo?x=\ty"
                        ] do
                        let! reply = get target
                        Expect.stringStarts reply "HTTP/1.1 404" target
                        Expect.stringContains reply "ENDPOINT_MISSING" target

                    Expect.equal served.Value 1 "No normalized target is served"
                })
    }

/// The writer decides a header sent as several field lines (DUPLICATE) apart from one invalid
/// value, so it must see the lines the client sent, empty ones included.
let private fieldLinesAsSent =
    testTask "a header sent as several field lines reaches the writer as those lines" {
        do!
            withPairOn (Some(65536L, http1)) (self ()) (fun http _ _ ->
                task {
                    let headers =
                        [
                            "ClaimGrind-Representation", "DATA", "HUMAN"
                            "ClaimGrind-Installation",
                            "00000000-0000-4000-8000-000000000001",
                            "00000000-0000-4000-8000-000000000002"
                            "ClaimGrind-Contract", "a", "b"
                            "Authorization", "Bearer a", "Bearer b"
                            "Cookie", "a=1", "b=2"
                            "Accept", "application/json", "text/html"
                            "Accept-Language", "en", "lv"
                            "Origin",
                            "https://claimgrind.example.test:8443",
                            "https://other.example"
                            "Sec-Fetch-Site", "same-origin", "cross-site"
                            "X-ClaimGrind-Antiforgery", "a", "b"
                        ]

                    for name, first, second in headers do
                        for lines in
                            [
                                [ first; first ]
                                [ first; second ]
                                [ ""; first ]
                                [ first; "" ]
                                [ first ]
                            ] do
                            let fields =
                                lines
                                |> List.map (fun value -> $"{name}: {value}\r\n")
                                |> String.concat ""

                            let! reply =
                                rawExchange
                                    (nonNull http.BaseAddress)
                                    $"GET /api/echo HTTP/1.1\r\nHost: front\r\n{fields}Connection: close\r\n\r\n"

                            let start, finish = reply.IndexOf '{', reply.LastIndexOf '}'
                            Expect.isGreaterThan start -1 $"{name} {lines}: {reply}"

                            use document =
                                JsonDocument.Parse(reply.Substring(start, finish - start + 1))

                            let mutable seen = Unchecked.defaultof<JsonElement>

                            Expect.isTrue
                                (document.RootElement
                                    .GetProperty("lines")
                                    .TryGetProperty(name.ToLowerInvariant(), &seen))
                                $"{name} {lines} reaches the writer"

                            Expect.equal
                                (seen.EnumerateArray()
                                 |> Seq.map (fun value -> value.GetString() |> Option.ofObj)
                                 |> Seq.toList)
                                (lines |> List.map Some)
                                $"{name} keeps its field lines {lines}"

                            Expect.isFalse
                                (document.RootElement
                                    .GetProperty("lines")
                                    .TryGetProperty("claimgrind-forwarded-field-lines", &seen))
                                "The statement of the lines stays between front and writer"
                })
    }

let private fieldLineStatement =
    testCase
        "the field-line statement round-trips and refuses what the front never writes"
        (fun () ->
            let headers =
                [
                    "ClaimGrind-Representation", [| ""; "DATA" |]
                    "Cookie", [| "a=1, b"; "c=;d"; "é" |]
                ]

            Expect.equal
                (WriterTransport.FieldLines.decode (WriterTransport.FieldLines.encode headers))
                (Some headers)
                "Commas, semicolons, empty and non-ASCII values survive"

            let received (headers: (string * string array) list) (name: string) =
                headers
                |> List.tryFind (fun (candidate, _) ->
                    String.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
                |> Option.map snd

            let joined =
                [
                    "ClaimGrind-Representation", [| ", DATA" |]
                    "Cookie", [| "a=1, b, c=;d, é" |]
                ]

            Expect.equal
                (WriterTransport.FieldLines.restore (received joined) headers)
                (Some headers)
                "The lines restore when each named header arrived once as their join"

            for arrived, statement, case in
                [
                    [ "ClaimGrind-Representation", [| "DATA, " |] ],
                    [ "ClaimGrind-Representation", [| ""; "DATA" |] ],
                    "a join in another order"
                    [ "ClaimGrind-Representation", [| "DATA,DATA" |] ],
                    [ "ClaimGrind-Representation", [| "DATA"; "DATA" |] ],
                    "another separator"
                    [],
                    [ "ClaimGrind-Representation", [| "DATA"; "DATA" |] ],
                    "a header that is absent"
                    [ "ClaimGrind-Representation", [| "DATA"; "DATA" |] ],
                    [ "ClaimGrind-Representation", [| "DATA"; "DATA" |] ],
                    "a header that arrived as several lines"
                    [ "ClaimGrind-Representation", [| "DATA, DATA" |] ],
                    [
                        "ClaimGrind-Representation", [| "DATA"; "DATA" |]
                        "claimgrind-representation", [| "DATA"; "DATA" |]
                    ],
                    "a header named twice"
                ] do
                Expect.isNone
                    (WriterTransport.FieldLines.restore (received arrived) statement)
                    $"Refused: {case}"

            for statement in
                [
                    ""
                    "ClaimGrind-Representation=REFUQQ=="
                    "=REFUQQ==;REFUQQ=="
                    "a=!;REFUQQ=="
                    "a"
                ] do
                Expect.isNone (WriterTransport.FieldLines.decode statement) $"Refused: {statement}")

/// The statement and the joined values fit the writer's header limit for every request within
/// the front's: value-heavy lines (the base64 worst case) and many empty lines.
/// The body of a raw HTTP/1.1 reply, chunked or not.
let private replyBody (reply: string) =
    let split = reply.IndexOf "\r\n\r\n"
    let head, body = reply.Substring(0, split), reply.Substring(split + 4)

    if head.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase) then
        let text = Text.StringBuilder()
        let mutable rest = body
        let mutable size = 1

        while size > 0 do
            let line = rest.IndexOf "\r\n"
            size <- Convert.ToInt32(rest.Substring(0, line), 16)
            text.Append(rest, line + 2, size) |> ignore
            rest <- rest.Substring(line + 2 + size + 2)

        text.ToString()
    else
        body

/// The statement and the joined values fit the writer's header limit for every request within
/// the front's: value-heavy lines (the base64 worst case) up to the front's own refusal, and
/// many empty lines. A refusal before the front's pipeline carries none of its headers.
let private fieldLinesWithinLimit =
    testTask "a request within the front's header limit with repeated lines reaches the writer" {
        do!
            withPairOn (Some(65536L, http1)) (self ()) (fun http _ served ->
                task {
                    // Kestrel admits 100 header lines; Host and Connection take two.
                    let lines = 97
                    let heaviest = WriterTransport.frontHeaderBytes / lines
                    let mutable largestServed = -1

                    for length in [ 0..8..heaviest ] do
                        let value = String('a', length)

                        let fields =
                            List.replicate lines $"Accept: {value}\r\n" |> String.concat ""

                        let before = served.Value

                        let! reply =
                            rawExchange
                                (nonNull http.BaseAddress)
                                $"GET /api/echo HTTP/1.1\r\nHost: front\r\n{fields}Connection: close\r\n\r\n"

                        let status = reply.Substring(0, 12)

                        if status = "HTTP/1.1 200" then
                            largestServed <- length
                            Expect.equal served.Value (before + 1) "The writer served it"
                            use document = JsonDocument.Parse(replyBody reply)

                            Expect.equal
                                (document.RootElement
                                    .GetProperty("lines")
                                    .GetProperty("accept")
                                    .GetArrayLength())
                                lines
                                $"Every line of {length} bytes reaches the writer"
                        else
                            Expect.equal status "HTTP/1.1 431" $"{length} bytes: {status}"

                            Expect.isFalse
                                (reply.Contains(
                                    "X-Content-Type-Options",
                                    StringComparison.OrdinalIgnoreCase
                                ))
                                $"Only the front refuses, before its pipeline: {length} bytes"

                    Expect.isGreaterThan
                        largestServed
                        (heaviest * 9 / 10)
                        "The bound is exercised near the front's limit"
                })
    }

let private streamedHttp2Body =
    testTask "an HTTP/2 body without a declared length reaches the writer whole" {
        do!
            withPairOn (Some(65536L, http2)) (self ()) (fun http _ _ ->
                task {
                    use request =
                        new HttpRequestMessage(
                            HttpMethod.Post,
                            "/api/echo",
                            Version = HttpVersion.Version20,
                            VersionPolicy = HttpVersionPolicy.RequestVersionExact
                        )

                    // A chunked request over HTTP/2 sends no length and no transfer coding.
                    request.Content <- new ByteArrayContent(Array.zeroCreate<byte> 5000)
                    request.Headers.TransferEncodingChunked <- Nullable true
                    use! response = http.SendAsync request
                    let! body = response.Content.ReadAsStringAsync()
                    Expect.equal (int response.StatusCode) 200 body
                    use document = JsonDocument.Parse body

                    Expect.equal
                        (document.RootElement.GetProperty("bodyLength").GetInt64())
                        5000L
                        "The writer reads the whole body"
                })
    }

let private targetRules =
    testCase "a target is canonical or relayable only as sent" (fun () ->
        let context (method: string) (target: string) (path: string) =
            let context = DefaultHttpContext()
            context.Request.Method <- method
            context.Request.Path <- PathString path

            (context.Features.GetRequiredFeature<IHttpRequestFeature>()).RawTarget <- target

            context

        for target, path, expected in
            [
                "/api/echo", "/api/echo", true
                "/api/echo?a=%2e", "/api/echo", true
                "/api/%65cho", "/api/echo", false
                "/api/x/../echo", "/api/echo", false
                "http://front/api/echo", "/api/echo", false
                "*", "", false
            ] do
            Expect.equal (RequestTarget.canonical (context "GET" target path)) expected target

        for method, target, expected in
            [
                "GET", "/api/%252e?x=/../y", true
                "GET", "/api/a b", false
                "GET", "/api/a\r\nX: y", false
                "GET", "/api/a\tb", false
                "GET", "/api/a\127b", false
                "GET", "/api/\u00e9", false
                "GET", "/api/a#b", false
                "GET", "http://front/api/echo", false
                "get", "/api/echo", false
            ] do
            Expect.equal
                (RequestTarget.relayable (context method target "/api/echo"))
                (if expected then Some target else None)
                $"{method} {target}")

let private classified =
    testCase "every relay failure kind maps to one outcome" (fun () ->
        let fault (status: int) =
            let request = BadHttpRequestException("synthetic", status) :> exn
            let copy = IOException("synthetic", request) :> exn

            HttpRequestException("Error while copying content to a stream.", copy) :> exn

        let cases: (bool * bool * exn * WriterTransport.RelayFailure) list =
            [
                false,
                false,
                fault 413,
                WriterTransport.RelayFailure.Refused HostFailureReason.BodyTooLarge
                false, false, fault 408, WriterTransport.RelayFailure.Dropped
                false,
                false,
                fault 400,
                WriterTransport.RelayFailure.Refused HostFailureReason.InputInvalid
                true, false, OperationCanceledException(), WriterTransport.RelayFailure.Dropped
                false,
                false,
                OperationCanceledException(),
                WriterTransport.RelayFailure.Unconfirmed
                false,
                false,
                HttpRequestException(HttpRequestError.ConnectionError, "synthetic"),
                WriterTransport.RelayFailure.WriterUnreachable
                false,
                false,
                HttpRequestException(HttpRequestError.ResponseEnded, "synthetic"),
                WriterTransport.RelayFailure.Unconfirmed
                false, false, IOException "synthetic", WriterTransport.RelayFailure.Unconfirmed
                // A transfer at its deadline is interrupted, however the writer's close surfaces;
                // a client that has gone or a refused body still takes precedence.
                false, true, IOException "synthetic", WriterTransport.RelayFailure.TransferExpired
                false,
                true,
                OperationCanceledException(),
                WriterTransport.RelayFailure.TransferExpired
                false,
                true,
                HttpRequestException(HttpRequestError.ResponseEnded, "synthetic"),
                WriterTransport.RelayFailure.TransferExpired
                true, true, OperationCanceledException(), WriterTransport.RelayFailure.Dropped
                false,
                true,
                fault 413,
                WriterTransport.RelayFailure.Refused HostFailureReason.BodyTooLarge
            ]

        for clientGone, expired, error, expected in cases do
            Expect.equal
                (WriterTransport.classify clientGone expired error)
                expected
                (string error)

        Expect.throwsT<InvalidOperationException>
            (fun () ->
                WriterTransport.classify false false (ArgumentException "synthetic") |> ignore)
            "An unexpected failure is not a business outcome"

        Expect.throwsT<InvalidOperationException>
            (fun () ->
                WriterTransport.classify false true (ArgumentException "synthetic") |> ignore)
            "An unexpected failure at a transfer's deadline is not an interruption")

let private relayed =
    testTask "the front relays allowlisted headers and the writer states the public request facts" {
        do!
            withPair (self ()) (fun http _ served ->
                task {
                    use request = new HttpRequestMessage(HttpMethod.Get, "/api/echo?x=1")
                    request.Headers.Host <- "attacker.example.test"
                    request.Headers.Add("Cookie", "__Host-ClaimGrindSession=synthetic")
                    request.Headers.Add("Origin", "https://claimgrind.example.test:8443")
                    request.Headers.Add("ClaimGrind-Contract", "synthetic")
                    request.Headers.Add("ClaimGrind-Edge-Token", String('a', 64))
                    request.Headers.Add("ClaimGrind-Forwarded-Client", "203.0.113.66")
                    request.Headers.Add("ClaimGrind-Forwarded-Request", Guid.Empty.ToString "D")
                    request.Headers.Add("X-Forwarded-For", "203.0.113.67")
                    request.Headers.Add("X-Forwarded-Host", "attacker.example.test")
                    use! response = http.SendAsync request
                    let! body = response.Content.ReadAsStringAsync()

                    Expect.equal (int response.StatusCode) 200 body
                    Expect.equal served.Value 1 "The writer served the relayed request"
                    use document = JsonDocument.Parse body
                    let root = document.RootElement

                    Expect.equal (root.GetProperty("scheme").GetString()) "https" "Public scheme"

                    Expect.equal
                        (root.GetProperty("host").GetString())
                        "claimgrind.example.test:8443"
                        "The writer's configured authority replaces any client Host"

                    Expect.equal
                        (root.GetProperty("client").GetString())
                        "192.0.2.10"
                        "The client address is the one the front admitted, not one the client stated"

                    let headers =
                        root.GetProperty("headers").EnumerateArray()
                        |> Seq.map (fun value -> value.GetString() |> nonNull)
                        |> Set.ofSeq

                    for withheld in
                        [
                            "claimgrind-edge-token"
                            "claimgrind-forwarded-client"
                            "x-forwarded-for"
                            "x-forwarded-host"
                        ] do
                        Expect.isFalse (headers.Contains withheld) $"{withheld} stays at the front"

                    for kept in [ "cookie"; "origin"; "claimgrind-contract" ] do
                        Expect.isTrue (headers.Contains kept) $"{kept} reaches the writer"

                    Expect.notEqual
                        (root.GetProperty("forwarded").GetString())
                        (Guid.Empty.ToString "D")
                        "The front states its own correlation, never the client's"

                    Expect.isTrue
                        (response.Headers.Contains "Set-Cookie")
                        "Session cookies reach the browser"

                    Expect.isTrue
                        (response.Headers.Contains "ClaimGrind-Installation")
                        "Product reply headers reach the client"

                    // The CLI refuses CSV and attachment replies that may be transformed.
                    Expect.equal
                        (string response.Headers.CacheControl)
                        "no-store, no-transform, max-age=0"
                        "The writer's cache policy survives the front's header policy"

                    Expect.isFalse
                        (response.Headers.Contains "X-Writer-Internal")
                        "Other writer headers stay internal"

                    use! document = http.GetAsync "/cases/1"

                    Expect.equal
                        (int document.StatusCode)
                        418
                        "Paths the front owns are not relayed"

                    Expect.equal served.Value 1 "The writer saw no front-owned path"
                })
    }

let private refusedPeer =
    let refused label (expected: PeerCredentials) =
        testTask label {
            do!
                withPair expected (fun http sink served ->
                    task {
                        use! response = http.GetAsync "/api/echo"

                        Expect.isGreaterThanOrEqual
                            (int response.StatusCode)
                            500
                            "A refused writer connection is a host failure at the front"

                        Expect.equal served.Value 0 "The writer served nothing"
                        let actual = self ()

                        Expect.stringContains
                            (sink.ToString())
                            $"{{\"kind\":\"writerPeerRefused\",\"peerGid\":{actual.Group},\"peerUid\":{actual.User}}}"
                            "The refusal names the refused peer's user and group"
                    })
        }

    testList
        "the writer closes connections from any account other than the configured front"
        [
            refused
                "another user"
                { self () with
                    User = (self ()).User + 1u
                }
            refused
                "the right user in another group"
                { self () with
                    Group = (self ()).Group + 1u
                }
        ]

let private directWithoutFront =
    testTask "the writer refuses a request without the front's client address" {
        let directory = Directory.CreateTempSubdirectory "cgw-"
        let socket = Path.Combine(directory.FullName, "writer.sock")
        let served = ref 0

        try
            let! (writer: WebApplication) = startWriter socket (self ()) TextWriter.Null served

            try
                do!
                    task {
                        use client = new WriterTransport.Client(socket)

                        use request =
                            new HttpRequestMessage(HttpMethod.Get, "http://writer/api/echo")

                        use! response = client.Send(request, Threading.CancellationToken.None)
                        Expect.equal (int response.StatusCode) 400 "No stated client address"
                        Expect.equal served.Value 0 "Nothing reached the application"
                    }
            finally
                writer.StopAsync().GetAwaiter().GetResult()
                (writer :> IDisposable).Dispose()
        finally
            directory.Delete true
    }

let private allowlists =
    testCase "relay allowlists withhold edge, forwarding and hop headers" (fun () ->
        for name in
            [
                "Authorization"
                "Cookie"
                "Accept"
                "Accept-Language"
                "Origin"
                "Sec-Fetch-Site"
                "Content-Type"
                "X-ClaimGrind-Antiforgery"
                "ClaimGrind-Contract"
                "ClaimGrind-Representation"
            ] do
            Expect.isTrue (WriterTransport.relaysRequestHeader name) $"{name} is relayed"

        for name in
            [
                "Host"
                "Connection"
                "Transfer-Encoding"
                "ClaimGrind-Edge-Token"
                "ClaimGrind-Edge-Request"
                "ClaimGrind-Forwarded-Client"
                "ClaimGrind-Forwarded-Request"
                "X-Forwarded-For"
                "Forwarded"
                "X-Real-IP"
            ] do
            Expect.isFalse (WriterTransport.relaysRequestHeader name) $"{name} is withheld"

        // The CLI requires the identity encoding, digest and no-store set on CSV and attachment replies.
        for name in
            [
                "Set-Cookie"
                "Location"
                "Content-Disposition"
                "Content-Encoding"
                "Content-Digest"
                "Cache-Control"
                "Pragma"
                "Expires"
                "ClaimGrind-Installation"
                "WWW-Authenticate"
                "Vary"
            ] do
            Expect.isTrue (WriterTransport.relaysResponseHeader name) $"{name} is returned"

        for name in [ "Server"; "Connection"; "Transfer-Encoding"; "Strict-Transport-Security" ] do
            Expect.isFalse (WriterTransport.relaysResponseHeader name) $"{name} is the front's own")

[<Tests>]
let tests =
    testSequenced
    <| testList
        "writer transport"
        [
            allowlists
            classified
            relayed
            refusedCallback
            challenge
            oversizedBody
            chunkedBodyAtLimit
            targetRules
            targetsAsSent
            fieldLinesAsSent
            fieldLineStatement
            fieldLinesWithinLimit
            streamedHttp2Body
            uploadPastDeadline
            uploadClosedEarly
            downloadPastDeadline
            relayedReplies
            writerCutsReply
            refusedPeer
            directWithoutFront
        ]
