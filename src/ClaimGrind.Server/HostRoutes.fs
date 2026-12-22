namespace ClaimGrind.Server

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Json


open System
open System.Security.Claims
open System.Threading.Tasks
open Microsoft.AspNetCore.Antiforgery
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.RateLimiting
open Microsoft.AspNetCore.WebUtilities
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.Server.Composition

module HostRoutes =
    let internal loginReturnProperties () =
        let properties = AuthenticationProperties()
        properties.RedirectUri <- "/"
        properties

    let private session configuration (context: HttpContext) =
        task {
            if not (ApiRoutes.handshake context) then
                return RouteSupport.hostFailure context HostFailureReason.ContractMismatch
            elif not (ApiRoutes.withoutRepresentation context) then
                return RouteSupport.hostFailure context HostFailureReason.InputInvalid
            else
                let! principal =
                    match configuration.Oidc, RequestGate.credentialMode context with
                    | Some oidc, CredentialMode.BrowserCookie ->
                        RequestGate.actorGet oidc configuration.Binding context
                    | None, _ -> Task.FromResult(Error GateFailure.SignInUnavailable)
                    | Some _, mode -> Task.FromResult(Error(RequestGate.unsupportedCredential mode))

                match principal |> Result.bind (ApiRoutes.admitPrincipal context) with
                | Error GateFailure.AdmissionRejected ->
                    return RouteSupport.gateFailure context GateFailure.AdmissionRejected
                | authenticated ->
                    let antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>()
                    let token = antiforgery.GetAndStoreTokens(context).RequestToken |> Option.ofObj

                    return
                        Endpoint.reply
                            Api.session
                            (Outcome.Succeeded(
                                Presented.create
                                    (fun reply ->
                                        ContextScreen.sessionView
                                            reply.Authenticated
                                            reply.ContractIdentity)
                                    {
                                        Authenticated = Result.isOk authenticated
                                        ContractIdentity = ContractIdentity.value
                                        AntiforgeryToken = token
                                    }
                            ))
                        |> fun reply -> RouteSupport.reply reply context
        }

    let private identityFailure =
        function
        | OidcDependencyFailure.Unavailable -> HostFailureReason.IdentityProviderUnavailable
        | OidcDependencyFailure.Untrusted -> HostFailureReason.IdentityProviderUntrusted

    let private endSession fallback (context: HttpContext) =
        task {
            match context.RequestServices.GetService<IssuerMetadata>() |> Option.ofObj with
            | Some issuer ->
                let! metadata = issuer.Get context.RequestAborted
                return metadata |> Result.map (fun value -> Uri value.EndSessionEndpoint)
            | None ->
                return
                    fallback
                    |> Option.map Ok
                    |> Option.defaultValue (Error OidcDependencyFailure.Unavailable)
        }

    let private logout configuration fallback (context: HttpContext) =
        task {
            if not (ApiRoutes.handshake context) then
                return RouteSupport.hostFailure context HostFailureReason.ContractMismatch
            elif not (ApiRoutes.withoutRepresentation context) then
                return RouteSupport.hostFailure context HostFailureReason.InputInvalid
            else
                match configuration.Oidc, RequestGate.credentialMode context with
                | Some oidc, CredentialMode.BrowserCookie ->
                    match! ApiRoutes.admit configuration context with
                    | Error reason -> return RouteSupport.gateFailure context reason
                    | Ok _ ->
                        match! HttpBody.readRequest Limits.MaximumRequestBytes context with
                        | Error problem -> return RouteSupport.inputFailure context problem
                        | Ok bytes ->
                            match
                                Codec.decode Limits.MaximumRequestBytes Api.logout.Input bytes
                            with
                            | Error _ ->
                                return
                                    RouteSupport.hostFailure context HostFailureReason.InputInvalid
                            | Ok _ ->
                                let! ticket =
                                    context.AuthenticateAsync(
                                        CookieAuthenticationDefaults.AuthenticationScheme
                                    )

                                let hint =
                                    match ticket.Properties with
                                    | null -> None
                                    | properties ->
                                        match
                                            properties.Items.TryGetValue
                                                AuthMiddleware.idTokenProperty
                                        with
                                        | true, NonNull token -> Some token
                                        | _ -> None

                                do!
                                    context.SignOutAsync(
                                        CookieAuthenticationDefaults.AuthenticationScheme
                                    )

                                context.User <- ClaimsPrincipal(ClaimsIdentity())

                                let! handoff =
                                    task {
                                        match hint with
                                        | None ->
                                            return
                                                LogoutHandoff.LocalOnly
                                                    LocalSignOutReason.NoProviderSession
                                        | Some token ->
                                            match! endSession fallback context with
                                            | Error OidcDependencyFailure.Unavailable ->
                                                return
                                                    LogoutHandoff.LocalOnly
                                                        LocalSignOutReason
                                                            .IdentityProviderUnavailable
                                            | Error OidcDependencyFailure.Untrusted ->
                                                return
                                                    LogoutHandoff.LocalOnly
                                                        LocalSignOutReason.IdentityProviderUntrusted
                                            | Ok endpoint ->
                                                let parameters =
                                                    dict
                                                        [
                                                            "client_id", oidc.ClientId
                                                            "id_token_hint", token
                                                            "post_logout_redirect_uri",
                                                            Uri(configuration.Binding.Origin, "/")
                                                                .AbsoluteUri
                                                        ]

                                                return
                                                    LogoutHandoff.Provider(
                                                        QueryHelpers.AddQueryString(
                                                            endpoint.AbsoluteUri,
                                                            parameters
                                                        )
                                                    )
                                    }

                                return
                                    Endpoint.reply
                                        Api.logout
                                        (Outcome.Succeeded(
                                            Presented.create
                                                (fun _ -> ContextScreen.logoutView ())
                                                handoff
                                        ))
                                    |> fun reply -> RouteSupport.reply reply context
                | _ -> return RouteSupport.hostFailure context HostFailureReason.SessionRejected
        }

    let health
        path
        cacheable
        (readiness: unit -> bool)
        (context: HttpContext)
        (next: RequestDelegate)
        : Task =
        task {
            if context.Request.Path.Value <> path then
                do! next.Invoke context
            elif HttpMethods.IsGet context.Request.Method then
                if not cacheable then
                    HttpHeaders.noStore context

                context.Response.StatusCode <- if readiness () then 200 else 503
            else
                do! (RouteSupport.methodRejected context "GET" []).ExecuteAsync context
        }

    /// The health answer on the writer's private socket: ready or not, and every reason why not.
    let healthReport (reasons: ReadinessReason list) =
        use stream = new IO.MemoryStream()

        do
            use writer = new System.Text.Json.Utf8JsonWriter(stream)
            writer.WriteStartObject()
            writer.WriteBoolean("ready", List.isEmpty reasons)
            writer.WriteStartArray "reasons"

            for reason in reasons do
                writer.WriteStringValue(ReadinessReason.token reason)

            writer.WriteEndArray()
            writer.WriteEndObject()

        stream.ToArray()

    /// The private health socket answers every health target with its reasons and nothing else.
    /// Connections on the front's socket pass on.
    let internal privateHealth
        (reasons: HealthTarget -> ReadinessReason list)
        (context: HttpContext)
        (next: RequestDelegate)
        : Task =
        let isHealth =
            context.Features.Get<Microsoft.AspNetCore.Connections.Features.IConnectionItemsFeature>()
            |> Option.ofObj
            |> Option.exists (fun feature -> feature.Items.ContainsKey HealthConnection.key)

        if not isHealth then
            next.Invoke context
        else
            HttpHeaders.noStore context

            match
                HostPaths.health
                |> List.tryFind (fun probe -> PathString probe.Route.Path = context.Request.Path)
            with
            | Some probe when HttpMethods.IsGet context.Request.Method ->
                let current = reasons probe.Target
                let body = healthReport current
                context.Response.StatusCode <- if List.isEmpty current then 200 else 503
                context.Response.ContentType <- "application/json"
                context.Response.Body.WriteAsync(body, 0, body.Length)
            | _ ->
                context.Response.StatusCode <- 404
                Task.CompletedTask

    let private workspaceDocument = obj ()

    let private reservedPath (path: PathString) =
        match Option.ofObj path.Value with
        | None -> false
        | Some pathValue ->
            pathValue.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
            || pathValue.StartsWith("/health", StringComparison.OrdinalIgnoreCase)
            || ([ "/assets"; "/locales"; "/auth" ]
                |> List.exists (PathString >> path.StartsWithSegments))

    let internal publicDocument
        (assets: PublicAssets.Inventory)
        (context: HttpContext)
        (next: RequestDelegate)
        : Task =
        match context.GetEndpoint() |> Option.ofObj with
        | Some endpoint when
            (HttpMethods.IsGet context.Request.Method
             || HttpMethods.IsHead context.Request.Method)
            && not (AuthMiddleware.interactiveRequest context.Request.Path)
            && (endpoint.Metadata
                |> Seq.exists (fun value -> obj.ReferenceEquals(value, workspaceDocument)))
            && not (reservedPath context.Request.Path)
            ->
            HttpHeaders.noStore context
            assets.ServeIndex context
        | _ -> next.Invoke context

    let private fallback (assets: PublicAssets.Inventory) (context: HttpContext) : Task =
        task {
            HttpHeaders.noStore context

            if reservedPath context.Request.Path then
                do!
                    (RouteSupport.hostFailure context HostFailureReason.EndpointMissing)
                        .ExecuteAsync
                        context
            else
                do! assets.ServeIndex context
        }

    let private attachmentViewer
        (viewer: PublicAssets.Viewer)
        (context: HttpContext)
        (next: RequestDelegate)
        : Task =
        task {
            if context.Request.Path.Value <> AttachmentTransport.viewerPath then
                do! next.Invoke context
            elif
                HttpMethods.IsGet context.Request.Method
                || HttpMethods.IsHead context.Request.Method
            then
                HttpHeaders.viewer viewer.ScriptHash context
                context.Response.ContentType <- "text/html; charset=utf-8"
                context.Response.ContentLength <- Nullable(int64 viewer.Bytes.Length)

                if HttpMethods.IsGet context.Request.Method then
                    do!
                        context.Response.Body
                            .WriteAsync(viewer.Bytes, context.RequestAborted)
                            .AsTask()
            else
                context.Response.StatusCode <- StatusCodes.Status405MethodNotAllowed
                context.Response.Headers.Allow <- "GET, HEAD"
        }

    let internal publicAssets (publicFiles: PublicAssets.Inventory) (application: WebApplication) =

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(attachmentViewer publicFiles.Viewer)
        )
        |> ignore

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(fun context next ->
                publicFiles.Serve(context, next))
        )
        |> ignore

        publicFiles

    /// Application routes need credentials, keys or storage, so only the writer maps them.
    let internal mapApplication
        configuration
        installationId
        endSessionEndpoint
        handlers
        withActor
        (application: WebApplication)
        =
        // The one place that attributes requests: every actor-bound call logs the requester the
        // core resolves, whichever route made it.
        let attributed (context: HttpContext) principal cancellation action =
            withActor
                principal
                (fun actor -> RequestLog.requester context actor)
                cancellation
                action

        for path, method, target in ApiRouting.routes do
            let handler =
                match target with
                | ApiRouting.Export ->
                    fun context -> ExportRoutes.handle configuration (attributed context) context
                | ApiRouting.Attachment transfer ->
                    fun context ->
                        task {
                            do!
                                AttachmentRoutes.handle
                                    transfer
                                    configuration
                                    installationId
                                    (attributed context)
                                    context

                            return Results.Empty
                        }
                | ApiRouting.Endpoint endpoint ->
                    match Api.identity endpoint with
                    | EndpointId.Host HostEndpoint.Session -> session configuration
                    | EndpointId.Host HostEndpoint.Logout -> logout configuration endSessionEndpoint
                    | EndpointId.Actor actor ->
                        fun context ->
                            ApiRoutes.handle
                                (handlers actor)
                                configuration
                                (attributed context)
                                context

            application.MapMethods(
                path,
                [| method.Method |],
                Func<HttpContext, Task<IResult>>(handler)
            )
            |> ignore

        application
            .MapGet(
                HostPaths.login.Path,
                Func<HttpContext, Task>(fun context ->
                    task {
                        HttpHeaders.noStore context

                        let! available =
                            task {
                                match
                                    context.RequestServices.GetService<IssuerMetadata>()
                                    |> Option.ofObj
                                with
                                | None -> return Ok()
                                | Some issuer ->
                                    let! answer = issuer.Get context.RequestAborted
                                    return answer |> Result.map ignore
                            }

                        match available with
                        | Error failure ->
                            do!
                                (RouteSupport.hostFailure context (identityFailure failure))
                                    .ExecuteAsync
                                    context
                        | Ok() ->
                            let properties = loginReturnProperties ()
                            let language = context.Request.Query["language"]

                            if
                                language.Count = 1
                                && List.contains language[0] LocalizationPolicy.languages
                            then
                                properties.Items["ui_locales"] <- language[0]

                            do! context.ChallengeAsync("OpenIdConnect", properties)
                    })
            )
            .RequireRateLimiting("login")
        |> ignore

    /// Every path no route claims.
    let internal mapMissing (application: WebApplication) =
        application.MapFallback(
            "/{**path}",
            RequestDelegate(fun context ->
                (RouteSupport.hostFailure context HostFailureReason.EndpointMissing).ExecuteAsync
                    context)
        )
        |> ignore

    /// Workspace documents and the missing-endpoint reply; the front maps them.
    let internal mapDocuments assets (application: WebApplication) =
        for pattern in
            [
                "/cases/{**path}"
                "/operations/{**path}"
                "/people/{**path}"
                "/work/{**path}"
            ] do
            application
                .MapFallback(pattern, RequestDelegate(fallback assets))
                .WithMetadata(workspaceDocument)
            |> ignore

        application.MapFallback(RequestDelegate(fallback assets)).WithMetadata(workspaceDocument)
        |> ignore

        mapMissing application
