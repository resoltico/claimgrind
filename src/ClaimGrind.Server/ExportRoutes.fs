namespace ClaimGrind.Server

open ClaimGrind.Domain

open System
open System.Globalization
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.Json
open ClaimGrind.Server.Composition

module internal ExportRoutes =
    let processingBudget = TimeSpan.FromSeconds 15.

    let private failure context value =
        RequestLog.reply
            (match value with
             | ExportFailure.Rejected _ -> ClaimGrind.Application.Contracts.ReplyKind.Rejected
             | _ -> ClaimGrind.Application.Contracts.ReplyKind.Failed)
            context

        ExportTransport.failure.Write value |> WebWire.reply

    let private failureReply value =
        {
            RouteReply.Response =
                RouteBody.Json
                    {
                        Class =
                            (match value with
                             | ExportFailure.Rejected _ ->
                                 ClaimGrind.Application.Contracts.ReplyKind.Rejected
                             | _ -> ClaimGrind.Application.Contracts.ReplyKind.Failed)
                        Fault =
                            (match value with
                             | ExportFailure.Failed fault -> Some fault
                             | _ -> None)
                        Wire = ExportTransport.failure.Write value
                    }
        }

    let private selection (context: HttpContext) =
        task {
            match! HttpBody.readRequest Limits.MaximumRequestBytes context with
            | Error problem -> return Error(RouteSupport.inputFailure context problem)
            | Ok bytes ->
                match Codec.decode Limits.MaximumRequestBytes ExportTransport.request bytes with
                | Error _ ->
                    return Error(RouteSupport.hostFailure context HostFailureReason.InputInvalid)
                | Ok value -> return Ok value
        }

    let private pageWindow (context: HttpContext) =
        let header name =
            match context.Request.Headers.TryGetValue name with
            | false, _ -> Ok None
            | true, values when values.Count = 1 ->
                match Option.ofObj values[0] with
                | Some text -> Ok(Some text)
                | None -> Error()
            | _ -> Error()

        match header ExportTransport.pageSizeHeader, header ExportTransport.afterHeader with
        | Ok None, Ok None -> Ok None
        | Ok(Some size), Ok after ->
            match Int32.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, count when
                count >= 1
                && count <= Paging.MaximumPageSize
                && (after
                    |> Option.forall (fun cursor ->
                        cursor.Length > 0
                        && cursor.Length <= ExportTransport.maximumContinuationCharacters))
                ->
                Ok(Some { Limit = count; After = after })
            | _ -> Error()
        | _ -> Error()

    let handle configuration withActor (context: HttpContext) =
        task {
            HttpHeaders.noStore context

            let window = pageWindow context

            if not (ApiRoutes.handshake context) then
                return RouteSupport.hostFailure context HostFailureReason.ContractMismatch
            elif not (ApiRoutes.withoutRepresentation context) || Result.isError window then
                return RouteSupport.hostFailure context HostFailureReason.InputInvalid
            else
                match! ApiRoutes.admit configuration context with
                | Error reason -> return RouteSupport.gateFailure context reason
                | Ok signedIn ->
                    match! selection context with
                    | Error result -> return result
                    | Ok selection ->
                        match ApiRoutes.installationBinding context, signedIn with
                        | None, _ ->
                            return RouteSupport.hostFailure context HostFailureReason.InputInvalid
                        | Some _, SignedIn.Unproven _ ->
                            return
                                RouteSupport.actorReply
                                    (failureReply (
                                        ExportFailure.Rejected(
                                            HumanReplies.transferRejection
                                                Service.Disclosure.unprovenRefusal
                                        )
                                    ))
                                    context
                        | Some installation, SignedIn.Proven principal ->
                            let window = window |> Result.defaultValue None
                            let principalKey = AuthenticatedPrincipals.key principal

                            let delivery =
                                context.RequestServices.GetRequiredService<CsvDeliveryAdmission>()

                            match delivery.TryAcquire principalKey with
                            | None ->
                                return
                                    RouteSupport.hostFailure context HostFailureReason.RateLimited
                            | Some reservation ->
                                try
                                    context.RequestServices
                                        .GetRequiredService<RequestCapacity>()
                                        .Own
                                        reservation
                                with error ->
                                    reservation.Dispose()
                                    raise error

                                let admission =
                                    context.RequestServices.GetRequiredService<PrincipalAdmission>()

                                let! lease =
                                    admission.Acquire(
                                        principalKey,
                                        RequestWorkload.Read,
                                        context.RequestAborted
                                    )

                                match lease with
                                | None ->
                                    return
                                        RouteSupport.hostFailure
                                            context
                                            HostFailureReason.RateLimited
                                | Some provider ->
                                    use _provider = provider

                                    let stopping =
                                        context.RequestServices
                                            .GetRequiredService<IHostApplicationLifetime>()
                                            .ApplicationStopping

                                    use budget =
                                        CancellationTokenSource.CreateLinkedTokenSource(
                                            context.RequestAborted,
                                            stopping
                                        )

                                    budget.CancelAfter(processingBudget)

                                    let! result =
                                        withActor
                                            (AuthenticatedPrincipals.key principal)
                                            budget.Token
                                            (fun services ->
                                                task {
                                                    if
                                                        not (
                                                            Service.matchesInstallation
                                                                services
                                                                installation
                                                        )
                                                    then
                                                        return
                                                            Error(
                                                                RouteSupport.hostFailure
                                                                    context
                                                                    HostFailureReason
                                                                        .InstallationMismatch
                                                            )
                                                    else
                                                        let services =
                                                            AuthenticatedPrincipals.serviceContext
                                                                principal
                                                                services
                                                            |> Service.withReadCancellation
                                                                budget.Token

                                                        let continuation =
                                                            window
                                                            |> Option.map (fun page ->
                                                                let digest =
                                                                    ExportTransport.request.Write
                                                                        selection
                                                                    |> CanonicalWriter.bytes
                                                                    |> System.Security
                                                                        .Cryptography
                                                                        .SHA256.HashData
                                                                    |> Convert.ToHexStringLower

                                                                {
                                                                    ExportContinuationRequest.SelectionDigest =
                                                                        digest
                                                                        + ":"
                                                                        + page.Limit.ToString(
                                                                            CultureInfo
                                                                                .InvariantCulture
                                                                        )
                                                                    After = page.After
                                                                })

                                                        let materialize snapshot after seal =
                                                            task {
                                                                let page =
                                                                    window
                                                                    |> Option.map (fun value ->
                                                                        { value with
                                                                            After = after
                                                                        })

                                                                let limit =
                                                                    window
                                                                    |> Option.map _.Limit
                                                                    |> Option.defaultValue
                                                                        Paging.MaximumPageSize

                                                                let! prepared =
                                                                    CsvExport.materializeWindow
                                                                        ExportTransport
                                                                            .MaximumObjectBytes
                                                                        page
                                                                        budget.Token
                                                                        (CsvExport.traversalAt
                                                                            limit
                                                                            snapshot
                                                                            selection)

                                                                return
                                                                    prepared
                                                                    |> Result.map (fun document ->
                                                                        {
                                                                            ExportCandidate.Body =
                                                                                {
                                                                                    Bytes =
                                                                                        document
                                                                                            .Bytes
                                                                                    NextCursor =
                                                                                        Option.map
                                                                                            seal
                                                                                            document
                                                                                                .NextCursor
                                                                                }
                                                                            RowCount =
                                                                                document.RowCount
                                                                            Manifest =
                                                                                document.Manifest
                                                                            CaseId =
                                                                                document.CaseId
                                                                        })
                                                            }

                                                        RouteSupport.markDispatched context

                                                        let! document =
                                                            task {
                                                                try
                                                                    match!
                                                                        Service.export
                                                                            services
                                                                            selection
                                                                            continuation
                                                                            budget.Token
                                                                            materialize
                                                                    with
                                                                    | Outcome.Succeeded result ->
                                                                        return result
                                                                    | Outcome.Rejected refusal ->
                                                                        return
                                                                            Error(
                                                                                ExportFailure
                                                                                    .Rejected(
                                                                                        HumanReplies
                                                                                            .transferRejection
                                                                                            refusal
                                                                                    )
                                                                            )
                                                                    | Outcome.Failed fault ->
                                                                        return
                                                                            Error(
                                                                                ExportFailure
                                                                                    .Failed
                                                                                    fault
                                                                            )
                                                                with
                                                                | :? OperationCanceledException when
                                                                    StorageFailureLog
                                                                        .clientDisconnected ()
                                                                    ->
                                                                    return
                                                                        raise (
                                                                            OperationCanceledException(
                                                                                context
                                                                                    .RequestAborted
                                                                            )
                                                                        )
                                                                | :? OperationCanceledException ->
                                                                    return
                                                                        Error(
                                                                            ExportFailure
                                                                                .ProcessingTimeout
                                                                                ExportAdvice
                                                                                    .processingTimeout
                                                                        )
                                                            }

                                                        RouteSupport.markCompleted context

                                                        return
                                                            match document with
                                                            | Error failure ->
                                                                Ok(failureReply failure)
                                                            | Ok document ->
                                                                Ok
                                                                    {
                                                                        RouteReply.Response =
                                                                            RouteBody.Csv(
                                                                                document,
                                                                                ExportTransport
                                                                                    .filename
                                                                                    selection,
                                                                                installation
                                                                            )
                                                                    }

                                                })

                                    match result with
                                    | Error refusal ->
                                        return RouteSupport.actorAdmission context refusal
                                    | Ok(Error refusal) -> return refusal
                                    | Ok(Ok reply) ->
                                        let result = RouteSupport.actorReply reply context
                                        // The request scope also covers failures before result execution.
                                        // A finished write releases the permit before request teardown.
                                        return
                                            { new IResult with
                                                member _.ExecuteAsync deliveryContext =
                                                    task {
                                                        use _delivery = reservation
                                                        do! result.ExecuteAsync deliveryContext
                                                    }
                                                    :> Task
                                            }
        }
