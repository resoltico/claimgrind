namespace ClaimGrind.Cli

open System
open System.Globalization
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Threading
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Wire

[<RequireQualifiedAccess; NoEquality; NoComparison>]
type internal ExportDownloadFailure =
    | Local of CliFailure
    | Service of CliReply
    | Export of ExportFailure

module internal ExportBinaryCall =
    let private invalid = Error(ExportDownloadFailure.Local CliFailure.InvalidResponse)

    let read
        frame
        selection
        (window: ExportPageWindow option)
        (installation: Guid)
        (response: HttpResponseMessage)
        token
        =
        task {
            let headers = response.Content.Headers

            if RemoteServiceCall.acceptsJsonMedia headers then
                do! response.Content.LoadIntoBufferAsync(int64 Limits.MaximumResponseBytes, token)
                let! bytes = response.Content.ReadAsByteArrayAsync token

                match StrictJson.read Limits.MaximumResponseBytes bytes with
                | Ok value ->
                    match ExportTransport.failure.Read "$" value with
                    | Ok failure when
                        ApplicationReplyHttp.ofReply (ExportTransport.failureReply failure) =
                            int response.StatusCode
                        ->
                        return Error(ExportDownloadFailure.Export failure)
                    | _ ->
                        return
                            RemoteServiceCall.readHostFailure frame response value
                            |> ExportDownloadFailure.Service
                            |> Error
                | Error _ -> return invalid
            else
                let next = RemoteServiceCall.singleton ExportTransport.nextHeader response.Headers

                let validCursor =
                    match
                        RemoteServiceCall.singleton ExportTransport.completeHeader response.Headers
                    with
                    | Some value when value = ExportTransport.completeValue ->
                        not (response.Headers.Contains ExportTransport.nextHeader)
                    | Some value when value = ExportTransport.continuingValue ->
                        window.IsSome
                        && (next
                            |> Option.exists (fun cursor ->
                                cursor.Length > 0
                                && cursor.Length <= ExportTransport.maximumContinuationCharacters))
                    | _ -> false

                let uncached =
                    response.Headers.CacheControl
                    |> Option.ofObj
                    |> Option.exists (fun cache -> cache.NoStore && cache.NoTransform)

                let length = headers.ContentLength

                if
                    response.StatusCode <> HttpStatusCode.OK
                    || not uncached
                    || not validCursor
                    || RemoteServiceCall.singleton
                        ExportTransport.installationHeader
                        response.Headers
                       <> Some(installation.ToString("D"))
                    || RemoteServiceCall.singleton "Content-Type" headers
                       <> Some ExportTransport.mediaType
                    || RemoteServiceCall.singleton "Content-Encoding" headers <> Some "identity"
                    || RemoteServiceCall.singleton "Content-Disposition" headers
                       <> Some(ExportTransport.disposition (ExportTransport.filename selection))
                    || not length.HasValue
                    || length.Value <= 0L
                    || length.Value > int64 ExportTransport.MaximumObjectBytes
                then
                    return invalid
                else
                    use! stream = response.Content.ReadAsStreamAsync token
                    let bytes = GC.AllocateUninitializedArray<byte>(int length.Value)
                    do! stream.ReadExactlyAsync(bytes.AsMemory(), token)
                    let! extra = stream.ReadAsync((Array.zeroCreate<byte> 1).AsMemory(), token)

                    return if extra = 0 then Ok(bytes, next) else invalid
        }

    let download
        (client: HttpClient)
        (access: RemoteServiceCall.Access)
        frame
        selection
        (window: ExportPageWindow option)
        (cancelled: CancellationToken)
        =
        task {
            match access.InstallationId with
            | None -> return Error(ExportDownloadFailure.Local CliFailure.Internal)
            | Some installation ->
                use deadline = HttpRequestDeadline.link client cancelled

                try
                    use request =
                        new HttpRequestMessage(
                            ExportTransport.method,
                            Uri(access.Service, ExportTransport.path)
                        )

                    request.Headers.Authorization <- access.Authorization

                    request.Headers.Add(
                        ExportTransport.installationHeader,
                        installation.ToString("D")
                    )

                    request.Headers.Add("ClaimGrind-Contract", ContractIdentity.value)

                    request.Headers.Accept.Add(
                        MediaTypeWithQualityHeaderValue ExportTransport.successMediaType
                    )

                    request.Headers.Accept.Add(MediaTypeWithQualityHeaderValue "application/json")

                    window
                    |> Option.iter (fun page ->
                        request.Headers.Add(
                            ExportTransport.pageSizeHeader,
                            page.Limit.ToString(CultureInfo.InvariantCulture)
                        )

                        page.After
                        |> Option.iter (fun cursor ->
                            request.Headers.Add(ExportTransport.afterHeader, cursor)))

                    let content =
                        new ByteArrayContent(
                            WireWriter.bytes (ExportTransport.request.Write selection)
                        )

                    content.Headers.ContentType <- MediaTypeHeaderValue "application/json"
                    request.Content <- content

                    use! response =
                        client.SendAsync(
                            request,
                            HttpCompletionOption.ResponseHeadersRead,
                            deadline.Token
                        )

                    return! read frame selection window installation response deadline.Token
                with
                | :? OperationCanceledException when cancelled.IsCancellationRequested ->
                    return Error(ExportDownloadFailure.Local CliFailure.Cancelled)
                | :? IO.EndOfStreamException -> return invalid
                | :? OperationCanceledException
                | :? HttpRequestException
                | :? IO.IOException
                | :? InvalidOperationException ->
                    return Error(ExportDownloadFailure.Local CliFailure.ServiceUnavailable)
        }
