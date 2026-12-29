module ClaimGrind.ServerTests.AuthFoundationTests

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain

open System
open System.IO
open System.Text
open System.Security.Claims
open System.Net
open System.Net.Http
open System.Threading.Tasks
open System.Threading
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.Authentication.JwtBearer
open Microsoft.AspNetCore.Authentication.OpenIdConnect
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.TestHost
open Microsoft.AspNetCore.WebUtilities
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open Microsoft.IdentityModel.Protocols.OpenIdConnect
open Expecto
open ClaimGrind.Server
open ClaimGrind.Application
open ClaimGrind.Application.Contracts

let private issuerPolicy () =
    let accepted = OidcAuthority.parse "https://issuer.example.test/realms/claimgrind"
    Expect.isOk accepted "A real HTTPS issuer is accepted"

    for rejected in
        [
            "http://issuer.example.test/realms/claimgrind"
            "http://127.0.0.1:8080/realms/claimgrind"
            "https://issuer.example.test/realms/claimgrind?tenant=other"
            "https://user@issuer.example.test/realms/claimgrind"
        ] do
        Expect.isError (OidcAuthority.parse rejected) "Production issuer rejects unsafe URI"

let private principalIdentity () =
    let issuer = Uri("https://issuer.example.test/realms/claimgrind")
    let human = PrincipalIdentity.human issuer "subject-1"
    let otherHuman = PrincipalIdentity.human issuer "subject-2"
    let service = PrincipalIdentity.service issuer "subject-1"
    Expect.notEqual human otherHuman "Distinct subjects remain distinct"
    Expect.notEqual human service "Human and service identities do not collide"
    Expect.isError (PrincipalIdentity.human issuer " ") "Empty subject is not an actor"
    Expect.isError (PrincipalIdentity.service issuer " ") "Empty client ID is not an actor"

let private metadataValidation () =
    let issuer = Uri("https://issuer.example.test/realms/claimgrind")

    let document actualIssuer tokenEndpoint =
        $"""{{"issuer":"{actualIssuer}","authorization_endpoint":"https://issuer.example.test/auth","token_endpoint":"{tokenEndpoint}","end_session_endpoint":"https://issuer.example.test/logout","jwks_uri":"https://issuer.example.test/keys"}}"""
        |> Encoding.UTF8.GetBytes
        |> ReadOnlyMemory<byte>

    Expect.isOk
        (OidcAuthority.validateMetadata
            issuer
            (document issuer.AbsoluteUri "https://issuer.example.test/token"))
        "Exact issuer and secure metadata endpoints are accepted"

    Expect.isError
        (OidcAuthority.validateMetadata
            issuer
            (document "https://other.example.test" "https://issuer.example.test/token"))
        "Issuer substitution is rejected"

    Expect.isError
        (OidcAuthority.validateMetadata
            issuer
            (document issuer.AbsoluteUri "http://issuer.example.test/token"))
        "Insecure token endpoint is rejected"

let private accessTokenIdentity () =
    let issuer = Uri("https://issuer.example.test/realms/claimgrind")

    let principal client subject =
        ClaimsPrincipal(
            ClaimsIdentity(
                [
                    Claim("azp", client)
                    Claim("sub", subject)
                    Claim("typ", "Bearer")
                    Claim(
                        "claimgrind_principal",
                        if client = "claimgrind-cli" then "human" else "service"
                    )
                    Claim("iat", "1800000000", ClaimValueTypes.Integer64)
                    Claim("auth_time", "1800000000", ClaimValueTypes.Integer64)
                    ClaimGrind.TestSupport.SyntheticMethod.claim ()
                ],
                "verified-bearer"
            )
        )

    let classify client subject =
        PrincipalIdentity.fromAccessToken
            issuer
            "claimgrind-cli"
            (Set.singleton "claimgrind-service")
            ClaimGrind.TestSupport.SyntheticMethod.accepted
            (principal client subject)
        |> Result.map SignedIn.key

    Expect.equal
        (classify "claimgrind-cli" "person-1")
        (PrincipalIdentity.human issuer "person-1"
         |> Result.map AuthenticatedPrincipals.key)
        "Interactive bearer maps to human subject"

    Expect.equal
        (classify "claimgrind-service" "service-account")
        (PrincipalIdentity.service issuer "claimgrind-service"
         |> Result.map AuthenticatedPrincipals.key)
        "Service bearer maps to client ID, not service-account subject"

    Expect.isError
        (classify "another-service" "service-subject")
        "An unlisted client cannot use the service profile"

