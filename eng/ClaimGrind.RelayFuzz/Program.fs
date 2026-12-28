/// Fuzzes the front's relay to the writer over real sockets: HTTP/1.1 and HTTP/2 in, the production
/// relay in between, and a writer stand-in behind the production ingress checks. For every request
/// it compares what the front parsed with what the writer received.
module ClaimGrind.RelayFuzz.Program

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Sockets
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open ClaimGrind.Server

type private Seen =
    {
        Method: string
        Target: string
        Path: string
        /// None when the body did not arrive completely.
        Body: (int64 * string) option
        Headers: Set<string>
        /// The declared length and transfer coding, which show how the body was framed.
        Framing: string
        /// Whether that framing announces a body.
        Announced: bool
        Expect: string
        Client: string
    }

let private clientAddress = "192.0.2.10"

/// Counts and hashes what passes through, and knows whether the whole body arrived: the end was
/// read, or the declared length was. A body that delivered its declared length is complete even if
/// the client closed before the read that would have reported its end, as it may once it has the
/// reply.
type private Measured(inner: Stream, declared: Nullable<int64>) =
    inherit Stream()
    let hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256
    let mutable length = 0L
    let mutable ended = false

    let take (count: int) (bytes: ReadOnlySpan<byte>) =
        if count = 0 then
            ended <- true
        else
            length <- length + int64 count
            hash.AppendData bytes

        count

    member _.Result =
        if ended || (declared.HasValue && length = declared.Value) then
            Some(length, Convert.ToHexString(hash.GetCurrentHash()))
        else
            None

    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())

    override _.Position
        with get () = length
        and set _ = raise (NotSupportedException())

    override _.Flush() = ()
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength _ = raise (NotSupportedException())
    override _.Write(_: byte array, _: int, _: int) = raise (NotSupportedException())

    override _.Read(_: byte array, _: int, _: int) : int =
        raise (NotSupportedException "The relay reads asynchronously.")

    override _.ReadAsync(buffer: Memory<byte>, token: CancellationToken) =
        ValueTask<int>(
            task {
                let! count = inner.ReadAsync(buffer, token)

                return
                    take
                        count
                        (Memory.op_Implicit (buffer.Slice(0, count)): ReadOnlyMemory<byte>).Span
            }
        )

    override this.ReadAsync(buffer: byte array, offset: int, count: int, token: CancellationToken) =
        this.ReadAsync(Memory(buffer, offset, count), token).AsTask()

/// Delivers its bytes, then fails as a read does once the client has closed the connection.
type private Aborted(bytes: byte array) =
    inherit Stream()
    let mutable delivered = false
    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())

    override _.Position
        with get () = raise (NotSupportedException())
        and set _ = raise (NotSupportedException())

    override _.Flush() = ()
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength _ = raise (NotSupportedException())
    override _.Write(_: byte array, _: int, _: int) = raise (NotSupportedException())
    override _.Read(_: byte array, _: int, _: int) : int = raise (NotSupportedException())

    override _.ReadAsync(buffer: Memory<byte>, _: CancellationToken) =
        if delivered || bytes.Length = 0 then
            ValueTask<int>(Task.FromException<int>(IOException "The client closed the connection."))
        else
            delivered <- true
            bytes.CopyTo buffer
            ValueTask<int> bytes.Length

/// The oracle's own cases, checked before every run so a change to it cannot hide or invent relay
/// failures: a body that delivered its declared length is whole even when the client closes before
/// its end is read, as with a TRACE that declares no bytes; one cut short, or one with no declared
/// length whose end never came, is not.
let private oracleFailures () =
    task {
        let seen (bytes: byte array) (declared: Nullable<int64>) =
            task {
                use body = new Measured(new Aborted(bytes), declared)

                try
                    do! body.CopyToAsync Stream.Null
                with :? IOException ->
                    ()

                return body.Result
            }

        let digest (bytes: byte array) =
            Convert.ToHexString(SHA256.HashData bytes)

        let! empty = seen [||] (Nullable 0L)
        let! whole = seen "abc"B (Nullable 3L)
        let! cut = seen "ab"B (Nullable 3L)
        let! unbounded = seen "ab"B (Nullable())

        return
            [
                if empty <> Some(0L, digest [||]) then
                    "an empty declared body is not whole after the client closed"
                if whole <> Some(3L, digest "abc"B) then
                    "a body that delivered its declared length is not whole after the client closed"
                if cut.IsSome then
                    "a body cut short of its declared length counts as whole"
                if unbounded.IsSome then
                    "a body with no declared length counts as whole before its end was read"
            ]
    }

let private observe (context: HttpContext) body =
    let request = context.Request

    {
        Method = request.Method
        Target = (context.Features.GetRequiredFeature<IHttpRequestFeature>()).RawTarget
        Path = string request.Path.Value
        Body = body
        Headers = request.Headers.Keys |> Seq.map _.ToLowerInvariant() |> Set.ofSeq
        Framing =
            $"{request.Protocol} length={request.ContentLength} coding={request.Headers.TransferEncoding}"
        Announced =
            request.ContentLength.GetValueOrDefault() > 0L
            || request.Headers.TransferEncoding.Count > 0
        Expect = string request.Headers.Expect
        Client = string context.Connection.RemoteIpAddress
    }

