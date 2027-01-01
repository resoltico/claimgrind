namespace ClaimGrind.Cli

open System
open System.Globalization
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Threading
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Json
open ClaimGrind.Wire

[<RequireQualifiedAccess; NoEquality; NoComparison>]
type internal AttachmentDownloadFailure =
    | Local of CliFailure
    | Host of HostFailure * contractIdentity: string option
    | Refused of AttachmentTransferFailure
    | Access of CliReply

module internal AttachmentBinaryCall =
    let private invalid =
        Error(AttachmentDownloadFailure.Local CliFailure.InvalidResponse)

    let private length (header: string) =
        match Int32.TryParse(header, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, length when
            length <= AttachmentLimits.FileBytes
            && header = length.ToString(CultureInfo.InvariantCulture)
            ->
            Some length
        | _ -> None

    let internal receive
        installation
        (selection: AttachmentReadRequest)
        delivery
        (response: HttpResponseMessage)
        (token: CancellationToken)
        =
        task {
            let expectedCase =
                match selection.Target with
                | CaseSelector.Id id -> Some((CaseId.value id).ToString("D"))
                | CaseSelector.Reference _ -> None

            let headers = response.Content.Headers

            let uncached =
                response.Headers.CacheControl
                |> Option.ofObj
                |> Option.exists (fun cache -> cache.NoStore && cache.NoTransform)

            if RemoteServiceCall.acceptsJsonMedia headers then
                do! response.Content.LoadIntoBufferAsync(int64 Limits.MaximumResponseBytes, token)
                let! bytes = response.Content.ReadAsByteArrayAsync token

                return
                    match StrictJson.read Limits.MaximumResponseBytes bytes with
                    | Ok value ->
                        match
                            AttachmentTransport.failure.Read "$" value,
                            HostFailureCodecs.reply.Read "$" value
                        with
                        | Ok failure, _ when
                            ApplicationReplyHttp.ofReply (AttachmentTransport.failureReply failure) =
                                int response.StatusCode
                            && RemoteServiceCall.confirms installation response
                            ->
                            Error(AttachmentDownloadFailure.Refused failure)
                        | _, Ok failure when
                            HostFailureCodecs.matchesStatus (int response.StatusCode) failure
                            ->
                            Error(
                                AttachmentDownloadFailure.Host(
                                    failure,
                                    RemoteServiceCall.hostContractIdentity failure response
                                )
                            )
                        | _ -> invalid
                    | Error _ -> invalid
            elif
                response.StatusCode <> HttpStatusCode.OK
                || RemoteServiceCall.singleton "Content-Type" headers
                   <> Some AttachmentTransport.downloadMediaType
                || expectedCase.IsNone
                || RemoteServiceCall.singleton AttachmentTransport.caseHeader response.Headers
                   <> expectedCase
                || RemoteServiceCall.singleton AttachmentTransport.attachmentHeader response.Headers
                   <> Some(AttachmentId.format selection.AttachmentId)
                || not uncached
                || not (RemoteServiceCall.confirms installation response)
                || RemoteServiceCall.singleton "Content-Encoding" headers <> Some "identity"
                || not (
                    RemoteServiceCall.singleton "Content-Disposition" headers
                    |> Option.exists (
                        (=) (AttachmentIntent.name delivery |> AttachmentTransport.disposition)
                    )
                )
            then
                return invalid
            else
                match
                    RemoteServiceCall.singleton "Content-Length" headers |> Option.bind length,
                    RemoteServiceCall.singleton AttachmentTransport.digestHeader response.Headers
                with
                | Some length, Some digest when
                    int64 length = AttachmentIntent.length delivery
                    && digest =
                        (AttachmentIntent.digest delivery |> AttachmentTransport.contentDigest)
                    ->
                    let bytes = GC.AllocateUninitializedArray<byte> length
                    use! body = response.Content.ReadAsStreamAsync token
                    do! body.ReadExactlyAsync(bytes.AsMemory(), token)
                    let extra = Array.zeroCreate<byte> 1
                    let! remaining = body.ReadAsync(extra.AsMemory(), token)

                    if
                        remaining <> 0
                        || digest
                           <> (AttachmentDigest.hash (ReadOnlySpan<byte> bytes)
                               |> AttachmentTransport.contentDigest)
                    then
                        return invalid
                    else
                        return Ok bytes
                | _ -> return invalid
        }

    let download
        (client: HttpClient)
        (access: RemoteServiceCall.Access)
        (selection: AttachmentReadRequest)
        (delivery: AttachmentIntent)
        (cancelled: CancellationToken)
        =
        task {
            match access.InstallationId with
            | None -> return Error(AttachmentDownloadFailure.Local CliFailure.Internal)
            | Some installation ->
                use deadline = HttpRequestDeadline.link client cancelled

                try
                    use request =
                        new HttpRequestMessage(
                            AttachmentTransport.method,
                            Uri(access.Service, AttachmentTransport.downloadPath)
                        )

                    request.Headers.Authorization <- access.Authorization
                    request.Headers.Add(HttpNames.InstallationHeader, installation.ToString("D"))
                    request.Headers.Add(HttpNames.ContractHeader, ContractIdentity.value)

                    request.Headers.Accept.Add(
                        MediaTypeWithQualityHeaderValue AttachmentTransport.downloadMediaType
                    )

                    request.Headers.Accept.Add(MediaTypeWithQualityHeaderValue "application/json")

                    let content =
                        new ByteArrayContent(
                            WireWriter.bytes (AttachmentTransport.request.Write selection)
                        )

                    content.Headers.ContentType <- MediaTypeHeaderValue "application/json"
                    request.Content <- content

                    use! response =
                        client.SendAsync(
                            request,
                            HttpCompletionOption.ResponseHeadersRead,
                            deadline.Token
                        )

                    return! receive installation selection delivery response deadline.Token
                with
                | :? OperationCanceledException when cancelled.IsCancellationRequested ->
                    return Error(AttachmentDownloadFailure.Local CliFailure.Cancelled)
                | :? IO.EndOfStreamException -> return invalid
                | :? OperationCanceledException
                | :? HttpRequestException
                | :? IO.IOException
                | :? InvalidOperationException ->
                    return Error(AttachmentDownloadFailure.Local CliFailure.ServiceUnavailable)
        }