let private proven =
    function
    | SignedIn.Proven principal -> principal
    | SignedIn.Unproven _ -> failtest "The synthetic method is accepted"

let private emailHintVerification () =
    let issuer = Uri("https://issuer.example.test/realms/claimgrind")
    let verifiedClaim = Claim("email_verified", "true", ClaimValueTypes.Boolean)

    for verified, expected in
        [
            [ verifiedClaim ], true
            [ Claim("email_verified", "false", ClaimValueTypes.Boolean) ], false
            [ Claim("email_verified", "true") ], false
            [ verifiedClaim; verifiedClaim ], false
            [], false
        ] do
        let claims =
            [
                Claim("sub", "synthetic-requester")
                Claim("azp", "claimgrind-cli")
                Claim("typ", "Bearer")
                Claim("claimgrind_principal", "human")
                Claim("iat", "1800000000", ClaimValueTypes.Integer64)
                Claim("auth_time", "1800000000", ClaimValueTypes.Integer64)
                ClaimGrind.TestSupport.SyntheticMethod.claim ()
                Claim("email", "requester@example.test")
            ]
            @ verified

        let principal = ClaimsPrincipal(ClaimsIdentity(claims, "verified-provider"))

        for authenticate in
            [
                PrincipalIdentity.fromBrowserSession issuer
                PrincipalIdentity.fromAccessToken
                    issuer
                    "claimgrind-cli"
                    (Set.singleton "claimgrind-service")
                    ClaimGrind.TestSupport.SyntheticMethod.accepted
                >> Result.map proven
            ] do
            let result =
                authenticate principal
                |> Result.defaultWith (string >> failtest)
                |> AuthenticatedPrincipals.claims

            Expect.isSome result.Email "A supplied address remains a hint"
            Expect.equal result.EmailVerified expected "Only one boolean true verifies the hint"

let private approvingSignIn () =
    let issuer = Uri "https://issuer.example.test/realms/claimgrind"
    let integer = ClaimValueTypes.Integer64

    let complete =
        [
            Claim("azp", "claimgrind-cli-approval")
            Claim("sub", "person-1")
            Claim("typ", "ID")
            Claim("nonce", "fingerprint")
            Claim("iat", "1800000010", integer)
            Claim("auth_time", "1800000000", integer)
            ClaimGrind.TestSupport.SyntheticMethod.claim ()
        ]

    let read claims =
        ClaimsPrincipal(ClaimsIdentity(claims, "verified-provider"))
        |> PrincipalIdentity.fromApproval
            issuer
            "claimgrind-cli-approval"
            ClaimGrind.TestSupport.SyntheticMethod.accepted

    let without name =
        complete |> List.filter (fun claim -> claim.Type <> name)

    match read complete with
    | PresentedApproval.Verified approval ->
        Expect.equal approval.Fingerprint "fingerprint" "The nonce is the fingerprint"

        Expect.equal
            approval.SignIn.AuthenticatedAt
            (DateTimeOffset.FromUnixTimeSeconds 1800000000L)
            "The sign-in's time, not the token's"
    | other -> failtestf "A complete approval is read: %A" other

    let unverified = PresentedApproval.Unusable ApprovalProblem.Unverified

    for claims, name in
        [
            yield!
                [ "azp"; "sub"; "typ"; "nonce"; "iat"; "auth_time" ]
                |> List.map (fun name -> without name, "no " + name)
            yield Claim("azp", "claimgrind-cli") :: without "azp", "another client"
            yield Claim("typ", "Bearer") :: without "typ", "an access token"
            yield Claim("nonce", "another") :: complete, "two fingerprints"
        ] do
        Expect.equal (read claims) unverified name

    let unproven = PresentedApproval.Unusable ApprovalProblem.SecondFactorMissing
    Expect.equal (read (without "amr")) unproven "No method"

    Expect.equal
        (read (Claim("amr", "recovery") :: without "amr"))
        unproven
        "The operator's one-time code approves nothing"

