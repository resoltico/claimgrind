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
                            forwarded = WriterTransport.forwardedRequestId context |> Option.toObj
                        |}
            }
            :> Task)

        do! application.StartAsync()
        return application
    }

let private startFront (socket: string) =
    task {
        let builder = WebApplication.CreateBuilder()
        builder.Logging.ClearProviders() |> ignore
        builder.WebHost.UseTestServer() |> ignore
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

        application.Use(Func<HttpContext, RequestDelegate, Task>(WriterTransport.relay client))
        |> ignore

        application.Run(fun context ->
            context.Response.StatusCode <- 418
            Task.CompletedTask)

        do! application.StartAsync()
        return application, client
    }

let private withPair peer (action: HttpClient -> StringWriter -> int ref -> Task<unit>) =
    task {
        let directory = Directory.CreateTempSubdirectory "cgw-"
        let socket = Path.Combine(directory.FullName, "writer.sock")
        use sink = new StringWriter()
        let served = ref 0

        try
            let! writer = startWriter socket peer sink served
            let! front, client = startFront socket

            try
                use http = front.GetTestClient()
                http.BaseAddress <- origin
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
            ] do
            Expect.isTrue (WriterTransport.relaysResponseHeader name) $"{name} is returned"

        for name in [ "Server"; "Connection"; "Transfer-Encoding"; "Strict-Transport-Security" ] do
            Expect.isFalse (WriterTransport.relaysResponseHeader name) $"{name} is the front's own")

[<Tests>]
let tests =
    testSequenced
    <| testList "writer transport" [ allowlists; relayed; refusedPeer; directWithoutFront ]