let private host configure (pipeline: WebApplication -> unit) =
    task {
        let builder = WebApplication.CreateBuilder()
        builder.Logging.ClearProviders() |> ignore
        builder.Services.AddSingleton<RefusedBodies<string>>() |> ignore

        builder.WebHost.ConfigureKestrel(Action<KestrelServerOptions> configure)
        |> ignore

        let application = builder.Build()
        pipeline application
        do! application.StartAsync()
        return application
    }

let private middleware
    (application: WebApplication)
    (step: HttpContext -> RequestDelegate -> Task)
    =
    application.Use(Func<HttpContext, RequestDelegate, Task>(fun context next -> step context next))
    |> ignore

type private Report() =
    let failures = ConcurrentQueue<string * string>()
    let counts = ConcurrentDictionary<string, int>()
    member _.Fail(kind: string, evidence: string) = failures.Enqueue(kind, evidence)

    member _.Count(name: string) =
        counts.AddOrUpdate(name, 1, (fun _ value -> value + 1)) |> ignore

    member _.Failures = failures.ToArray()

    member _.Counts name =
        match counts.TryGetValue name with
        | true, value -> value
        | _ -> 0


let private withheld =
    [
        "claimgrind-forwarded-client"
        "claimgrind-edge-token"
        "x-forwarded-for"
        "upgrade"
        "te"
        "trailer"
    ]

/// What must hold for a request the writer served, given what the front parsed.
let private compare (report: Report) (name: string) (parsed: Seen) (received: Seen) =
    let fail kind =
        report.Fail(
            kind,
            $"{name}
  front  %A{parsed}
  writer %A{received}"
        )

    if received.Method <> parsed.Method then
        fail "the method changed"

    if received.Target <> parsed.Target then
        fail "the target changed"

    if received.Target |> Seq.exists (fun value -> value <= ' ' || value > '~') then
        fail "a character no request line may carry reached the writer"

    if received.Path <> received.Target.Split('?', 2)[0] then
        fail "the writer served a path other than the one requested"

    if HttpMethods.IsGet parsed.Method || HttpMethods.IsHead parsed.Method then
        // The front leaves out a body that the writer would not read.
        if
            received.Announced
            || received.Body |> Option.exists (fun (length, _) -> length > 0L)
        then
            fail "a body reached the writer with a method that has none"
    // The writer knows a body that broke off is incomplete; one it believes complete must be whole.
    elif received.Body.IsSome && received.Body <> parsed.Body then
        fail "the body changed"

    // The front asks before it sends a body, in its own words whatever the client's were.
    if received.Expect <> (if received.Announced then "100-continue" else "") then
        fail "the front did not ask the writer for exactly the bodies it sends"

    if received.Client <> clientAddress then
        fail "the client address is not the front's"

    for header in withheld do
        if received.Headers.Contains header then
            fail $"{header} reached the writer"

let private exchange (port: int) (bytes: byte array) =
    task {
        use client = new TcpClient(NoDelay = true)
        do! client.ConnectAsync(IPAddress.Loopback, port)
        use stream = client.GetStream()
        use limit = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
        let reply = new MemoryStream()

        let read =
            task {
                try
                    do! stream.CopyToAsync(reply, limit.Token)
                with
                | :? IOException
                | :? OperationCanceledException -> ()
            }

        try
            do! stream.WriteAsync(ReadOnlyMemory bytes, limit.Token)
            // A complete exchange ends by itself. An early end would read as a client that left.
            let! _ = Task.WhenAny(read, Task.Delay 250)
            client.Client.Shutdown SocketShutdown.Send
        with
        | :? IOException
        | :? SocketException
        | :? OperationCanceledException -> ()

        do! read
        return limit.IsCancellationRequested, reply.ToArray()
    }