let private middlewareConfiguration () =
    {
        Issuer = Uri("https://issuer.example.test/realms/claimgrind")
        TrustRoot = None
        ClientId = "claimgrind-web"
        ClientSecret = "synthetic-secret"
        ApiAudience = "claimgrind-api"
        CliClientId = "claimgrind-cli"
        CliApprovalClientId = "claimgrind-cli-approval"
        WebApprovalClientId = "claimgrind-web-approval"
        WebApprovalClientSecret = "synthetic"
        AcceptedMethods = ClaimGrind.TestSupport.SyntheticMethod.accepted
        ServiceClientIds = Set.singleton "service"
    }

let private middlewarePolicy () =
    let configuration = middlewareConfiguration ()
    let builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder()
    builder.Services.AddDataProtection() |> ignore
    AuthMiddleware.configure configuration (TimeSpan.FromHours(8.)) builder.Services

    use host = builder.Build()
    let provider = host.Services

    let bearer =
        provider
            .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(AuthMiddleware.BearerScheme)

    let approval =
        provider
            .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(AuthMiddleware.ApprovalScheme)

    Expect.equal approval.Audience "claimgrind-cli-approval" "An approval has its own audience"

    Expect.equal
        approval.TokenValidationParameters.ValidAudience
        "claimgrind-cli-approval"
        "and no other is accepted"

    Expect.isTrue
        (obj.ReferenceEquals(bearer.ConfigurationManager, approval.ConfigurationManager))
        "Approvals and access tokens are checked with the same keys"

    let oidc =
        provider
            .GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(OpenIdConnectDefaults.AuthenticationScheme)

    Expect.isTrue bearer.RequireHttpsMetadata "Bearer discovery is HTTPS-only"
    Expect.equal bearer.Audience "claimgrind-api" "Access token audience is distinct"

    Expect.equal
        (bearer.TokenValidationParameters.ValidAlgorithms |> Seq.toList)
        [ "RS256"; "PS256" ]
        "Only reviewed signing algorithms are accepted"

    Expect.equal
        (bearer.TokenValidationParameters.ValidTypes |> Seq.toList)
        [ "JWT"; "at+jwt" ]
        "Bearer token header type is allowlisted"

    Expect.isTrue oidc.RequireHttpsMetadata "BFF discovery is HTTPS-only"
    Expect.isTrue oidc.UsePkce "BFF uses PKCE"
    Expect.isFalse oidc.SaveTokens "BFF does not save tokens in the cookie ticket"

    // The handler's default answers /signout-oidc; a provider-initiated sign-out is not supported.
    Expect.isFalse oidc.RemoteSignOutPath.HasValue "No remote sign-out route"

    for name, cookie in [ "correlation", oidc.CorrelationCookie; "nonce", oidc.NonceCookie ] do
        Expect.stringStarts (nonNull cookie.Name) "__Host-" $"The {name} cookie is host-only"
        Expect.equal cookie.Path "/" $"The {name} cookie covers the whole host, as __Host- requires"
        Expect.isNull cookie.Domain $"The {name} cookie names no domain"

        Expect.equal
            cookie.SecurePolicy
            CookieSecurePolicy.Always
            $"The {name} cookie is HTTPS-only"

        Expect.isTrue cookie.HttpOnly $"The {name} cookie is not readable by scripts"

    Expect.isTrue
        (obj.ReferenceEquals(bearer.ConfigurationManager, oidc.ConfigurationManager))
        "Both credential handlers use the same validated configuration manager"

    Expect.isTrue (obj.ReferenceEquals(bearer.Backchannel, oidc.Backchannel)) "Both use issuer TLS"

    use https = AuthMiddleware.productionTrustHandler ()
    Expect.isTrue https.CheckCertificateRevocationList "Issuer key fetches check revocation"
    Expect.isFalse https.AllowAutoRedirect "Issuer backchannels do not follow redirects"

    Expect.throws
        (fun () ->
            AuthMiddleware.configure
                { configuration with
                    Issuer = Uri("http://127.0.0.1:8080/realms/synthetic")
                }
                (TimeSpan.FromHours(8.))
                (ServiceCollection()))
        "Production middleware refuses a loopback HTTP issuer"

