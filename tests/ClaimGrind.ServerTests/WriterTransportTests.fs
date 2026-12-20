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
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open ClaimGrind.Server
open ClaimGrind.Wire

[<DllImport("libc", EntryPoint = "geteuid")>]
extern uint32 private effectiveUserId()

let private origin = Uri "https://claimgrind.example.test:8443/"

/// A writer stand-in behind the production listener guard and request facts; it echoes what
/// the writer pipeline observes.
let private startWriter (socket: string) (peer: uint32) (sink: TextWriter) (served: int ref) =
    task {
        let builder = WebApplication.CreateBuilder()
        builder.Logging.ClearProviders() |> ignore

        builder.WebHost.ConfigureKestrel(fun options ->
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
                | "/api/challenge" ->
                    context.Response.StatusCode <- 401
                    context.Response.Headers.WWWAuthenticate <- "Bearer error=\"invalid_token\""
                    context.Response.Headers.Vary <- "Authorization"
                | _ ->
                    do! request.Body.CopyToAsync Stream.Null

                    context.Response.Headers["Set-Cookie"] <-
                        "__Host-ClaimGrindSession=synthetic; Secure"

                    context.Response.Headers["ClaimGrind-Installation"] <- "synthetic-installation"
                    context.Response.Headers["X-Writer-Internal"] <- "withheld"
                    context.Response.Headers.CacheControl <- "no-store, no-transform, max-age=0"
                    context.Response.ContentType <- "application/json"

                    do!
                        context.Response.WriteAsJsonAsync
                            {|
                                scheme = request.Scheme
                                host = request.Host.Value
                                client = string context.Connection.RemoteIpAddress
                                headers =
                                    request.Headers.Keys
                                    |> Seq.map (fun name -> name.ToLowerInvariant())
                                    |> Seq.sort
                                    |> Seq.toArray
                                forwarded =
                                    WriterTransport.forwardedRequestId context |> Option.toObj
                            |}
            }
            :> Task)

        do! application.StartAsync()
        return application
    }

let private recoveryDocument = "<!doctype html><title>Synthetic recovery</title>"B

/// The front over the test server, or over Kestrel on loopback with a small body limit.
let private startFrontWith (socket: string) (kestrelBodyLimit: int64 option) =
    task {
        let builder = WebApplication.CreateBuilder()
        builder.Logging.ClearProviders() |> ignore

        match kestrelBodyLimit with
        | None -> builder.WebHost.UseTestServer() |> ignore
        | Some limit ->
            builder.WebHost.ConfigureKestrel(fun options ->
                options.Limits.MaxRequestBodySize <- Nullable limit
                options.Listen(IPAddress.Loopback, 0))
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
                RequestLog.middlewareWith RequestLog.Upstream.Edge (fun _ -> None) TextWriter.Null
            )
        )
        |> ignore

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(
                RouteSupport.handleFailures TextWriter.Null Threading.CancellationToken.None
            )
        )
        |> ignore

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(WriterTransport.relay client recoveryDocument)
        )
        |> ignore

        application.Run(fun context ->
            context.Response.StatusCode <- 418
            Task.CompletedTask)

        do! application.StartAsync()
        return application, client
    }

let private startFront socket = startFrontWith socket None

let private withPairOn
    kestrelBodyLimit
    peer
    (action: HttpClient -> StringWriter -> int ref -> Task<unit>)
    =
    task {
        let directory = Directory.CreateTempSubdirectory "cgw-"
        let socket = Path.Combine(directory.FullName, "writer.sock")
        use sink = new StringWriter()
        let served = ref 0

        try
            let! writer = startWriter socket peer sink served
            let! front, client = startFrontWith socket kestrelBodyLimit

            try
                use http =
                    match kestrelBodyLimit with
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

let private refusedCallback =
    testTask "the front renders its recovery document for the writer's refused callback" {
        do!
            withPair (effectiveUserId ()) (fun http _ served ->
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
            withPair (effectiveUserId ()) (fun http _ _ ->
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
            withPairOn (Some 1024L) (effectiveUserId ()) (fun http _ _ ->
                task {
                    use content = new ByteArrayContent(Array.zeroCreate<byte> 65536)
                    content.Headers.ContentType <- Headers.MediaTypeHeaderValue "application/json"
                    use! response = http.PostAsync("/api/echo", content)
                    let! body = response.Content.ReadAsStringAsync()

                    Expect.equal (int response.StatusCode) 413 body
                    Expect.stringContains body "BODY_TOO_LARGE" "The declared refusal"
                })
    }

let private classified =
    testCase "every relay failure kind maps to one outcome" (fun () ->
        let fault (status: int) =
            let request = BadHttpRequestException("synthetic", status) :> exn
            let copy = IOException("synthetic", request) :> exn

            HttpRequestException("Error while copying content to a stream.", copy) :> exn

        let cases: (bool * exn * WriterTransport.RelayFailure) list =
            [
                false,
                fault 413,
                WriterTransport.RelayFailure.Refused HostFailureReason.BodyTooLarge
                false, fault 408, WriterTransport.RelayFailure.Dropped
                false,
                fault 400,
                WriterTransport.RelayFailure.Refused HostFailureReason.InputInvalid
                true, OperationCanceledException(), WriterTransport.RelayFailure.Dropped
                false, OperationCanceledException(), WriterTransport.RelayFailure.Unconfirmed
                false,
                HttpRequestException(HttpRequestError.ConnectionError, "synthetic"),
                WriterTransport.RelayFailure.WriterUnreachable
                false,
                HttpRequestException(HttpRequestError.ResponseEnded, "synthetic"),
                WriterTransport.RelayFailure.Unconfirmed
                false, IOException "synthetic", WriterTransport.RelayFailure.Unconfirmed
            ]

        for clientGone, error, expected in cases do
            Expect.equal (WriterTransport.classify clientGone error) expected (string error)

        Expect.throwsT<InvalidOperationException>
            (fun () -> WriterTransport.classify false (ArgumentException "synthetic") |> ignore)
            "An unexpected failure is not a business outcome")

let private relayed =
    testTask "the front relays allowlisted headers and the writer states the public request facts" {
        do!
            withPair (effectiveUserId ()) (fun http _ served ->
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
    testTask "the writer closes connections from any user other than the configured front" {
        do!
            withPair (effectiveUserId () + 1u) (fun http sink served ->
                task {
                    use! response = http.GetAsync "/api/echo"

                    Expect.isGreaterThanOrEqual
                        (int response.StatusCode)
                        500
                        "A refused writer connection is a host failure at the front"

                    Expect.equal served.Value 0 "The writer served nothing"

                    Expect.stringContains
                        (sink.ToString())
                        "writerPeerRefused"
                        "The refusal is recorded without peer detail"
                })
    }

let private directWithoutFront =
    testTask "the writer refuses a request without the front's client address" {
        let directory = Directory.CreateTempSubdirectory "cgw-"
        let socket = Path.Combine(directory.FullName, "writer.sock")
        let served = ref 0

        try
            let! (writer: WebApplication) =
                startWriter socket (effectiveUserId ()) TextWriter.Null served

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
            refusedPeer
            directWithoutFront
        ]
