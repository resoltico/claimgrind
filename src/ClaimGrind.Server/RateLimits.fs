namespace ClaimGrind.Server

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation


open System
open System.Globalization
open System.Text
open System.Text.Encodings.Web
open System.Threading
open System.Threading.RateLimiting
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.RateLimiting
open Microsoft.Extensions.Primitives
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.Server.Composition

/// One process-wide budget, including cookie authentication and OIDC callbacks.
type internal DynamicIngress() =
    let limiter =
        new ConcurrencyLimiter(
            ConcurrencyLimiterOptions(PermitLimit = AdmissionPolicy.ingress, QueueLimit = 0)
        )

    member _.Acquire() =
        use _wait = AdmissionLease.observeWait AdmissionGate.Ingress
        limiter.AttemptAcquire(1)

    interface IDisposable with
        member _.Dispose() = limiter.Dispose()

type internal AuthenticationAdmission(stopping: CancellationToken) =
    let cookie =
        AdmissionLease.limiter AdmissionPolicy.cookieAuthentication AdmissionPolicy.ingress

    let bearer =
        AdmissionLease.limiter AdmissionPolicy.bearerAuthentication AdmissionPolicy.ingress

    let interactive =
        AdmissionLease.limiter AdmissionPolicy.interactiveAuthentication AdmissionPolicy.ingress

    let closed = new CancellationTokenSource()
    let closure = closed.Token
    let mutable disposed = 0

    member _.Run(context: HttpContext, action: IDisposable -> Task<'value>) =
        task {
            let gate, limiter =
                if AuthMiddleware.interactiveRequest context.Request.Path then
                    AdmissionGate.Interactive, interactive
                elif RequestGate.credentialMode context = CredentialMode.Bearer then
                    AdmissionGate.Bearer, bearer
                else
                    AdmissionGate.Cookie, cookie

            let client = context.RequestAborted

            let clientCancelled () =
                client.IsCancellationRequested && not stopping.IsCancellationRequested

            let! acquired =
                task {
                    use _wait = AdmissionLease.observeWait gate

                    if Volatile.Read(&disposed) <> 0 then
                        return None
                    else
                        use deadline = new CancellationTokenSource()

                        use waiting =
                            CancellationTokenSource.CreateLinkedTokenSource(
                                [| client; stopping; closure; deadline.Token |]
                            )

                        try
                            deadline.CancelAfter AdmissionPolicy.authenticationQueueWait
                            let! lease = limiter.AcquireAsync(1, waiting.Token)
                            // The waiting deadline must never become an active provider-work deadline.
                            deadline.CancelAfter Timeout.InfiniteTimeSpan

                            if waiting.IsCancellationRequested then
                                lease.Dispose()
                                return raise (OperationCanceledException(waiting.Token))
                            elif not lease.IsAcquired then
                                lease.Dispose()
                                return None
                            else
                                return Some lease
                        with
                        | :? OperationCanceledException as error when
                            error.CancellationToken = waiting.Token && clientCancelled ()
                            ->
                            return raise (OperationCanceledException(client))
                        | :? OperationCanceledException
                        | :? ObjectDisposedException -> return None
                }

            match acquired with
            | None -> return None
            | Some lease ->
                let active = AdmissionLease.observeWork gate

                use owner =
                    AdmissionLease.once (fun () ->
                        try
                            lease.Dispose()
                        finally
                            active.Dispose())

                let activeClient = context.RequestAborted

                if activeClient.IsCancellationRequested && not stopping.IsCancellationRequested then
                    activeClient.ThrowIfCancellationRequested()

                if
                    activeClient.IsCancellationRequested
                    || stopping.IsCancellationRequested
                    || Volatile.Read(&disposed) <> 0
                then
                    return None
                else
                    let! value = action owner
                    return Some value
        }

    interface IDisposable with
        member _.Dispose() =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                closed.Cancel()
                cookie.Dispose()
                bearer.Dispose()
                interactive.Dispose()
                closed.Dispose()
                // Active owners retain their leases and existing provider cleanup lifetime.


module internal RateLimits =
    let private rateLimited = HostFailureReason.RateLimited
    let private recoveryKey = "host." + HostFailureReason.code rateLimited

    let private recoveryLanguage (context: HttpContext) =
        let requested = context.Request.Query["language"]

        let explicit =
            if requested.Count = 1 then
                LocalizationPolicy.tryLanguage (string requested[0])
            else
                None

        explicit
        |> Option.orElseWith (fun () ->
            context.Request.GetTypedHeaders().AcceptLanguage
            |> Seq.filter (fun entry -> entry.Quality.GetValueOrDefault(1.) > 0.)
            |> Seq.sortByDescending (fun entry -> entry.Quality.GetValueOrDefault(1.))
            |> Seq.tryPick (fun entry -> LocalizationPolicy.tryLanguage (string entry.Value)))
        |> Option.defaultValue LocalizationPolicy.defaultLanguage

    let private recoveryDocuments =
        let english = lazy (NativeCatalog.core LocalizationPolicy.defaultLanguage)

        LocalizationPolicy.languageOptions
        |> List.map (fun option ->
            option.value,
            lazy
                (let messages, _ =
                    LocalizationPolicy.load
                        option.value
                        [ english.Value ]
                        [ NativeCatalog.core option.value ]

                 let text key =
                     HtmlEncoder.Default.Encode messages[key]

                 let language = HtmlEncoder.Default.Encode option.value
                 let direction = HtmlEncoder.Default.Encode option.direction

                 $"""<!doctype html>
<html lang="{language}" dir="{direction}">
  <head>
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1" />
    <title>ClaimGrind</title>
  </head>
  <body>
    <main>
      <h1 id="sign-in-incomplete" data-sign-in-rate-limited>{text recoveryKey}</h1>
      <a id="restart-sign-in" href="{HostPaths.login.Path}?language={language}">{text "requesterState.SIGN_IN_REQUIRED.label"}</a>
      <a href="/">{text "host.recoveryReload"}</a>
    </main>
  </body>
</html>"""
                 |> Encoding.UTF8.GetBytes))
        |> Map.ofList

    let private busyWithRetry (seconds: string) (context: HttpContext) : Task =
        if
            AuthMiddleware.loginRequest context.Request.Path
            && HttpMethods.IsGet context.Request.Method
        then
            let language = recoveryLanguage context
            context.Response.StatusCode <- HostFailureReason.status rateLimited
            context.Response.Headers.ContentLanguage <- StringValues language
            context.Response.Headers.RetryAfter <- StringValues seconds
            RequestLog.hostReason rateLimited context
            AuthMiddleware.writeRecovery context recoveryDocuments[language].Value
        else
            (RouteSupport.hostFailure context rateLimited).ExecuteAsync context

    let private busy = busyWithRetry "1"

    /// A client's own share comes first, so requests beyond it never take a process-wide slot.
    let ingress (context: HttpContext) (next: RequestDelegate) : Task =
        task {
            let clients = context.RequestServices.GetRequiredService<ClientRequests>()

            match
                clients.TryAcquire(ClientAddress.partition context.Connection.RemoteIpAddress)
            with
            | None -> do! busy context
            | Some client ->
                use _client = client
                let limiter = context.RequestServices.GetRequiredService<DynamicIngress>()
                use lease = limiter.Acquire()

                if lease.IsAcquired then
                    use _active = AdmissionLease.observeWork AdmissionGate.Ingress
                    do! next.Invoke context
                else
                    do! busy context
        }

    /// Register on the root builder so WebApplication cannot insert authentication ahead of guards.
    /// Cookie authentication releases before actor work; interactive handlers retain their owner.
    /// A pure bearer request authenticates inside the actor endpoint after verifying its shape.
    let authentication (application: WebApplication) =
        let capacityKey = obj ()

        let bearer (context: HttpContext) =
            not (AuthMiddleware.interactiveRequest context.Request.Path)
            && RequestGate.credentialMode context = CredentialMode.Bearer

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(fun context next ->
                task {
                    if bearer context then
                        do! next.Invoke context
                    else
                        let budget =
                            context.RequestServices.GetRequiredService<AuthenticationAdmission>()

                        let! result =
                            budget.Run(
                                context,
                                fun owner ->
                                    task {
                                        context.Items[capacityKey] <- owner

                                        try
                                            do! next.Invoke context
                                        finally
                                            context.Items.Remove capacityKey |> ignore
                                    }
                            )

                        if result.IsNone then
                            do! busy context
                })
        )
        |> ignore

        application.UseAuthentication() |> ignore

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(fun context next ->
                if
                    not (bearer context || AuthMiddleware.interactiveRequest context.Request.Path)
                then
                    match context.Items.TryGetValue capacityKey with
                    | true, (:? IDisposable as owner) -> owner.Dispose()
                    | _ -> invalidOp "Authentication capacity has no request owner."

                next.Invoke context)
        )
        |> ignore

    let configure (limits: RequestGateLimits) (services: IServiceCollection) =
        services.AddSingleton<DynamicIngress>() |> ignore
        services.AddSingleton<ClientRequests>() |> ignore
        services.AddSingleton<AttachmentTransferAdmission>() |> ignore
        services.AddSingleton<RefusedBodies<PrincipalKey>>() |> ignore
        services.AddSingleton<UploadBudget>() |> ignore
        services.AddSingleton<ChangeBudget>() |> ignore
        services.AddSingleton<CsvDeliveryAdmission>() |> ignore
        services.AddSingleton<InFlightRequests>() |> ignore

        services.AddSingleton<AuthenticationAdmission>(fun provider ->
            new AuthenticationAdmission(
                provider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping
            ))
        |> ignore

        services.AddScoped<RequestCapacity>() |> ignore

        services.AddSingleton<PrincipalAdmission>(fun _ ->
            new PrincipalAdmission(limits.CorePermitLimit, limits.CoreQueueLimit))
        |> ignore

        services.AddRateLimiter(fun options ->
            options.RejectionStatusCode <- StatusCodes.Status429TooManyRequests

            options.OnRejected <-
                Func<OnRejectedContext, CancellationToken, ValueTask>(fun rejected _ ->
                    let seconds =
                        match rejected.Lease.TryGetMetadata MetadataName.RetryAfter with
                        | true, delay -> max 1 (int (Math.Ceiling delay.TotalSeconds))
                        | false, _ -> 1

                    ValueTask(
                        busyWithRetry
                            (seconds.ToString(CultureInfo.InvariantCulture))
                            rejected.HttpContext
                    ))

            // Each client has its own sign-in bucket, so one host cannot spend everyone's.
            options.AddPolicy(
                "login",
                fun (context: HttpContext) ->
                    RateLimitPartition.GetTokenBucketLimiter(
                        ClientAddress.partition context.Connection.RemoteIpAddress,
                        fun _ ->
                            TokenBucketRateLimiterOptions(
                                TokenLimit = limits.LoginPermitLimit,
                                TokensPerPeriod = 1,
                                ReplenishmentPeriod =
                                    TimeSpan.FromMinutes(1. / float limits.LoginPermitLimit),
                                AutoReplenishment = true,
                                QueueLimit = 0
                            )
                    )
            )
            |> ignore)
        |> ignore