/// Drives the configured event with the claims of an ID token the handler has already validated.
let private signInFreshness () =
    task {
        let configuration = middlewareConfiguration ()
        let builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder()
        builder.Services.AddDataProtection() |> ignore
        AuthMiddleware.configure configuration (TimeSpan.FromHours 8.) builder.Services
        use host = builder.Build()

        let options =
            host.Services
                .GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
                .Get(OpenIdConnectDefaults.AuthenticationScheme)

        let scheme =
            AuthenticationScheme(
                OpenIdConnectDefaults.AuthenticationScheme,
                null,
                typeof<OpenIdConnectHandler>
            )

        // Late in its second: the provider's whole-second claim must not look earlier than it is.
        let started = DateTimeOffset.FromUnixTimeMilliseconds 1800000100900L
        let integer = ClaimValueTypes.Integer64

        let failure (start: DateTimeOffset option) (authenticated: Claim option) =
            task {
                let principal =
                    ClaimsPrincipal(
                        ClaimsIdentity(
                            [
                                Claim("sub", "person-1")
                                Claim("typ", "ID")
                                Claim("iat", "1800000110", integer)
                            ]
                            @ Option.toList authenticated,
                            "verified-provider"
                        )
                    )

                let properties = AuthenticationProperties()
                start |> Option.iter (BrowserTicket.recordStart properties)

                let context =
                    TokenValidatedContext(
                        DefaultHttpContext(RequestServices = host.Services),
                        scheme,
                        options,
                        principal,
                        properties,
                        TokenEndpointResponse = OpenIdConnectMessage(IdToken = "synthetic")
                    )

                do! options.Events.OnTokenValidated.Invoke context

                if isNull (box context.Result) then
                    Expect.isNone
                        (BrowserTicket.takeStart properties)
                        "The ticket does not keep the start"

                return
                    match box context.Result with
                    | :? AuthenticateResult as result ->
                        result.Failure |> Option.ofObj |> Option.map _.Message
                    | _ -> None
            }

        let at seconds =
            Some(Claim("auth_time", string<int64>(1800000100L + seconds), integer))

        let stale = Some "OIDC_AUTHENTICATION_STALE"
        let invalid = Some "OIDC_PRINCIPAL_INVALID"

        for name, start, authenticated, expected in
            [
                "during the sign-in", Some started, at 5L, None
                "in the second it began", Some started, at 0L, None
                "within the clock allowance", Some started, at -2L, None
                "just before the allowance", Some started, at -3L, stale
                "an hour before", Some started, at -3600L, stale
                "at no stated time", Some started, None, invalid
                "at a time that is not a number",
                Some started,
                Some(Claim("auth_time", "now")),
                invalid
                "with no recorded start", None, at 5L, invalid
            ] do
            let! actual = failure start authenticated
            Expect.equal actual expected $"Authenticated {name}"
    }

