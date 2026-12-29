namespace ClaimGrind.Server

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.IO
open System.Threading
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open ClaimGrind.Server.Composition

[<RequireQualifiedAccess>]
type BodyProblem =
    | BodyTooLarge
    | BodyCancelled
    | BodyUnreadable

/// HTTP allocation and transport failure handling; pure payload decoding belongs to Wire.
module HttpBody =
    let internal declaredOverLimit (maximum: int64) (context: HttpContext) =
        context.Request.ContentLength
        |> Option.ofNullable
        |> Option.exists (fun length -> length > maximum)

    let internal closeHttp1 (context: HttpContext) =
        if
            HttpProtocol.IsHttp10 context.Request.Protocol
            || HttpProtocol.IsHttp11 context.Request.Protocol
        then
            context.Response.Headers.Connection <- "close"

    let internal closeIfDeclaredOverTransportLimit (context: HttpContext) =
        let activeLimit =
            context.Features.Get<IHttpMaxRequestBodySizeFeature>()
            |> Option.ofObj
            |> Option.bind (fun feature -> Option.ofNullable feature.MaxRequestBodySize)

        // Kestrel may retire the connection after an early reply, before the client sees EOF.
        if activeLimit |> Option.exists (fun maximum -> declaredOverLimit maximum context) then
            closeHttp1 context

    let internal setTransportLimit maximum (context: HttpContext) =
        match context.Features.Get<IHttpMaxRequestBodySizeFeature>() |> Option.ofObj with
        | Some feature when not feature.IsReadOnly ->
            // Kestrel counts HTTP/1 chunk syntax as body bytes. The bounded reader
            // below counts the admitted entity bytes and has its own deadline.
            feature.MaxRequestBodySize <-
                if context.Request.Headers.ContainsKey "Transfer-Encoding" then
                    Nullable()
                else
                    Nullable(int64 maximum)
        | Some _ -> invalidOp "Set body limits before consuming the request body."
        | None -> ()

    let internal readWithin limit (stream: Stream) (ct: CancellationToken) =
        task {
            if limit < 1 then
                invalidArg (nameof limit) "The request byte limit must be positive."

            try
                ct.ThrowIfCancellationRequested()
                use output = new MemoryStream()
                let buffer = Array.zeroCreate<byte> 4096
                let mutable total = 0
                let mutable complete = false

                while total <= limit && not complete do
                    let! count = stream.ReadAsync(buffer, 0, buffer.Length, ct)

                    if count = 0 then
                        complete <- true
                    elif count > limit - total then
                        total <- limit + 1
                    else
                        total <- total + count
                        output.Write(buffer, 0, count)

                ct.ThrowIfCancellationRequested()

                if total > limit then
                    return Error BodyProblem.BodyTooLarge
                else
                    return Ok(output.ToArray())
            with
            | :? Microsoft.AspNetCore.Http.BadHttpRequestException as failure when
                failure.StatusCode = 413
                ->
                return Error BodyProblem.BodyTooLarge
            | :? OperationCanceledException -> return Error BodyProblem.BodyCancelled
            | :? IOException -> return Error BodyProblem.BodyUnreadable
        }

    let readBounded limit stream (ct: CancellationToken) =
        task {
            use budget = CancellationTokenSource.CreateLinkedTokenSource ct
            budget.CancelAfter(TimeSpan.FromSeconds 10.)
            return! readWithin limit stream budget.Token
        }

    let stoppingToken (context: HttpContext) =
        let services = context.RequestServices

        if isNull (box services) then
            CancellationToken.None
        else
            services.GetService<IHostApplicationLifetime>()
            |> Option.ofObj
            |> Option.map _.ApplicationStopping
            |> Option.defaultValue CancellationToken.None

    /// Ends a refused HTTP/2 request only after its body or a short wait, once the reply is written.
    /// Kestrel resets a stream whose body is unread, and WebKit can then lose the reply although it has
    /// arrived whole (https://bugs.webkit.org/show_bug.cgi?id=177978). Remove this once WebKit, without
    /// it, shows the reply of 40 refused 3 MB uploads in a row; Playwright 1.66.1's lost 33 of 40.
    ///
    /// The wait alone bounds an admitted body, because a bound in bytes would bring the reset back on a
    /// fast connection; the route's own limit ends a longer one. Kestrel itself receives what is left of
    /// an HTTP/1.1 body.
    let internal receiveRefusedBody (limit: TimeSpan) (context: HttpContext) =
        task {
            if
                HttpProtocol.IsHttp2 context.Request.Protocol
                && not context.RequestAborted.IsCancellationRequested
            then
                let bodies = context.RequestServices.GetRequiredService<RefusedBodies<string>>()

                match
                    bodies.TryAcquire(ClientAddress.partition context.Connection.RemoteIpAddress)
                with
                | None -> ()
                | Some lease ->
                    use _lease = lease

                    use wait =
                        CancellationTokenSource.CreateLinkedTokenSource(
                            context.RequestAborted,
                            stoppingToken context
                        )

                    wait.CancelAfter limit

                    try
                        // The reply stays open meanwhile: WebKit can also lose the text of one that is
                        // complete before its request.
                        do! context.Response.Body.FlushAsync wait.Token
                        do! context.Request.Body.CopyToAsync(Stream.Null, wait.Token)
                    with
                    | :? OperationCanceledException
                    | :? IOException -> ()
        }

    /// Receives and discards the rest of a transfer that the writer refused part-way, after its reply is
    /// written. The front passes a reply on only once it has sent the whole body, and Kestrel receives
    /// what a handler leaves for a few seconds only; a slower client would lose the reason.
    ///
    /// The transfer's own deadline ends this, and one more maximum body bounds one without a declared
    /// length. The caller has given back its transfer place; the request keeps its ingress slot, its
    /// principal's request slot and one of the refused bodies' own places. Without such a place the
    /// connection ends as Kestrel ends it.
    let internal receiveRefusedTransfer
        (principal: PrincipalKey)
        (maximum: int)
        (context: HttpContext)
        (deadline: CancellationToken)
        =
        task {
            let bodies =
                context.RequestServices.GetRequiredService<RefusedBodies<PrincipalKey>>()

            match bodies.TryAcquire principal with
            | None -> ()
            | Some lease ->
                use _lease = lease

                try
                    do! context.Response.Body.FlushAsync deadline
                    let buffer = Array.zeroCreate<byte> 8192
                    let mutable remaining = maximum
                    let mutable more = true

                    while more && remaining > 0 do
                        let! count = context.Request.Body.ReadAsync(Memory<byte> buffer, deadline)
                        more <- count > 0
                        remaining <- remaining - count
                with
                | :? OperationCanceledException
                | :? IOException -> ()
        }

    let readRequest limit (context: HttpContext) =
        task {
            setTransportLimit limit context

            use linked =
                CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted,
                    stoppingToken context
                )

            return! readBounded limit context.Request.Body linked.Token
        }
