namespace ClaimGrind.Server

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Connections
open Microsoft.AspNetCore.Connections.Features
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.Extensions.Primitives
open ClaimGrind.Wire

module internal HealthConnection =
    /// The connection item that marks a connection admitted on the private health socket.
    let key = "claimgrind.health"

/// The local transport between the internet-facing Web front and the writer, which alone holds
/// the database logins, data and ledger keys, the session key ring and the identity client secret.
/// Web is trusted for ingress facts (the client address); the writer re-admits every credential.
module WriterTransport =
    /// The client address the front admitted on its own connection gate.
    [<Literal>]
    let ForwardedClientHeader = "ClaimGrind-Forwarded-Client"

    /// The front's request correlation, recorded by the writer's request log.
    [<Literal>]
    let ForwardedRequestHeader = "ClaimGrind-Forwarded-Request"

    /// The request headers the client sent as more than one field line. HttpClient writes several
    /// values as one comma-joined line, which the writer would read as one invalid value; the
    /// front states the original lines here and the writer restores them before any check.
    [<Literal>]
    let ForwardedFieldLinesHeader = "ClaimGrind-Forwarded-Field-Lines"

    /// The front's header limit, Kestrel's default made explicit, and the writer's. A relayed
    /// header line costs its name (at least 6 bytes), its value v and Kestrel's count; the writer
    /// receives the joined value (v + 2) and its base64 statement (at most 4v/3 + 5), under 7/3
    /// of what the front admitted, so a request the front admits never meets the writer's limit.
    let frontHeaderBytes = 32 * 1024
    let writerHeaderBytes = 3 * frontHeaderBytes

    /// `name=base64;base64,name=...`. Header names are tokens, which hold none of `=`, `;` or
    /// `,`, and base64 holds none of `;` or `,`. Values are UTF-8, as Kestrel decodes them.
    module internal FieldLines =
        let encode (headers: (string * string array) list) =
            headers
            |> List.map (fun (name, values) ->
                name
                + "="
                + (values
                   |> Array.map (fun value ->
                       Convert.ToBase64String(Text.Encoding.UTF8.GetBytes value))
                   |> String.concat ";"))
            |> String.concat ","

        let decode (text: string) =
            try
                text.Split ','
                |> Array.map (fun entry ->
                    match entry.Split('=', 2) with
                    | [| name; values |] when name.Length > 0 ->
                        let values =
                            values.Split ';'
                            |> Array.map (fun value ->
                                Text.Encoding.UTF8.GetString(Convert.FromBase64String value))

                        if values.Length < 2 then None else Some(name, values)
                    | _ -> None)
                |> fun entries ->
                    if Array.forall Option.isSome entries then
                        Some(entries |> Array.choose id |> List.ofArray)
                    else
                        None
            with :? FormatException ->
                None

        /// The front sends each repeated header as its lines joined with ", " beside the
        /// statement. The writer restores the lines only when every named header arrived once,
        /// exactly as that join, as HTTP trims it, so the statement can split only what was
        /// received.
        let restore
            (received: string -> string array option)
            (statement: (string * string array) list)
            =
            let names = statement |> List.map (fst >> _.ToLowerInvariant())

            if List.length (List.distinct names) <> List.length names then
                None
            elif
                statement
                |> List.forall (fun (name, lines) ->
                    // Kestrel trims the optional whitespace around a field value.
                    received name = Some [| String.Join(", ", lines).Trim([| ' '; '\t' |]) |])
            then
                Some statement
            else
                None

    let private hopHeaders =
        set
            [
                "connection"
                "keep-alive"
                "transfer-encoding"
                "upgrade"
                "te"
                "trailer"
                "host"
            ]

    let private ownedRequestHeaders =
        set
            [
                "authorization"
                "cookie"
                "accept"
                "accept-language"
                "origin"
                "sec-fetch-site"
                "content-type"
                "content-encoding"
                HttpNames.AntiforgeryHeader.ToLowerInvariant()
            ]

    let private ownedResponseHeaders =
        set
            [
                "content-type"
                "content-length"
                "content-encoding"
                "content-digest"
                "content-disposition"
                "content-language"
                "cache-control"
                "pragma"
                "expires"
                "set-cookie"
                "location"
                "retry-after"
                "allow"
                "referrer-policy"
                "www-authenticate"
                "vary"
            ]

    let private product (name: string) =
        name.StartsWith("ClaimGrind-", StringComparison.OrdinalIgnoreCase)

    /// Request headers the front relays. Edge credentials stay at the front, which verifies them,
    /// and the front alone states the forwarded facts.
    let relaysRequestHeader (name: string) =
        let lower = name.ToLowerInvariant()

        not (hopHeaders.Contains lower)
        && (ownedRequestHeaders.Contains lower
            || (product name
                && not (lower.StartsWith "claimgrind-edge-")
                && not (lower.StartsWith "claimgrind-forwarded-")))

    let relaysResponseHeader (name: string) =
        let lower = name.ToLowerInvariant()

        not (hopHeaders.Contains lower)
        && not (
            String.Equals(
                name,
                AuthMiddleware.RecoveryDocumentHeader,
                StringComparison.OrdinalIgnoreCase
            )
        )
        && (ownedResponseHeaders.Contains lower || product name)

    /// Why a relayed exchange ended without the writer's reply reaching the client.
    [<RequireQualifiedAccess>]
    type RelayFailure =
        /// The client went away or stopped sending its body in time: close its connection.
        | Dropped
        /// The front refused the request body before the writer could act on it.
        | Refused of HostFailureReason
        /// An attachment transfer reached its deadline: close the client's connection, as the writer
        /// closes its own.
        | TransferExpired
        /// The writer could not be reached, so nothing was dispatched.
        | WriterUnreachable
        /// The request may have reached the writer, which did not answer in time or at all.
        | Unconfirmed

    let rec private requestFault (error: exn | null) =
        match error with
        | null -> None
        | :? BadHttpRequestException as fault -> Some fault
        | other -> requestFault other.InnerException

    /// Every way a relayed exchange can fail before the writer's reply starts, in one place.
    /// `expired` says an attachment transfer has reached its deadline, which the writer enforces by
    /// closing its connection; any other failure of the writer leaves the outcome unconfirmed.
    let classify (clientGone: bool) (expired: bool) (error: exn) =
        match requestFault error with
        | Some fault when fault.StatusCode = StatusCodes.Status413PayloadTooLarge ->
            RelayFailure.Refused HostFailureReason.BodyTooLarge
        | Some fault when fault.StatusCode = StatusCodes.Status408RequestTimeout ->
            RelayFailure.Dropped
        | Some _ -> RelayFailure.Refused HostFailureReason.InputInvalid
        | None when clientGone -> RelayFailure.Dropped
        | None ->
            match error with
            | :? HttpRequestException as failure when
                failure.HttpRequestError = HttpRequestError.ConnectionError
                ->
                RelayFailure.WriterUnreachable
            | :? HttpRequestException
            | :? OperationCanceledException
            | :? IOException when expired -> RelayFailure.TransferExpired
            | :? HttpRequestException
            | :? OperationCanceledException
            | :? IOException -> RelayFailure.Unconfirmed
            | _ -> raise (InvalidOperationException("Unexpected relay failure.", error))

    /// The connected peer's user and effective group on a Unix domain socket, when the platform
    /// reports them.
    let peerCredentials (socket: Socket) =
        try
            if OperatingSystem.IsLinux() then
                // struct ucred { pid_t pid; uid_t uid; gid_t gid; } from SOL_SOCKET/SO_PEERCRED.
                let buffer = Array.zeroCreate<byte> 12
                let length = socket.GetRawSocketOption(1, 17, Span buffer)

                if length = 12 then
                    Some
                        {
                            User = BitConverter.ToUInt32(buffer, 4)
                            Group = BitConverter.ToUInt32(buffer, 8)
                        }
                else
                    None
            elif OperatingSystem.IsMacOS() then
                // struct xucred { u_int cr_version; uid_t cr_uid; short cr_ngroups; gid_t cr_groups[16]; }
                // from SOL_LOCAL/LOCAL_PEERCRED; the first group is the effective one.
                let buffer = Array.zeroCreate<byte> 76
                let length = socket.GetRawSocketOption(0, 1, Span buffer)

                if
                    length >= 16
                    && BitConverter.ToUInt32(buffer, 0) = 0u
                    && BitConverter.ToInt16(buffer, 8) >= 1s
                then
                    Some
                        {
                            User = BitConverter.ToUInt32(buffer, 4)
                            Group = BitConverter.ToUInt32(buffer, 12)
                        }
                else
                    None
            else
                None
        with
        | :? SocketException
        | :? PlatformNotSupportedException -> None

    let private refusal (sink: TextWriter) (peer: PeerCredentials option) =
        try
            sink.WriteLine(
                JsonSerializer.Serialize
                    {|
                        kind = "writerPeerRefused"
                        peerUid = peer |> Option.map _.User |> Option.toNullable
                        peerGid = peer |> Option.map _.Group |> Option.toNullable
                    |}
            )
        with _ ->
            ()

    /// Kestrel connection middleware: close every connection whose peer is not exactly the
    /// configured user and group, and log the refused peer.
    let admitPeer (sink: TextWriter) (expected: PeerCredentials) (next: ConnectionDelegate) =
        ConnectionDelegate(fun connection ->
            let peer =
                connection.Features.Get<IConnectionSocketFeature>()
                |> Option.ofObj
                |> Option.bind (fun feature -> peerCredentials feature.Socket)

            if peer = Some expected then
                next.Invoke connection
            else
                refusal sink peer
                connection.Abort()
                Task.CompletedTask)

    /// Kestrel connection middleware for the private health socket: admit only processes that
    /// run as the writer's own user, and mark the connection as a health connection.
    let admitOwner (sink: TextWriter) (next: ConnectionDelegate) =
        ConnectionDelegate(fun connection ->
            let peer =
                connection.Features.Get<IConnectionSocketFeature>()
                |> Option.ofObj
                |> Option.bind (fun feature -> peerCredentials feature.Socket)

            match peer with
            | Some peer when peer.User = WriterSocket.effectiveUser () ->
                connection.Items[HealthConnection.key] <- box true
                next.Invoke connection
            | _ ->
                refusal sink peer
                connection.Abort()
                Task.CompletedTask)

    let private single name (context: HttpContext) =
        match context.Request.Headers.TryGetValue(name: string) with
        | true, values when values.Count = 1 -> Option.ofObj values[0]
        | _ -> None

    /// The writer records the front's correlation when it is well formed.
    let forwardedRequestId (context: HttpContext) =
        single ForwardedRequestHeader context
        |> Option.bind (fun text ->
            match Guid.TryParseExact(text, "D") with
            | true, value -> Some(value.ToString "D")
            | _ -> None)

    /// Writer middleware: the public scheme and host come from the writer's own configured origin;
    /// the client address comes from the front. The existing gates then run unchanged.
    let requestFacts (origin: Uri) (context: HttpContext) (next: RequestDelegate) : Task =
        let client =
            single ForwardedClientHeader context
            |> Option.bind (fun text ->
                match IPAddress.TryParse(text: string) with
                | true, address -> Some address
                | _ -> None)

        let received (name: string) =
            match context.Request.Headers.TryGetValue name with
            | true, values -> Some(values.ToArray() |> Array.map string)
            | false, _ -> None

        let fieldLines =
            match context.Request.Headers.TryGetValue ForwardedFieldLinesHeader with
            | false, _ -> Some []
            | true, values when values.Count = 1 ->
                values[0]
                |> Option.ofObj
                |> Option.bind FieldLines.decode
                |> Option.bind (FieldLines.restore received)
            | true, _ -> None

        match client, fieldLines with
        | Some address, Some fieldLines ->
            context.Request.Scheme <- Uri.UriSchemeHttps
            context.Request.Host <- HostString(origin.Authority)
            context.Connection.RemoteIpAddress <- address
            context.Request.Headers.Remove ForwardedClientHeader |> ignore
            context.Request.Headers.Remove ForwardedFieldLinesHeader |> ignore

            for name, values in fieldLines do
                context.Request.Headers[name] <- StringValues values

            next.Invoke context
        | _ ->
            context.Response.StatusCode <- StatusCodes.Status400BadRequest
            Task.CompletedTask

    /// Writer middleware: every later check and route sees the decoded path, so a target that is
    /// not already in that form is refused before any of them.
    let exactTarget (context: HttpContext) (next: RequestDelegate) : Task =
        if RequestTarget.canonical context then
            next.Invoke context
        else
            HttpHeaders.noStore context
            (RouteSupport.gateFailure context GateFailure.TargetRejected).ExecuteAsync context

    /// The front's connection pool to the writer socket.
    type Client(socketPath: string) =
        let handler =
            new SocketsHttpHandler(
                UseCookies = false,
                UseProxy = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                // A body waits for the writer to ask for it; each exchange has a deadline of its own.
                Expect100ContinueTimeout = Timeout.InfiniteTimeSpan,
                ConnectCallback =
                    Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>
                        (fun _ ct ->
                            ValueTask<Stream>(
                                task {
                                    let socket =
                                        new Socket(
                                            AddressFamily.Unix,
                                            SocketType.Stream,
                                            ProtocolType.Unspecified
                                        )

                                    let mutable connected = false

                                    try
                                        do!
                                            socket.ConnectAsync(
                                                UnixDomainSocketEndPoint socketPath,
                                                ct
                                            )

                                        connected <- true
                                    finally
                                        if not connected then
                                            socket.Dispose()

                                    return new NetworkStream(socket, true) :> Stream
                                }
                            ))
            )

        let client = new HttpClient(handler, Timeout = Timeout.InfiniteTimeSpan)

        member _.Send(request: HttpRequestMessage, ct: CancellationToken) =
            client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)

        interface IDisposable with
            member _.Dispose() = client.Dispose()

    /// HTTP/2 needs no header to announce a body, so the server's own framing decides. A declared
    /// length counts as well: reading a body that never came refuses the request, where leaving it
    /// out would turn it into a valid empty one.
    let private carriesBody (context: HttpContext) =
        let method = context.Request.Method

        // The writer answers a GET without reading a body, so one could only fail to send.
        if HttpMethods.IsGet method || HttpMethods.IsHead method then
            false
        else
            match context.Features.Get<IHttpRequestBodyDetectionFeature>() |> Option.ofObj with
            | Some detection ->
                detection.CanHaveBody || context.Request.ContentLength.GetValueOrDefault 0L > 0L
            | None -> invalidOp "The server does not state whether a request has a body."

    /// The writer's address for a target, without the parsing that would normalize it.
    let private address (target: string) =
        let mutable asSent =
            UriCreationOptions(DangerousDisablePathAndQueryCanonicalization = true)

        Uri("http://writer" + target, &asSent)

    /// Relay one admitted request to the writer and its reply to the client.
    let private forward
        (transferDeadline: TimeSpan)
        (ordinaryDeadline: TimeSpan)
        (refusedBodyWait: TimeSpan)
        (client: Client)
        (recovery: byte array)
        (target: string)
        (context: HttpContext)
        =
        task {
            let request = context.Request

            // The writer ends an attachment transfer at its deadline by closing its connection. The
            // front's clock starts first, so a transfer still open at the deadline is interrupted
            // here, as the writer interrupts a client it serves, and not reported as unconfirmed.
            let transfer =
                HttpMethods.IsPost request.Method
                && (request.Path.Value |> Option.ofObj |> Option.bind AttachmentTransport.tryPath)
                    .IsSome

            let started = Diagnostics.Stopwatch.GetTimestamp()

            use deadline =
                CancellationTokenSource.CreateLinkedTokenSource context.RequestAborted

            deadline.CancelAfter(if transfer then transferDeadline else ordinaryDeadline)

            // The deadline timer can fire a little before the stopwatch reaches the deadline, so
            // either one marks the transfer expired; a client that left is classified before this.
            let expired () =
                transfer
                && (deadline.IsCancellationRequested
                    || Diagnostics.Stopwatch.GetElapsedTime started >= transferDeadline)

            // The front's ceiling is the largest body the writer admits on this route; the writer
            // applies the exact limit, in its own gate order. A chunked body is counted by the
            // writer alone, because Kestrel counts chunk syntax toward the transport limit.
            HttpBody.setTransportLimit
                (if
                     HttpMethods.IsPost request.Method
                     && request.Path.Value = AttachmentTransport.uploadPath
                 then
                     AttachmentTransport.maximumUploadBytes Limits.MaximumRequestBytes
                 else
                     Limits.MaximumRequestBytes)
                context

            use message =
                new HttpRequestMessage(
                    HttpMethod(request.Method),
                    address target,
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact
                )

            if carriesBody context then
                let content = new StreamContent(request.Body)
                content.Headers.ContentLength <- request.ContentLength
                message.Content <- content
                // The writer can refuse from the headers alone and close. A body on its way would then
                // fail to send, and its failure would hide the refusal. One declared empty sends nothing.
                message.Headers.ExpectContinue <- Nullable(request.ContentLength <> Nullable 0L)

            let repeated = ResizeArray()

            for KeyValue(name, values) in request.Headers do
                if relaysRequestHeader name then
                    let values = values.ToArray() |> Array.map string

                    // One value, joined here: HttpClient's own join differs by header.
                    let value = String.Join(", ", values)

                    let added =
                        message.Headers.TryAddWithoutValidation(name, value)
                        || (match message.Content with
                            | null -> false
                            | content -> content.Headers.TryAddWithoutValidation(name, value))

                    if added && values.Length > 1 then
                        repeated.Add(name, values)

            if repeated.Count > 0 then
                message.Headers.TryAddWithoutValidation(
                    ForwardedFieldLinesHeader,
                    FieldLines.encode (List.ofSeq repeated)
                )
                |> ignore

            let client' =
                context.Connection.RemoteIpAddress
                |> Option.ofObj
                |> Option.map string
                |> Option.defaultValue ""

            message.Headers.TryAddWithoutValidation(ForwardedClientHeader, client')
            |> ignore

            RequestLog.correlation context
            |> Option.iter (fun requestId ->
                message.Headers.TryAddWithoutValidation(
                    ForwardedRequestHeader,
                    requestId.ToString "D"
                )
                |> ignore)

            let! sent =
                task {
                    try
                        let! response = client.Send(message, deadline.Token)
                        return Ok response
                    with error ->
                        return
                            Error(
                                classify
                                    context.RequestAborted.IsCancellationRequested
                                    (expired ())
                                    error
                            )
                }

            match sent with
            | Error RelayFailure.Dropped ->
                RouteSupport.abort DeliveryInterruption.ClientDisconnected context
            | Error RelayFailure.TransferExpired ->
                RouteSupport.abort DeliveryInterruption.TransferDeadline context
            | Error(RelayFailure.Refused reason) ->
                HttpBody.closeHttp1 context
                do! (RouteSupport.hostFailure context reason).ExecuteAsync context
            | Error RelayFailure.WriterUnreachable ->
                do!
                    (RouteSupport.hostFailure context HostFailureReason.BeforeDispatchFailed)
                        .ExecuteAsync
                        context
            | Error RelayFailure.Unconfirmed ->
                do!
                    (RouteSupport.hostFailure context HostFailureReason.DispatchUnconfirmed)
                        .ExecuteAsync
                        context
            | Ok response ->
                use response = response
                context.Response.StatusCode <- int response.StatusCode
                RequestLog.relayedReply context
                HttpHeaders.relayed context

                if response.Headers.ConnectionClose = Nullable true then
                    HttpBody.closeHttp1 context

                for header in Seq.append response.Headers response.Content.Headers do
                    if relaysResponseHeader header.Key then
                        context.Response.Headers[header.Key] <-
                            Microsoft.Extensions.Primitives.StringValues(Seq.toArray header.Value)

                if response.Headers.Contains AuthMiddleware.RecoveryDocumentHeader then
                    do! AuthMiddleware.writeRecovery context recovery
                else
                    use! body = response.Content.ReadAsStreamAsync(deadline.Token)

                    try
                        do! body.CopyToAsync(context.Response.Body, deadline.Token)

                        if int response.StatusCode >= 400 && not (isNull message.Content) then
                            do! HttpBody.receiveRefusedBody refusedBodyWait context
                    with
                    | :? OperationCanceledException when
                        deadline.IsCancellationRequested
                        || context.RequestAborted.IsCancellationRequested
                        ->
                        RouteSupport.abort
                            (if context.RequestAborted.IsCancellationRequested then
                                 DeliveryInterruption.ClientDisconnected
                             else
                                 DeliveryInterruption.TransferDeadline)
                            context
                    // The writer closed a transfer it was still sending at the deadline.
                    | :? IOException
                    | :? HttpRequestException when expired () ->
                        RouteSupport.abort DeliveryInterruption.TransferDeadline context
                    // The writer stopped sending its reply, as when it exits part-way.
                    | :? IOException
                    | :? HttpRequestException ->
                        RouteSupport.abort DeliveryInterruption.WriterInterrupted context
        }

    let private writerPath (path: PathString) =
        path.StartsWithSegments(PathString "/api")
        || AuthMiddleware.interactiveRequest path
        || path.Value = HostPaths.providerSignOut.Path
        || HostPaths.health
           |> List.exists (fun probe ->
               probe.Public
               && probe.Target <> HealthTarget.Live
               && path.Value = probe.Route.Path)

    /// Front middleware with explicit inputs for the deadlines of a transfer and of any other exchange, and
    /// for how long it receives a refused body.
    let relayWithin
        (transferDeadline: TimeSpan)
        (ordinaryDeadline: TimeSpan)
        (refusedBodyWait: TimeSpan)
        (client: Client)
        (recovery: byte array)
        (context: HttpContext)
        (next: RequestDelegate)
        : Task =
        if writerPath context.Request.Path then
            match RequestTarget.relayable context with
            | Some target ->
                forward
                    transferDeadline
                    ordinaryDeadline
                    refusedBodyWait
                    client
                    recovery
                    target
                    context
                :> Task
            | None ->
                HttpHeaders.noStore context
                (RouteSupport.gateFailure context GateFailure.TargetRejected).ExecuteAsync context
        else
            next.Invoke context

    /// Front middleware: the writer answers the API, sign-in and dependency probes.
    let relay client recovery context next =
        relayWithin
            AdmissionPolicy.attachmentTransferDeadline
            AdmissionPolicy.relayDeadline
            AdmissionPolicy.refusedBodyWait
            client
            recovery
            context
            next