let private pushedLanguage () =
    task {
        let configuration = middlewareConfiguration ()
        let authorization = configuration.Issuer.AbsoluteUri + "/auth"
        let pushed = configuration.Issuer.AbsoluteUri + "/par"
        let reference = "urn:ietf:params:oauth:request_uri:synthetic"
        let observed = ResizeArray<string option>()
        let mutable stallBody = false

        use backchannel =
            { new HttpMessageHandler() with
                override _.SendAsync(request, cancellation) =
                    task {
                        Expect.equal
                            request.Method
                            HttpMethod.Post
                            "Authorization is pushed by POST"

                        Expect.equal
                            (nonNull request.RequestUri).AbsoluteUri
                            pushed
                            "The configured PAR endpoint"

                        let! body = (nonNull request.Content).ReadAsStringAsync cancellation
                        let fields = QueryHelpers.ParseQuery body

                        // Retain only the allowlisted language observation. PAR also carries private parameters.
                        match fields.TryGetValue "ui_locales" with
                        | false, _ -> observed.Add None
                        | true, value when value.Count = 1 && value.ToString() = "ar" ->
                            observed.Add(Some "ar")
                        | _ -> failtest "The pushed language was not the single expected value."

                        if stallBody then
                            let stream =
                                { new MemoryStream() with
                                    override _.ReadAsync
                                        (buffer: byte array, offset, count, token: CancellationToken) =
                                        task {
                                            do! Task.Delay(Timeout.Infinite, token)
                                            return 0
                                        }
                                }

                            return
                                new HttpResponseMessage(
                                    HttpStatusCode.Created,
                                    Content = new StreamContent(stream)
                                )
                        else
                            return
                                new HttpResponseMessage(
                                    HttpStatusCode.Created,
                                    Content =
                                        new StringContent(
                                            $"""{{"request_uri":"{reference}","expires_in":60}}""",
                                            Encoding.UTF8,
                                            "application/json"
                                        )
                                )
                    }
            }

        let builder = WebApplication.CreateBuilder()
        builder.WebHost.UseTestServer() |> ignore
        let keys = Directory.CreateTempSubdirectory("claimgrind-par-keys-")

        use _cleanup =
            { new IDisposable with
                member _.Dispose() = keys.Delete true
            }

        builder.Services.AddDataProtection().PersistKeysToFileSystem(keys) |> ignore

        AuthMiddleware.configure configuration (TimeSpan.FromHours 8.) builder.Services

        builder.Services.Configure<OpenIdConnectOptions>(
            OpenIdConnectDefaults.AuthenticationScheme,
            fun (options: OpenIdConnectOptions) ->
                options.Configuration <-
                    OpenIdConnectConfiguration(
                        Issuer = configuration.Issuer.AbsoluteUri,
                        AuthorizationEndpoint = authorization,
                        PushedAuthorizationRequestEndpoint = pushed
                    )

                options.ConfigurationManager <-
                    Microsoft.IdentityModel.Protocols.StaticConfigurationManager<
                        OpenIdConnectConfiguration
                     >(
                        nonNull options.Configuration
                    )

                options.Backchannel <-
                    new HttpClient(
                        new AuthMiddleware.IdentityBackchannel(
                            backchannel,
                            TimeSpan.FromMilliseconds 150.
                        )
                    )
        )
        |> ignore

        use application = builder.Build()

        application.Use(
            Func<HttpContext, RequestDelegate, Task>(
                RouteSupport.handleFailures ignore application.Lifetime.ApplicationStopping
            )
        )
        |> ignore

        application.UseAuthentication() |> ignore

        application.MapGet(
            "/challenge",
            Func<HttpContext, Task>(fun context ->
                let properties = AuthenticationProperties()

                if context.Request.Query.ContainsKey "arabic" then
                    properties.Items["ui_locales"] <- "ar"

                context.ChallengeAsync(OpenIdConnectDefaults.AuthenticationScheme, properties))
        )
        |> ignore

        do! application.StartAsync()
        use browser = application.GetTestClient()
        browser.BaseAddress <- Uri "https://claimgrind.example.test"

        for path in [ "/challenge"; "/challenge?arabic" ] do
            use! response = browser.GetAsync path

            Expect.equal
                response.StatusCode
                HttpStatusCode.Redirect
                "The browser receives a redirect"

            let query = QueryHelpers.ParseQuery((nonNull response.Headers.Location).Query)

            Expect.isFalse
                (query.ContainsKey "ui_locales")
                "The browser hop only carries the request reference"

            Expect.isTrue
                (query.ContainsKey "request_uri" && query["request_uri"].ToString() = reference)
                "The browser follows the synthetic pushed request reference"

        Expect.sequenceEqual
            observed
            [ None; Some "ar" ]
            "The backchannel omits absent language and carries Arabic exactly once"

        stallBody <- true
        use! interrupted = browser.GetAsync "/challenge"

        Expect.equal
            interrupted.StatusCode
            HttpStatusCode.ServiceUnavailable
            "Stalled PAR body has a temporary browser-facing failure"

        let! body = interrupted.Content.ReadAsByteArrayAsync()

        Expect.equal
            (HostFailureCodecs.decode body)
            (Ok(HostFailureCodecs.ofReason HostFailureReason.IdentityProviderUnavailable))
            "Temporary PAR failure keeps its declared body"
    }

/// The writer has no public assets: a refused callback answers with the recovery marker and no
/// body, and the front renders its own recovery document.
let private writerRecoveryMarker () =
    task {
        let configuration = middlewareConfiguration ()
        let builder = WebApplication.CreateBuilder()
        builder.WebHost.UseTestServer() |> ignore

        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider()
        |> ignore

        AuthMiddleware.configure configuration (TimeSpan.FromHours 8.) builder.Services

        builder.Services.Configure<OpenIdConnectOptions>(
            OpenIdConnectDefaults.AuthenticationScheme,
            fun (options: OpenIdConnectOptions) ->
                options.Configuration <-
                    OpenIdConnectConfiguration(
                        Issuer = configuration.Issuer.AbsoluteUri,
                        AuthorizationEndpoint = configuration.Issuer.AbsoluteUri + "/auth"
                    )
        )
        |> ignore

        use application = builder.Build()
        application.UseAuthentication() |> ignore
        do! application.StartAsync()
        use browser = application.GetTestClient()
        browser.BaseAddress <- Uri "https://claimgrind.example.test"
        use! response = browser.GetAsync "/signin-oidc?error=access_denied"

        Expect.equal
            response.StatusCode
            HttpStatusCode.Unauthorized
            "The writer refuses the OIDC callback without public assets"

        Expect.isTrue (nonNull response.Headers.CacheControl).NoStore "Recovery cannot be cached"

        Expect.isTrue
            (response.Headers.Contains AuthMiddleware.RecoveryDocumentHeader)
            "The front is told to render its recovery document"

        let! actual = response.Content.ReadAsByteArrayAsync()
        Expect.isEmpty actual "The writer sends no document of its own"
    }

