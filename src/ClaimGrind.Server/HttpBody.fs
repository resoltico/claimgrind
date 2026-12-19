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

    /// Read only enough of an authenticated, already refused request to let its client see the reply.
    let drainOversizedRequest (context: HttpContext) =
        task {
            closeHttp1 context

            let declared = context.Request.ContentLength

            match context.Features.Get<IHttpMaxRequestBodySizeFeature>() |> Option.ofObj with
            | Some feature when not feature.IsReadOnly -> feature.MaxRequestBodySize <- declared
            | _ -> ()

            use deadline =
                CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted,
                    stoppingToken context
                )

            deadline.CancelAfter(TimeSpan.FromSeconds 2.)
            let buffer = Array.zeroCreate<byte> 4096
            let maximum = 1_048_576L

            let mutable remaining =
                declared
                |> Option.ofNullable
                |> Option.defaultValue maximum
                |> min maximum
                |> int

            try
                while remaining > 0 do
                    let! size =
                        context.Request.Body.ReadAsync(
                            buffer.AsMemory(0, min remaining buffer.Length),
                            deadline.Token
                        )

                    remaining <- if size = 0 then 0 else remaining - size
            with
            | :? OperationCanceledException when deadline.IsCancellationRequested -> ()
            | :? IOException -> ()
        }

    let completeRead context result =
        task {
            match result with
            | Error BodyProblem.BodyTooLarge -> do! drainOversizedRequest context
            | _ -> ()

            return result
        }

    let readRequest limit (context: HttpContext) =
        task {
            setTransportLimit limit context

            use linked =
                CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted,
                    stoppingToken context
                )

            let! result = readBounded limit context.Request.Body linked.Token
            return! completeRead context result
        }
