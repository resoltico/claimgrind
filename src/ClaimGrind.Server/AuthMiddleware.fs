namespace ClaimGrind.Server

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Security.Claims
open System.Net.Http
open System.Net.Security
open System.Security.Cryptography.X509Certificates
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.WebUtilities
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.Authentication.JwtBearer
open Microsoft.AspNetCore.Authentication.OpenIdConnect
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options
open Microsoft.IdentityModel.Tokens
open ClaimGrind.HostSecurity

module AuthMiddleware =
    [<Literal>]
    let BearerScheme = "ClaimGrind.Bearer"

    /// The ID token of a sign-in that approves one change, presented beside the person's credential.
    let internal ApprovalScheme = "ClaimGrind.Approval"

    /// The sign-in that approves one change in the browser.
    let internal BrowserApprovalScheme = "ClaimGrind.BrowserApproval"

    /// The language a sign-in starts in, for the provider's page.
    let internal LanguageProperty = "ui_locales"

    let internal loginRequest (path: PathString) =
        path.Equals(PathString HostPaths.login.Path)

    let internal interactiveRequest (path: PathString) =
        HostPaths.authentication
        |> List.exists (fun candidate ->
            String.Equals(candidate.Path, path.Value, StringComparison.OrdinalIgnoreCase))

    /// The writer has no public assets. It answers a refused sign-in with this header and no body,
    /// and the front renders its own recovery document in that reply.
    [<Literal>]
    let RecoveryDocumentHeader = "ClaimGrind-Recovery-Document"

    let internal writeRecovery (context: HttpContext) (document: byte array) =
        context.Response.ContentType <- "text/html; charset=utf-8"
        context.Response.Headers["Referrer-Policy"] <- "no-referrer"
        HttpHeaders.noStore context
        context.Response.ContentLength <- Nullable(int64 document.Length)
        context.Response.Body.WriteAsync(document, context.RequestAborted).AsTask()

    let internal syntheticTrustHandler (root: X509Certificate2) =
        let handler = new HttpClientHandler(AllowAutoRedirect = false)

        handler.ServerCertificateCustomValidationCallback <-
            Func<HttpRequestMessage, X509Certificate2, X509Chain, SslPolicyErrors, bool>
                (fun _ certificate _ errors ->
                    if
                        (errors &&& SslPolicyErrors.RemoteCertificateNotAvailable)
                        <> SslPolicyErrors.None
                        || (errors &&& SslPolicyErrors.RemoteCertificateNameMismatch)
                           <> SslPolicyErrors.None
                    then
                        false
                    else
                        TlsCertificatePurpose.customRootServerAuthentication root certificate)

        handler

    let internal productionTrustHandler () =
        new HttpClientHandler(AllowAutoRedirect = false, CheckCertificateRevocationList = true)

    let internal idTokenProperty = BrowserTicket.idTokenProperty

    let private requireHuman (configuration: OidcConfiguration) (context: TokenValidatedContext) =
        match context.Principal |> Option.ofObj with
        | Some principal ->
            match PrincipalIdentity.fromBrowserSession configuration.Issuer principal with
            | Error _ ->
                context.Fail(AuthenticationFailure.token AuthenticationFailure.SubjectInvalid)
            | Ok _ ->
                let refuse failure =
                    context.Fail(AuthenticationFailure.token failure)

                match
                    context.Properties,
                    context.TokenEndpointResponse,
                    PrincipalIdentity.browserSignIn configuration.AcceptedMethods principal
                with
                | NonNull properties, NonNull response, Some signIn ->
                    match BrowserTicket.takeStart properties, response.IdToken with
                    // The request asks for a new authentication, but it reaches the provider through
                    // the browser, and a provider may answer from a session it already holds.
                    | Some started, _ when
                        not (
                            ClaimGrind.Application.HumanAuthentication.during
                                started
                                (ClaimGrind.Application.PersonSignIn.authentication signIn)
                        )
                        ->
                        refuse AuthenticationFailure.AuthenticationStale
                    | Some _, NonNull token when not (String.IsNullOrWhiteSpace token) ->
                        match signIn with
                        | ClaimGrind.Application.PersonSignIn.Proven _ -> ()
                        | ClaimGrind.Application.PersonSignIn.Unproven _ ->
                            ClaimGrind.Application.Runtime.reportSecurityEvent
                                ClaimGrind.Application.Contracts.SecurityEvent.SecondFactorMissing

                        let cookies =
                            context.HttpContext.RequestServices
                                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                                .Get(CookieAuthenticationDefaults.AuthenticationScheme)

                        if not (isNull cookies.SessionStore) then
                            BrowserTicket.recordSignIn properties signIn

                            BrowserTicket.recordProviderSession
                                properties
                                (PrincipalIdentity.providerSession principal)

                            properties.Items[idTokenProperty] <- token
                    | _ -> refuse AuthenticationFailure.PrincipalInvalid
                | _ -> refuse AuthenticationFailure.PrincipalInvalid
        | None -> context.Fail(AuthenticationFailure.token AuthenticationFailure.SubjectInvalid)

        Task.CompletedTask

    let private cookie absolute (options: CookieAuthenticationOptions) =
        options.Cookie.Name <- "__Host-ClaimGrindSession"
        options.Cookie.HttpOnly <- true
        options.Cookie.IsEssential <- true
        options.Cookie.SecurePolicy <- Microsoft.AspNetCore.Http.CookieSecurePolicy.Always
        // Documents are static and every request that uses the session is a same-origin fetch,
        // so no cross-site navigation, including the sign-in callback's redirect, needs it.
        options.Cookie.SameSite <- Microsoft.AspNetCore.Http.SameSiteMode.Strict
        options.Cookie.Path <- "/"
        options.SlidingExpiration <- false
        options.ExpireTimeSpan <- absolute

        // A completed OIDC challenge creates a new ticket, even if this browser
        // still holds a previous session cookie. Correlation and nonce cookies are unchanged.
        let cookies = Microsoft.AspNetCore.Authentication.Cookies.ChunkingCookieManager()

        options.CookieManager <-
            { new Microsoft.AspNetCore.Authentication.Cookies.ICookieManager with
                member _.GetRequestCookie(context, key) =
                    if context.Request.Path = PathString HostPaths.signInCallback.Path then
                        null
                    else
                        cookies.GetRequestCookie(context, key)

                member _.AppendResponseCookie(context, key, value, settings) =
                    cookies.AppendResponseCookie(context, key, value, settings)

                member _.DeleteCookie(context, key, settings) =
                    cookies.DeleteCookie(context, key, settings)
            }

        options.Events.OnRedirectToLogin <-
            Func<RedirectContext<CookieAuthenticationOptions>, Task>(fun context ->
                context.Response.StatusCode <- 401
                Task.CompletedTask)

    let private stateCookie name (cookie: CookieBuilder) =
        // Host-only: no subdomain can set or read the sign-in state.
        cookie.Name <- name
        cookie.Path <- "/"
        cookie.Domain <- null
        cookie.SecurePolicy <- CookieSecurePolicy.Always
        cookie.HttpOnly <- true

    /// What every sign-in through the browser shares: one of our confidential clients, its callback and
    /// how its ID token is validated.
    let private codeFlow
        (syntheticRoot: X509Certificate2 option)
        (metadata: IssuerMetadata)
        (configuration: OidcConfiguration)
        clientId
        secret
        (callback: string)
        (options: OpenIdConnectOptions)
        =
        options.CallbackPath <- PathString callback
        // The handler answers /signout-oidc by default, where a cross-site request would end the
        // browser's session. The provider reports a sign-out in a signed message instead.
        options.RemoteSignOutPath <- PathString.Empty

        options.Authority <- configuration.Issuer.AbsoluteUri
        options.RequireHttpsMetadata <- true
        options.ClientId <- clientId
        options.ClientSecret <- secret
        options.ResponseType <- "code"
        options.UsePkce <- true

        if syntheticRoot.IsSome then
            options.PushedAuthorizationBehavior <- PushedAuthorizationBehavior.Disable

        options.Backchannel <- metadata.Client
        options.ConfigurationManager <- metadata

        options.SaveTokens <- false
        options.MapInboundClaims <- false
        options.GetClaimsFromUserInfoEndpoint <- false
        options.Scope.Clear()
        options.Scope.Add("openid")
        options.TokenValidationParameters.ValidateIssuer <- true
        options.TokenValidationParameters.ValidIssuer <- configuration.Issuer.AbsoluteUri
        options.TokenValidationParameters.ValidateAudience <- true
        options.TokenValidationParameters.ValidAudience <- clientId
        options.TokenValidationParameters.ValidateIssuerSigningKey <- true
        options.TokenValidationParameters.ValidateLifetime <- true
        options.TokenValidationParameters.ValidAlgorithms <- OidcAuthority.acceptedAlgorithms
        options.TokenValidationParameters.ValidTypes <- [| "JWT" |]
        options.TokenValidationParameters.ClockSkew <- TimeSpan.FromMinutes(1.)

    let private askForCredentials (context: RedirectContext) =
        match context.Properties.Items.TryGetValue LanguageProperty with
        | true, language -> context.ProtocolMessage.UiLocales <- language
        | _ -> ()

        context.ProtocolMessage.Prompt <- "login"
        context.ProtocolMessage.MaxAge <- "0"

    let private oidc
        (syntheticRoot: X509Certificate2 option)
        idTokenSink
        (metadata: IssuerMetadata)
        (configuration: OidcConfiguration)
        (options: OpenIdConnectOptions)
        =
        codeFlow
            syntheticRoot
            metadata
            configuration
            configuration.ClientId
            configuration.ClientSecret
            HostPaths.signInCallback.Path
            options

        options.SignedOutCallbackPath <- PathString HostPaths.signOutCallback.Path
        stateCookie "__Host-ClaimGrindCorrelation." options.CorrelationCookie
        stateCookie "__Host-ClaimGrindNonce." options.NonceCookie

        options.Events.OnTokenValidated <-
            Func<TokenValidatedContext, Task>(requireHuman configuration)

        idTokenSink
        |> Option.iter (fun sink ->
            options.Events.OnTokenResponseReceived <-
                Func<TokenResponseReceivedContext, Task>(fun context ->
                    context.TokenEndpointResponse.IdToken |> Option.ofObj |> Option.iter sink

                    Task.CompletedTask))

        options.Events.OnRedirectToIdentityProvider <-
            Func<RedirectContext, Task>(fun context ->
                task {
                    askForCredentials context

                    // The options' clock is set for every handler before it runs.
                    BrowserTicket.recordStart
                        context.Properties
                        ((nonNull context.Options.TimeProvider).GetUtcNow())

                    let cookies =
                        context.HttpContext.RequestServices
                            .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                            .Get(CookieAuthenticationDefaults.AuthenticationScheme)

                    match cookies.SessionStore with
                    | :? OidcTicketStore as store ->
                        let! flow = store.StartFlow context.HttpContext.RequestAborted
                        context.Properties.Items[BrowserTicket.flowProperty] <- flow.ToString("D")
                    | _ -> ()
                })

        options.Events.OnRemoteFailure <-
            Func<RemoteFailureContext, Task>(fun context ->
                context.HandleResponse()
                context.HttpContext.RequestAborted.ThrowIfCancellationRequested()

                let reason = AuthDependencyFailure.tryFind context.Failure

                reason
                |> Option.iter (fun value -> RequestLog.hostReason value context.HttpContext)

                context.Response.StatusCode <-
                    reason
                    |> Option.map HostFailureReason.status
                    |> Option.defaultValue StatusCodes.Status401Unauthorized

                let response = context.HttpContext.Response
                response.Headers[RecoveryDocumentHeader] <- "sign-in"
                response.Headers["Referrer-Policy"] <- "no-referrer"
                HttpHeaders.noStore context.HttpContext
                response.ContentLength <- Nullable 0L
                Task.CompletedTask)

    /// The sign-in that approves one request. It creates no session and leaves the one there is alone.
    let private browserApproval
        (syntheticRoot: X509Certificate2 option)
        (metadata: IssuerMetadata)
        (configuration: OidcConfiguration)
        (options: OpenIdConnectOptions)
        =
        codeFlow
            syntheticRoot
            metadata
            configuration
            configuration.WebApprovalClientId
            configuration.WebApprovalClientSecret
            HostPaths.approvalCallback.Path
            options

        options.SignedOutCallbackPath <- PathString.Empty
        stateCookie "__Host-ClaimGrindApprovalStart." options.CorrelationCookie
        // The page that waits for the approval gives up after the same time.
        options.RemoteAuthenticationTimeout <- ClaimGrind.Application.Approvals.lifetime
        // Every approval ends in the events below. This scheme signs nobody in, so one that did not
        // would fail instead of starting a session.
        options.SignInScheme <- ApprovalScheme
        // The token keeps the claims that prove the approval; no session holds them.
        options.ClaimActions.Clear()
        // The nonce is the fingerprint, which the protected state keeps, not a random value in a cookie.
        options.ProtocolValidator.RequireNonce <- false
        options.ProtocolValidator.RequireTimeStampInNonce <- false

        let ended (operation: Guid option) (response: HttpResponse) =
            let fragment =
                operation
                |> Option.map (fun id -> "#" + id.ToString "D")
                |> Option.defaultValue ""

            response.Headers["Referrer-Policy"] <- "no-referrer"
            HttpHeaders.noStore response.HttpContext
            response.Redirect(PublicAssets.approvalPath + fragment)

        options.Events.OnRedirectToIdentityProvider <-
            Func<RedirectContext, Task>(fun context ->
                askForCredentials context

                context.ProtocolMessage.Nonce <-
                    BrowserApproval.fingerprint context.Properties |> Option.toObj

                Task.CompletedTask)

        options.Events.OnTokenValidated <-
            Func<TokenValidatedContext, Task>(fun context ->
                // The library then refuses a token that carries another one.
                match
                    context.Properties |> Option.ofObj |> Option.bind BrowserApproval.fingerprint
                with
                | Some fingerprint -> context.Nonce <- fingerprint
                | None ->
                    context.Fail(
                        AuthenticationFailure.token AuthenticationFailure.PrincipalInvalid
                    )

                Task.CompletedTask)

        options.Events.OnTicketReceived <-
            Func<TicketReceivedContext, Task>(fun context ->
                let operation = BrowserApproval.operation context.Properties

                match operation, context.Principal with
                | Some id, NonNull principal ->
                    match
                        PrincipalIdentity.fromApproval
                            configuration.Issuer
                            configuration.WebApprovalClientId
                            configuration.AcceptedMethods
                            principal
                    with
                    | ClaimGrind.Application.PresentedApproval.Verified _
                    | ClaimGrind.Application.PresentedApproval.Unusable ClaimGrind.Application.Contracts.ApprovalProblem.SecondFactorMissing as approval ->
                        BrowserApproval.keep context.HttpContext id approval
                    | _ -> ()
                | _ -> ()

                ended operation context.Response
                context.HandleResponse()
                Task.CompletedTask)

        // The waiting page then sends its request as it is, and the writer says what is missing.
        options.Events.OnRemoteFailure <-
            Func<RemoteFailureContext, Task>(fun context ->
                context.HandleResponse()
                context.HttpContext.RequestAborted.ThrowIfCancellationRequested()

                AuthDependencyFailure.tryFind context.Failure
                |> Option.iter (fun reason -> RequestLog.hostReason reason context.HttpContext)

                ended (BrowserApproval.operation context.Properties) context.Response
                Task.CompletedTask)

    let private issuedToken
        audience
        types
        (syntheticRoot: X509Certificate2 option)
        (metadata: IssuerMetadata)
        (configuration: OidcConfiguration)
        (options: JwtBearerOptions)
        =
        options.Authority <- configuration.Issuer.AbsoluteUri
        options.RequireHttpsMetadata <- true

        options.Backchannel <- metadata.Client
        options.ConfigurationManager <- metadata

        options.Audience <- audience
        options.MapInboundClaims <- false
        options.SaveToken <- false
        options.TokenValidationParameters.ValidateIssuer <- true
        options.TokenValidationParameters.ValidIssuer <- configuration.Issuer.AbsoluteUri
        options.TokenValidationParameters.ValidateAudience <- true
        options.TokenValidationParameters.ValidAudience <- audience
        options.TokenValidationParameters.ValidateIssuerSigningKey <- true
        options.TokenValidationParameters.ValidateLifetime <- true
        options.TokenValidationParameters.ValidAlgorithms <- OidcAuthority.acceptedAlgorithms
        options.TokenValidationParameters.ValidTypes <- types

        options.TokenValidationParameters.ClockSkew <-
            if syntheticRoot.IsNone then
                TimeSpan.FromMinutes(1.)
            else
                TimeSpan.Zero

        options.Events.OnAuthenticationFailed <-
            Func<Microsoft.AspNetCore.Authentication.JwtBearer.AuthenticationFailedContext, Task>
                (fun context ->
                    if OidcDependencyException.tryFind context.Exception |> Option.isSome then
                        context.Fail context.Exception

                    Task.CompletedTask)

        options.RefreshOnIssuerKeyNotFound <- true

    let private bearer syntheticRoot metadata configuration options =
        issuedToken
            configuration.ApiAudience
            [| "JWT"; "at+jwt" |]
            syntheticRoot
            metadata
            configuration
            options

    let private approval syntheticRoot metadata configuration (options: JwtBearerOptions) =
        issuedToken
            configuration.CliApprovalClientId
            [| "JWT" |]
            syntheticRoot
            metadata
            configuration
            options

        options.Events.OnMessageReceived <-
            Func<Microsoft.AspNetCore.Authentication.JwtBearer.MessageReceivedContext, Task>
                (fun context ->
                    match context.Request.Headers.TryGetValue Approval.HeaderName with
                    | true, values when values.Count = 1 && not (String.IsNullOrEmpty values[0]) ->
                        context.Token <- values[0]
                    // Without a token here the handler would read the Authorization header instead.
                    | _ -> context.NoResult()

                    Task.CompletedTask)

    [<RequireQualifiedAccess>]
    type private BackchannelOperation =
        | Discovery
        | PushedAuthorization
        | CodeExchange

    type internal IdentityBackchannel
        (transport: HttpMessageHandler, ?requestBudget: TimeSpan, ?stopping: CancellationToken) =
        inherit HttpMessageHandler()

        let backchannel = new HttpMessageInvoker(transport)
        let budget = defaultArg requestBudget (TimeSpan.FromSeconds 10.)
        let stopping = defaultArg stopping CancellationToken.None
        let maximumBytes = 65536
        let tokenReader = Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler()

        let cancelled (caller: CancellationToken) =
            if stopping.IsCancellationRequested then
                raise (RuntimeStoppingException())

            caller.ThrowIfCancellationRequested()
            raise (OidcDependencyException OidcDependencyFailure.Unavailable)

        let untrusted () =
            raise (OidcDependencyException OidcDependencyFailure.Untrusted)

        let operation (request: HttpRequestMessage) token =
            task {
                match request.Method, request.Content with
                | method, _ when method = HttpMethod.Get -> return BackchannelOperation.Discovery
                | method, (:? FormUrlEncodedContent as formContent) when method = HttpMethod.Post ->
                    let! form = formContent.ReadAsStringAsync token
                    let values = QueryHelpers.ParseQuery form

                    match values.TryGetValue "grant_type", values.TryGetValue "response_type" with
                    | (true, grant), (false, _) when
                        grant.Count = 1 && grant[0] = "authorization_code"
                        ->
                        return BackchannelOperation.CodeExchange
                    | (false, _), (true, responseType) when
                        responseType.Count = 1 && responseType[0] = "code"
                        ->
                        return BackchannelOperation.PushedAuthorization
                    | _ -> return untrusted ()
                | _ -> return untrusted ()
            }

        let readableIdToken token =
            try
                // Decode with the same parser used for validation. Never attach a decoder
                // exception to the provider failure because it may contain token material.
                tokenReader.ReadJsonWebToken(token: string) |> ignore
                true
            with
            | :? ArgumentException
            | :? FormatException
            | :? Microsoft.IdentityModel.Tokens.SecurityTokenException
            | :? System.Text.Json.JsonException -> false

        let validatePost operation (response: HttpResponseMessage) (bytes: byte array) =
            try
                use document = System.Text.Json.JsonDocument.Parse(ReadOnlyMemory bytes)
                let value = document.RootElement

                if value.ValueKind <> System.Text.Json.JsonValueKind.Object then
                    untrusted ()

                let properties =
                    Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>(
                        StringComparer.Ordinal
                    )

                for property in value.EnumerateObject() do
                    if not (properties.TryAdd(property.Name, property.Value)) then
                        untrusted ()

                let text name =
                    match properties.TryGetValue name with
                    | true, part when part.ValueKind = System.Text.Json.JsonValueKind.String ->
                        part.GetString()
                        |> Option.ofObj
                        |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    | _ -> None

                if response.IsSuccessStatusCode then
                    if properties.ContainsKey "error" then
                        untrusted ()

                    let valid =
                        match operation with
                        | BackchannelOperation.PushedAuthorization ->
                            let requestUri =
                                text "request_uri"
                                |> Option.exists (fun uri ->
                                    Uri.IsWellFormedUriString(uri, UriKind.Absolute))

                            let expires =
                                match properties.TryGetValue "expires_in" with
                                | true, part when
                                    part.ValueKind = System.Text.Json.JsonValueKind.Number
                                    ->
                                    match part.TryGetInt32() with
                                    | true, seconds -> seconds > 0
                                    | _ -> false
                                | _ -> false

                            response.StatusCode = Net.HttpStatusCode.Created
                            && requestUri
                            && expires
                        | BackchannelOperation.CodeExchange ->
                            response.StatusCode = Net.HttpStatusCode.OK
                            && (text "token_type"
                                |> Option.exists (fun value ->
                                    String.Equals(
                                        value,
                                        "Bearer",
                                        StringComparison.OrdinalIgnoreCase
                                    )))
                            && (text "id_token" |> Option.exists readableIdToken)
                            && (text "access_token").IsSome
                        | BackchannelOperation.Discovery -> false

                    if not valid then
                        untrusted ()
                else
                    match text "error" with
                    | Some("server_error" | "temporarily_unavailable") ->
                        raise (OidcDependencyException OidcDependencyFailure.Unavailable)
                    | Some "invalid_grant" when
                        operation = BackchannelOperation.CodeExchange
                        && response.StatusCode = Net.HttpStatusCode.BadRequest
                        ->
                        ()
                    | _ -> untrusted ()
            with :? System.Text.Json.JsonException ->
                untrusted ()

        let buffer operation (response: HttpResponseMessage) token =
            task {
                let content = response.Content
                let length = content.Headers.ContentLength

                if length.HasValue && length.Value > int64 maximumBytes then
                    return Error BodyProblem.BodyTooLarge
                else
                    use! stream = content.ReadAsStreamAsync token
                    let! result = HttpBody.readWithin maximumBytes stream token

                    match result with
                    | Ok bytes when length.HasValue && length.Value <> int64 bytes.Length ->
                        return Error BodyProblem.BodyUnreadable
                    | Ok bytes ->
                        if operation <> BackchannelOperation.Discovery then
                            validatePost operation response bytes

                        let replacement = new ByteArrayContent(bytes)

                        for header in content.Headers do
                            replacement.Headers.TryAddWithoutValidation(header.Key, header.Value)
                            |> ignore

                        response.Content <- replacement
                        content.Dispose()
                        return Ok()
                    | Error failure -> return Error failure
            }

        let send (request: HttpRequestMessage) caller =
            async {
                use deadline = CancellationTokenSource.CreateLinkedTokenSource(caller, stopping)
                deadline.CancelAfter budget
                let token = deadline.Token

                try
                    let! operation = operation request token |> Async.AwaitTask
                    let! response = backchannel.SendAsync(request, token) |> Async.AwaitTask
                    let mutable transferred = false

                    try
                        let status = int response.StatusCode

                        if request.Method = HttpMethod.Post then
                            if status = 429 || status >= 500 then
                                raise (OidcDependencyException OidcDependencyFailure.Unavailable)
                            elif
                                not response.IsSuccessStatusCode && status <> 400 && status <> 401
                            then
                                raise (OidcDependencyException OidcDependencyFailure.Untrusted)

                        match! buffer operation response token |> Async.AwaitTask with
                        | Error BodyProblem.BodyCancelled -> return cancelled caller
                        | Error BodyProblem.BodyUnreadable ->
                            return raise (OidcDependencyException OidcDependencyFailure.Unavailable)
                        | Error BodyProblem.BodyTooLarge ->
                            return raise (OidcDependencyException OidcDependencyFailure.Untrusted)
                        | Ok() ->
                            if token.IsCancellationRequested then
                                return cancelled caller
                            else
                                transferred <- true
                                return response
                    finally
                        if not transferred then
                            response.Dispose()
                with error ->
                    match error.GetBaseException() with
                    | :? OperationCanceledException -> return cancelled caller
                    | :? HttpRequestException as failure ->
                        let reason =
                            if
                                failure.HttpRequestError = HttpRequestError.SecureConnectionError
                            then
                                OidcDependencyFailure.Untrusted
                            else
                                OidcDependencyFailure.Unavailable

                        return raise (OidcDependencyException reason)
                    | :? IO.IOException ->
                        return raise (OidcDependencyException OidcDependencyFailure.Unavailable)
                    | cause -> return raise cause
            }

        override _.SendAsync(request, token) =
            Async.StartAsTask(send request token, cancellationToken = CancellationToken.None)

        override _.Dispose(disposing) =
            if disposing then
                backchannel.Dispose()

            base.Dispose(disposing)

    let private configureWith
        (syntheticRoot: X509Certificate2 option)
        idTokenSink
        (configuration: OidcConfiguration)
        absolute
        (services: IServiceCollection)
        =
        services.AddSingleton<IssuerMetadata>(fun provider ->
            let handler =
                syntheticRoot
                |> Option.orElse configuration.TrustRoot
                |> Option.map syntheticTrustHandler
                |> Option.defaultWith productionTrustHandler

            new IssuerMetadata(
                configuration,
                new HttpClient(
                    new IdentityBackchannel(
                        handler,
                        stopping =
                            provider
                                .GetRequiredService<
                                    Microsoft.Extensions.Hosting.IHostApplicationLifetime
                                  >()
                                .ApplicationStopping
                    ),
                    Timeout = Timeout.InfiniteTimeSpan
                ),
                TimeProvider.System
            ))
        |> ignore

        services
            .AddAuthentication(fun options ->
                options.DefaultScheme <- CookieAuthenticationDefaults.AuthenticationScheme
                options.DefaultChallengeScheme <- OpenIdConnectDefaults.AuthenticationScheme)
            .AddCookie(cookie absolute)
            .AddOpenIdConnect()
            .AddOpenIdConnect(BrowserApprovalScheme, ignore)
            .AddJwtBearer(BearerScheme)
            .AddJwtBearer(ApprovalScheme)
        |> ignore

        services
            .AddOptions<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme)
            .Configure<IssuerMetadata>(fun options metadata ->
                oidc syntheticRoot idTokenSink metadata configuration options)
        |> ignore

        services
            .AddOptions<OpenIdConnectOptions>(BrowserApprovalScheme)
            .Configure<IssuerMetadata>(fun options metadata ->
                browserApproval syntheticRoot metadata configuration options)
        |> ignore

        services
            .AddOptions<JwtBearerOptions>(BearerScheme)
            .Configure<IssuerMetadata>(fun options metadata ->
                bearer syntheticRoot metadata configuration options)
        |> ignore

        services
            .AddOptions<JwtBearerOptions>(ApprovalScheme)
            .Configure<IssuerMetadata>(fun options metadata ->
                approval syntheticRoot metadata configuration options)
        |> ignore

    let configure (configuration: OidcConfiguration) absolute (services: IServiceCollection) =
        if configuration.Issuer.Scheme <> Uri.UriSchemeHttps then
            invalidArg (nameof configuration) "Production OIDC requires HTTPS."

        configureWith None None configuration absolute services

    /// Internal-only synthetic fixture seam. Production configuration never calls this path.
    let internal configureSyntheticLoopback
        (configuration: OidcConfiguration)
        (root: X509Certificate2)
        idTokenSink
        absolute
        (services: IServiceCollection)
        =
        if
            configuration.Issuer.Scheme <> Uri.UriSchemeHttps
            || not configuration.Issuer.IsLoopback
        then
            invalidArg (nameof configuration) "Synthetic OIDC requires loopback HTTPS."

        configureWith (Some root) (Some idTokenSink) configuration absolute services