let private exclusiveCredentialMode () =
    let context = DefaultHttpContext()
    Expect.equal (RequestGate.credentialMode context) CredentialMode.Missing "No credential"

    context.Request.Headers["Authorization"] <- "Bearer synthetic"
    Expect.equal (RequestGate.credentialMode context) CredentialMode.Bearer "Bearer only"

    context.Request.Headers["Cookie"] <- "__Host-ClaimGrindSession=synthetic"
    Expect.equal (RequestGate.credentialMode context) CredentialMode.Mixed "No mixed mode"

    context.Request.Headers.Remove("Authorization") |> ignore

    Expect.equal
        (RequestGate.credentialMode context)
        CredentialMode.BrowserCookie
        "Server-side browser cookie only"

let private codeExchangeForm () =
    new FormUrlEncodedContent(
        [ Collections.Generic.KeyValuePair("grant_type", "authorization_code") ]
    )

let private backchannelOutcomes () =
    task {
        for method, status, expected in
            [
                HttpMethod.Get, HttpStatusCode.OK, None
                HttpMethod.Post, HttpStatusCode.BadRequest, None
                HttpMethod.Post,
                HttpStatusCode.ServiceUnavailable,
                Some OidcDependencyFailure.Unavailable
                HttpMethod.Post, HttpStatusCode.NotFound, Some OidcDependencyFailure.Untrusted
            ] do
            let transport =
                { new HttpMessageHandler() with
                    override _.SendAsync(_, _) =
                        let response = new HttpResponseMessage(status)

                        if status = HttpStatusCode.BadRequest then
                            response.Content <- new StringContent("{\"error\":\"invalid_grant\"}")

                        Task.FromResult response
                }

            use client = new HttpClient(new AuthMiddleware.IdentityBackchannel(transport))
            use request = new HttpRequestMessage(method, Uri "https://issuer.example.test")

            if method = HttpMethod.Post then
                request.Content <- codeExchangeForm ()

            let! actual =
                task {
                    try
                        use! response = client.SendAsync request

                        Expect.equal
                            response.StatusCode
                            status
                            "An admitted status reaches the framework"

                        return None
                    with error ->
                        match OidcDependencyException.tryFind error with
                        | Some failure -> return Some failure
                        | None -> return raise error
                }

            Expect.equal
                actual
                expected
                "The HTTP handler preserves credential refusal and dependency outcomes"
    }

let private responseBodyControls () =
    task {
        let requestBudget = TimeSpan.FromMilliseconds 100.

        for mode, expected in
            [
                "stalled", Some OidcDependencyFailure.Unavailable
                "truncated", Some OidcDependencyFailure.Unavailable
                "oversized", Some OidcDependencyFailure.Untrusted
                "invalid_grant", None
            ] do
            let transport =
                { new HttpMessageHandler() with
                    override _.SendAsync(_, _) =
                        let response =
                            if mode = "invalid_grant" then
                                new HttpResponseMessage(
                                    HttpStatusCode.BadRequest,
                                    Content =
                                        new StringContent(
                                            "{\"error\":\"invalid_grant\"}",
                                            Encoding.UTF8,
                                            "application/json"
                                        )
                                )
                            else
                                let stream =
                                    { new MemoryStream() with
                                        override _.ReadAsync
                                            (
                                                buffer: byte array,
                                                offset,
                                                count,
                                                token: CancellationToken
                                            ) =
                                            if mode = "stalled" then
                                                task {
                                                    do! Task.Delay(Timeout.Infinite, token)
                                                    return 0
                                                }
                                            else
                                                Task.FromResult 0
                                    }

                                let content = new StreamContent(stream)

                                content.Headers.ContentLength <-
                                    Nullable(if mode = "oversized" then 65537L else 12L)

                                new HttpResponseMessage(HttpStatusCode.OK, Content = content)

                        Task.FromResult response
                }

            use client =
                new HttpClient(new AuthMiddleware.IdentityBackchannel(transport, requestBudget))

            let! actual =
                task {
                    try
                        use form = codeExchangeForm ()
                        use! response = client.PostAsync("https://issuer.example.test/token", form)

                        Expect.equal
                            response.StatusCode
                            HttpStatusCode.BadRequest
                            "An authentic rejected grant reaches the protocol handler"

                        return None
                    with error ->
                        match OidcDependencyException.tryFind error with
                        | Some failure -> return Some failure
                        | None -> return raise error
                }

            Expect.equal actual expected mode
    }