let private run seed cases =
    task {
        let directory = Directory.CreateTempSubdirectory "cgf-"
        let socket = Path.Combine(directory.FullName, "writer.sock")
        let report = Report()
        let parsed = ConcurrentDictionary<string, Seen>()
        let received = ConcurrentQueue<string * Seen>()

        let! writer =
            host (fun options -> options.ListenUnixSocket socket) (fun application ->
                middleware
                    application
                    (WriterTransport.requestFacts (Uri "https://front.example/"))

                middleware application WriterTransport.exactTarget

                application.Run(fun context ->
                    task {
                        let correlation =
                            WriterTransport.forwardedRequestId context
                            |> Option.defaultValue "none"

                        use body =
                            new Measured(context.Request.Body, context.Request.ContentLength)

                        let mutable complete = true

                        try
                            do! body.CopyToAsync Stream.Null
                        with
                        | :? IOException
                        | :? OperationCanceledException -> complete <- false

                        received.Enqueue(
                            correlation,
                            observe context (if complete then body.Result else None)
                        )
                    }
                    :> Task))

        use client = new WriterTransport.Client(socket)
        let http1, http2 = ref 0, ref 0
        use failures = new StringWriter()
        use unexpected = TextWriter.Synchronized failures
        use requests = new BoundedLog(TimeProvider.System, TextWriter.Null)

        let! front =
            host
                (fun options ->
                    let listen protocols =
                        options.Listen(
                            IPAddress.Loopback,
                            0,
                            fun endpoint -> endpoint.Protocols <- protocols
                        )

                    listen HttpProtocols.Http1
                    listen HttpProtocols.Http2)
                (fun application ->
                    middleware application (fun context next ->
                        HttpHeaders.register (Uri "https://front.example/") context
                        context.Connection.RemoteIpAddress <- IPAddress.Parse clientAddress
                        next.Invoke context)

                    middleware
                        application
                        (RequestLog.middlewareWith
                            RequestLog.Upstream.Edge
                            (fun _ -> None)
                            requests)

                    middleware
                        application
                        (RouteSupport.handleFailures
                            (RequestLog.reportException unexpected)
                            CancellationToken.None)

                    middleware application (fun context next ->
                        task {
                            use body =
                                new Measured(context.Request.Body, context.Request.ContentLength)

                            context.Request.Body <- body

                            let correlation =
                                RequestLog.correlation context |> Option.get |> _.ToString("D")
                            // Recorded first: a request the writer sees must already be known here.
                            parsed[correlation] <- observe context None

                            do! next.Invoke context

                            // What the relay left unread is part of what the client sent.
                            try
                                do! body.CopyToAsync Stream.Null
                            with
                            | :? IOException
                            | :? OperationCanceledException -> ()

                            parsed[correlation] <- observe context body.Result
                        })

                    middleware application (WriterTransport.relay client "recovery"B)

                    application.Run(fun context ->
                        context.Response.StatusCode <- 418
                        Task.CompletedTask))

        match front.Urls |> Seq.map (fun url -> Uri(url).Port) |> List.ofSeq with
        | [ first; second ] ->
            http1.Value <- first
            http2.Value <- second
        | other -> failwithf "Two front listeners expected, got %A" other

        try
            do!
                Parallel.ForEachAsync(
                    seq { 0 .. cases - 1 },
                    ParallelOptions(MaxDegreeOfParallelism = 32),
                    fun case _ ->
                        ValueTask(
                            task {
                                // Each case has its own generator, so one number reproduces it.
                                let random = Random(seed + case)
                                let second = case % 3 = 0

                                let bytes =
                                    if second then
                                        Generators.http2 random
                                    else
                                        Generators.http1 random

                                let! hung, _ =
                                    exchange (if second then http2.Value else http1.Value) bytes

                                if hung then
                                    report.Fail(
                                        "an exchange did not end within five seconds",
                                        $"case {case}"
                                    )
                            }
                        )
                )

            do! front.StopAsync()
            do! writer.StopAsync()
        finally
            directory.Delete true

        if failures.ToString() <> "" then
            report.Fail("the front logged an unexpected failure", failures.ToString())

        for correlation, count in received |> Seq.countBy fst do
            if count > 1 then
                report.Fail(
                    "the writer received one front request repeatedly",
                    $"{correlation}: {count} times"
                )

        for correlation, seen in received do
            match parsed.TryGetValue correlation with
            | false, _ ->
                report.Fail("the writer received a request the front did not send", $"%A{seen}")
            | true, sent ->
                report.Count "served"

                match sent.Body with
                | Some(length, _) when length > 0L -> report.Count "served with a body"
                | _ -> ()

                compare report correlation sent seen

        return report, parsed.Count
    }

[<EntryPoint>]
let main arguments =
    let argument index fallback =
        if arguments.Length > index then
            int arguments[index]
        else
            fallback

    let cases, seed = argument 0 6000, argument 1 20261221

    match oracleFailures().GetAwaiter().GetResult() with
    | [] -> ()
    | failures ->
        for failure in failures do
            eprintfn "relay fuzz oracle: %s" failure

        exit 3

    let report, parsed = (run seed cases).GetAwaiter().GetResult()

    for kind, found in report.Failures |> Array.groupBy fst do
        eprintfn "%d x %s, first: %s" found.Length kind (snd found[0])

    printfn
        "relay fuzz: %d cases from seed %d, %d parsed by the front, %d served by the writer, %d with a body, %d failures"
        cases
        seed
        parsed
        (report.Counts "served")
        (report.Counts "served with a body")
        report.Failures.Length

    // A run that reaches the writer rarely proves nothing.
    if report.Failures.Length > 0 then
        1
    elif report.Counts "served with a body" < cases / 20 then
        eprintfn "Too few requests reached the writer to judge the relay."
        2
    else
        0
