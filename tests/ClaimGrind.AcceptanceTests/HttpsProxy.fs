module internal ClaimGrind.AcceptanceTests.HttpsProxy

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation


open System
open System.Net
open System.IO
open System.Net.Http
open System.Security.Cryptography.X509Certificates
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Logging

let private request (backend: string) (context: HttpContext) =
    let value =
        new HttpRequestMessage(
            HttpMethod context.Request.Method,
            backend + context.Request.Path.Value + context.Request.QueryString.Value,
            // The front receives the protocol the browser chose, as it does without this relay.
            Version =
                (if HttpProtocol.IsHttp2 context.Request.Protocol then
                     HttpVersion.Version20
                 else
                     HttpVersion.Version11),
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        )

    if
        context.Request.ContentLength.GetValueOrDefault() > 0L
        || context.Request.Headers.ContainsKey "Transfer-Encoding"
    then
        value.Content <- new StreamContent(context.Request.Body)

    for header in context.Request.Headers do
        if not (value.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray())) then
            match value.Content with
            | null -> ()
            | content ->
                content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray())
                |> ignore

    value.Headers.Host <- context.Request.Host.Value
    value

let private copyHeaders (response: HttpResponseMessage) (context: HttpContext) =
    for header in Seq.append response.Headers response.Content.Headers do
        if
            not (
                [ "Transfer-Encoding"; "Connection"; "Content-Length" ]
                |> List.exists (fun name ->
                    String.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
            )
        then
            context.Response.Headers[header.Key] <-
                Microsoft.Extensions.Primitives.StringValues(Seq.toArray header.Value)

let private relay
    (http: HttpClient)
    backend
    (control: RedirectControl.Control)
    (takeTransform: string -> (byte array -> byte array * (string * string) list) option)
    (context: HttpContext)
    =
    task {
        let path = context.Request.Path.Value |> nonNull
        let armed = control.Arm path
        let transform = takeTransform path

        if path = "/__synthetic/redirect-destination" then
            control.Destination()
            context.Response.ContentType <- "application/json"
            do! context.Response.WriteAsync("{}")
        elif path = "/__synthetic/redirect-control" then
            control.Original None
            context.Response.StatusCode <- armed |> Option.defaultValue 200
            context.Response.Headers.Location <- "/__synthetic/redirect-destination"
        elif armed = Some RedirectControl.beforeDispatchFailure then
            control.Original None

            context.Response.StatusCode <-
                HostFailureReason.status HostFailureReason.BeforeDispatchFailed

            context.Response.ContentType <- "application/json"

            do!
                context.Response.Body.WriteAsync(
                    HostFailureCodecs.encode HostFailureReason.BeforeDispatchFailed
                )
        else
            use request = request backend context

            use! response =
                http.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    context.RequestAborted
                )

            copyHeaders response context

            match armed with
            | Some status ->
                let! bytes = response.Content.ReadAsByteArrayAsync(context.RequestAborted)
                control.Original(Some bytes)

                if status = RedirectControl.heldResponse then
                    try
                        do!
                            System.Threading.Tasks.Task.Delay(
                                System.Threading.Timeout.Infinite,
                                context.RequestAborted
                            )
                    with :? OperationCanceledException ->
                        ()
                elif status = RedirectControl.lostResponse then
                    context.Abort()
                else
                    context.Response.StatusCode <- status
                    context.Response.Headers.Location <- "/__synthetic/redirect-destination"
                    context.Response.ContentLength <- Nullable 0L
            | None ->
                context.Response.StatusCode <- int response.StatusCode

                match transform with
                | None ->
                    // Content-Length is end-to-end metadata for the unchanged streamed body.
                    // Preserve absence as well: the relay must not invent a completeness claim.
                    context.Response.ContentLength <- response.Content.Headers.ContentLength
                    do! response.Content.CopyToAsync(context.Response.Body, context.RequestAborted)
                | Some rewrite ->
                    let! bytes = response.Content.ReadAsByteArrayAsync(context.RequestAborted)

                    let rewritten, headers = rewrite bytes

                    for key, value in headers do
                        context.Response.Headers[key] <-
                            Microsoft.Extensions.Primitives.StringValues value

                    context.Response.ContentLength <- Nullable(int64 rewritten.Length)

                    do!
                        context.Response.Body
                            .WriteAsync(ReadOnlyMemory rewritten, context.RequestAborted)
                            .AsTask()
    }