let private callbackTokenExchange () =
    task {
        let config = middlewareConfiguration ()
        let mutable reply = "invalid_grant"
        let mutable exchanges = 0

        let upstream =
            { new HttpMessageHandler() with
                override _.SendAsync(request, _) =
                    Expect.equal request.Method HttpMethod.Post "Callback exchanges a code by POST"
                    exchanges <- exchanges + 1

                    if reply = "stall" then
                        let stream =
                            { new MemoryStream() with
                                override _.ReadAsync
                                    (_: byte array, _, _, token: CancellationToken)
                                    =
                                    task {
                                        do! Task.Delay(Timeout.Infinite, token)
                                        return 0
                                    }
                            }

                        Task.FromResult(
                            new HttpResponseMessage(
                                HttpStatusCode.OK,
                                Content = new StreamContent(stream)
                            )
                        )
                    else
                        let status, json =
                            if reply = "empty_success" then
                                HttpStatusCode.OK, "{}"
                            elif reply = "bad_id_token" then
                                HttpStatusCode.OK,
                                """{"token_type":"Bearer","access_token":"synthetic","id_token":"not-a-jwt"}"""
                            elif reply = "compact_invalid_json" then
                                HttpStatusCode.OK,
                                """{"token_type":"Bearer","access_token":"synthetic","id_token":"eyJhbGciOiJSUzI1NiJ9.bm90LWpzb24.YQ"}"""
                            else
                                HttpStatusCode.BadRequest, $"""{{"error":"{reply}"}}"""

                        let body = new StringContent(json, Encoding.UTF8, "application/json")
                        Task.FromResult(new HttpResponseMessage(status, Content = body))
            }

        let builder = WebApplication.CreateBuilder()
        builder.WebHost.UseTestServer() |> ignore

        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider()
        |> ignore

        AuthMiddleware.configure config (TimeSpan.FromHours 8.) builder.Services

        builder.Services.Configure<OpenIdConnectOptions>(
            OpenIdConnectDefaults.AuthenticationScheme,
            fun (options: OpenIdConnectOptions) ->
                let metadata =
                    OpenIdConnectConfiguration(
                        Issuer = config.Issuer.AbsoluteUri,
                        AuthorizationEndpoint = config.Issuer.AbsoluteUri + "/authorize",
                        TokenEndpoint = config.Issuer.AbsoluteUri + "/token"
                    )

                options.Configuration <- metadata

                options.ConfigurationManager <-
                    Microsoft.IdentityModel.Protocols.StaticConfigurationManager<_>(metadata)

                options.Backchannel <-
                    new HttpClient(
                        new AuthMiddleware.IdentityBackchannel(
                            upstream,
                            TimeSpan.FromMilliseconds 150.
                        )
                    )
        )
        |> ignore

        use app = builder.Build()
        app.UseAuthentication() |> ignore

        app.MapGet(
            "/challenge",
            Func<HttpContext, Task>(fun context ->
                context.ChallengeAsync(
                    OpenIdConnectDefaults.AuthenticationScheme,
                    AuthenticationProperties(RedirectUri = "/")
                ))
        )
        |> ignore

        do! app.StartAsync()
        use browser = app.GetTestClient()
        browser.BaseAddress <- Uri "https://claimgrind.example.test"

        for response, expected in
            [
                "invalid_grant", HttpStatusCode.Unauthorized
                "invalid_client", HttpStatusCode.ServiceUnavailable
                "unknown_error", HttpStatusCode.ServiceUnavailable
                "empty_success", HttpStatusCode.ServiceUnavailable
                "bad_id_token", HttpStatusCode.ServiceUnavailable
                "compact_invalid_json", HttpStatusCode.ServiceUnavailable
                "temporarily_unavailable", HttpStatusCode.ServiceUnavailable
                "stall", HttpStatusCode.ServiceUnavailable
            ] do
            reply <- response
            use! start = browser.GetAsync "/challenge"

            Expect.equal
                start.StatusCode
                HttpStatusCode.Redirect
                "Challenge establishes signed callback state"

            let parameters = QueryHelpers.ParseQuery((nonNull start.Headers.Location).Query)
            let state = parameters["state"].ToString()

            let cookies =
                start.Headers.GetValues("Set-Cookie")
                |> Seq.map (fun line -> line.Split(';')[0])
                |> String.concat "; "

            use callback =
                new HttpRequestMessage(
                    HttpMethod.Get,
                    "/signin-oidc?code=synthetic&state=" + Uri.EscapeDataString state
                )

            callback.Headers.Add("Cookie", cookies)
            use! response = browser.SendAsync callback
            let! document = response.Content.ReadAsByteArrayAsync()

            Expect.equal
                response.StatusCode
                expected
                "Callback recovery distinguishes invalid grants and provider stalls"

            Expect.isEmpty document "The writer leaves the recovery document to the front"

            Expect.isTrue
                (response.Headers.Contains AuthMiddleware.RecoveryDocumentHeader)
                "The front is told to render its recovery document"

        Expect.equal exchanges 8 "Every callback reached the real token-exchange path"
    }

let private backchannelCancellation () =
    task {
        for stopHost in [ false; true ] do
            use clientAbort = new CancellationTokenSource()
            use stopping = new CancellationTokenSource()

            let entered =
                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let transport =
                { new HttpMessageHandler() with
                    override _.SendAsync(_, token) =
                        task {
                            entered.TrySetResult() |> ignore
                            do! Task.Delay(Timeout.Infinite, token)
                            return new HttpResponseMessage()
                        }
                }

            use client =
                new HttpClient(
                    new AuthMiddleware.IdentityBackchannel(transport, stopping = stopping.Token)
                )

            use form = codeExchangeForm ()

            let waiting =
                client.PostAsync("https://issuer.example.test/token", form, clientAbort.Token)

            do! entered.Task.WaitAsync(TimeSpan.FromSeconds 2.)
            if stopHost then stopping.Cancel() else clientAbort.Cancel()

            try
                use! _response = waiting
                failtest "A cancelled backchannel cannot produce a normal response"
            with error ->
                if stopHost then
                    Expect.equal
                        (AuthDependencyFailure.tryFind error)
                        (Some HostFailureReason.RuntimeStopping)
                        "Host stop remains distinct from an issuer outage"
                else
                    Expect.isTrue
                        (error :? OperationCanceledException)
                        "Client cancellation remains cancellation"

                    Expect.isNone
                        (AuthDependencyFailure.tryFind error)
                        "Client cancellation is not a dependency failure"
    }

[<Tests>]
let tests =
    testList
        "OIDC authentication foundation"
        [
            testCase "production issuer requires HTTPS and exact URI" issuerPolicy
            testCase "human and service principals remain distinct" principalIdentity
            testCase "metadata pins issuer and secure endpoints" metadataValidation
            testCase "bearer principal uses explicit client classification" accessTokenIdentity
            testCase "an approval needs every claim of its own sign-in" approvingSignIn
            testCase "verified provider email needs a unique boolean claim" emailHintVerification
            testCase "middleware pins OIDC and JWT validation policy" middlewarePolicy
            testCaseTask
                "identity backchannel preserves wire and outage outcomes"
                backchannelOutcomes
            testCaseTask "identity backchannel bounds the body after headers" responseBodyControls
            testCaseTask
                "identity backchannel distinguishes client abort and shutdown"
                backchannelCancellation
            testCaseTask
                "callback exchange serves typed recovery for grant refusal and body timeout"
                callbackTokenExchange
            testCaseTask "a browser sign-in needs an authentication made during it" signInFreshness
            testCaseTask "PAR sends the checked language on the private backchannel" pushedLanguage
            testCaseTask
                "a refused OIDC callback in the writer asks the front for its recovery document"
                writerRecoveryMarker
            testCase "browser and bearer credentials never mix" exclusiveCredentialMode
        ]