type Proxy
    (
        origin: string,
        backend: string,
        certificate: X509Certificate2,
        handler: HttpMessageHandler,
        directory: string
    ) =
    let builder = WebApplication.CreateBuilder()
    do builder.Logging.ClearProviders() |> ignore

    do
        builder.WebHost.ConfigureKestrel(fun options ->
            options.Listen(
                IPAddress.Loopback,
                Uri(origin).Port,
                fun endpoint -> endpoint.UseHttps(certificate) |> ignore
            ))
        |> ignore

    let application = builder.Build()
    // Host responses and downstream cancellation govern forwarded browser requests.
    let http = new HttpClient(handler, Timeout = Timeout.InfiniteTimeSpan)
    let control = RedirectControl.Control(directory)

    let transforms =
        System.Collections.Concurrent.ConcurrentDictionary<
            string,
            byte array -> byte array * (string * string) list
         >()

    let takeTransform (path: string) =
        match transforms.TryRemove path with
        | true, rewrite -> Some rewrite
        | _ -> None

    let routing = obj ()
    let mutable selectedBackend = backend

    let selected () =
        lock routing (fun () -> selectedBackend)

    let failures = FixtureFiles.text directory "proxy-failures.log" ""
    let failureGate = obj ()

    let rec category (error: exn) =
        let detail =
            match error with
            | :? System.Net.Sockets.SocketException as socket -> string socket.SocketErrorCode
            | :? HttpRequestException as request -> string request.HttpRequestError
            | _ -> ""

        let current = error.GetType().Name + ":" + detail

        match error.InnerException with
        | null -> current
        | inner ->
            current
            + " -> "
            + category inner
            + "\n"
            + defaultArg (Option.ofObj inner.StackTrace) ""

    do
        application.Run(
            RequestDelegate(fun context ->
                task {
                    try
                        do! relay http (selected ()) control takeTransform context
                    with error ->
                        // Retain code locations, never request headers, URI queries or exception input text.
                        lock failureGate (fun () ->
                            File.AppendAllText(
                                failures,
                                DateTimeOffset.UtcNow.ToString("O")
                                + " "
                                + (if
                                       context.Request.Path.StartsWithSegments(
                                           PathString "/assets"
                                       )
                                   then
                                       defaultArg
                                           (Option.ofObj context.Request.Path.Value)
                                           "asset"
                                   else
                                       "dynamic")
                                + "\n"
                                + category error
                                + "\n"
                                + (defaultArg (Option.ofObj error.StackTrace) "")
                                + "\n"
                            ))

                        return raise error
                })
        )

    /// A single owned read response may carry retained-format safety controls. Real service
    /// authorization and reads still occur; this is not evidence that admission accepted those values.
    member _.TransformNextReplyWithHeaders(path, rewrite) =
        if not (transforms.TryAdd(path, rewrite)) then
            invalidOp "An owned synthetic response transform is already armed for this route."

    member this.TransformNextReply(path, rewrite) =
        this.TransformNextReplyWithHeaders(path, fun bytes -> rewrite bytes, [])

    member _.Start() = application.StartAsync()
    // Fixture routing changes only new requests; dispatched requests retain their chosen host.
    member _.RouteTo(backend: string) =
        lock routing (fun () -> selectedBackend <- backend)

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    try
                        do! application.DisposeAsync()
                    finally
                        http.Dispose()
                }
            )
