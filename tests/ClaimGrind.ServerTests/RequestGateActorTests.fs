module ClaimGrind.ServerTests.RequestGateActorTests

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain

open System
open System.Net
open System.Security.Claims
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Antiforgery
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.Server
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport.HandlerStub

let private origin = Uri("https://localhost:5443")

let private configuration =
    {
        Issuer = Uri("https://issuer.example.test/realms/claimgrind")
        TrustRoot = None
        ClientId = "claimgrind-web"
        ClientSecret = "synthetic-client-secret"
        ApiAudience = "claimgrind-api"
        CliClientId = "claimgrind-cli"
        CliApprovalClientId = "claimgrind-cli-approval"
        WebApprovalClientId = "claimgrind-web-approval"
        WebApprovalClientSecret = "synthetic"
        AcceptedMethods = ClaimGrind.TestSupport.SyntheticMethod.accepted
        ServiceClientIds = Set.singleton "claimgrind-service"
    }

let private antiforgery =
    { new IAntiforgery with
        member _.GetAndStoreTokens _ = invalidOp "Not used"
        member _.GetTokens _ = invalidOp "Not used"
        member _.IsRequestValidAsync _ = Task.FromResult true
        member _.ValidateRequestAsync _ = Task.CompletedTask
        member _.SetCookieTokenAndHeader _ = ()
    }

let private refusingAntiforgery =
    { new IAntiforgery with
        member _.GetAndStoreTokens _ = invalidOp "Not used"
        member _.GetTokens _ = invalidOp "Not used"
        member _.IsRequestValidAsync _ = Task.FromResult false

        member _.ValidateRequestAsync _ =
            Task.FromException(AntiforgeryValidationException("Synthetic CSRF refusal"))

        member _.SetCookieTokenAndHeader _ = ()
    }

let private authenticated claims =
    let principal = ClaimsPrincipal(ClaimsIdentity(claims, "synthetic-authentication"))
    AuthenticateResult.Success(AuthenticationTicket(principal, "synthetic-authentication"))

let private authenticatedBrowser claims =
    let principal = ClaimsPrincipal(ClaimsIdentity(claims, "synthetic-authentication"))
    let properties = AuthenticationProperties()
    BrowserTicket.bind properties (BrowserAdmission.Proven BrowserCredential.StatusOnly)

    AuthenticateResult.Success(
        AuthenticationTicket(principal, properties, "synthetic-authentication")
    )

let private servicePrincipal client subject =
    authenticated
        [
            Claim("azp", client)
            Claim("sub", subject)
            Claim("typ", "Bearer")
            Claim("claimgrind_principal", if client = "claimgrind-cli" then "human" else "service")
            Claim("iat", "1800000000", ClaimValueTypes.Integer64)
            Claim("auth_time", "1800000000", ClaimValueTypes.Integer64)
            ClaimGrind.TestSupport.SyntheticMethod.claim ()
        ]

let private withAuthentication result action =
    let calls = ref 0

    let authentication =
        { new IAuthenticationService with
            member _.AuthenticateAsync(_, _) =
                calls.Value <- calls.Value + 1
                Task.FromResult result

            member _.ChallengeAsync(_, _, _) = Task.CompletedTask
            member _.ForbidAsync(_, _, _) = Task.CompletedTask
            member _.SignInAsync(_, _, _, _) = Task.CompletedTask
            member _.SignOutAsync(_, _, _) = Task.CompletedTask
        }

    let services = ServiceCollection()
    services.AddSingleton<IAuthenticationService>(authentication) |> ignore
    use provider = services.BuildServiceProvider()
    action provider calls

let private context (provider: IServiceProvider) =
    let request = DefaultHttpContext()
    request.RequestServices <- provider
    request.Request.Scheme <- "https"
    request.Connection.RemoteIpAddress <- IPAddress.Loopback
    request.Request.Headers.Host <- origin.Authority
    request.Request.ContentType <- "application/json"
    request

let private cookieContext provider =
    let request = context provider
    request.Request.Headers.Cookie <- "__Host-ClaimGrindSession=synthetic-opaque"
    request.Request.Headers.Origin <- origin.GetLeftPart(UriPartial.Authority)
    request

let private actorGet request =
    RequestGate.actorGet configuration (WebBindings.create origin "127.0.0.1" origin.Port) request
    |> _.GetAwaiter().GetResult()

let private actorPostWith selectedAntiforgery request =
    RequestGate.actorPost
        configuration
        (WebBindings.create origin "127.0.0.1" origin.Port)
        32
        selectedAntiforgery
        request
    |> _.GetAwaiter().GetResult()

let private actorPost request = actorPostWith antiforgery request

let private bearerIdentity () =
    withAuthentication
        (servicePrincipal "claimgrind-service" "service-account")
        (fun provider calls ->
            let request = context provider
            request.Request.Headers.Authorization <- "Bearer synthetic-token"

            match
                actorGet request,
                PrincipalIdentity.service configuration.Issuer "claimgrind-service"
            with
            | Ok actual, Ok expected ->
                Expect.equal
                    (SignedIn.key actual)
                    (AuthenticatedPrincipals.key expected)
                    "A verified service bearer binds its client identity"
            | _ -> failtest "A verified service bearer must select its client identity"

            Expect.equal calls.Value 1 "One bearer authentication is requested")

    withAuthentication (servicePrincipal "claimgrind-cli" "person-1") (fun provider calls ->
        let request = context provider
        request.Request.Headers.Authorization <- "Bearer synthetic-token"

        match actorPost request, PrincipalIdentity.human configuration.Issuer "person-1" with
        | Ok actual, Ok expected ->
            Expect.equal
                (SignedIn.key actual)
                (AuthenticatedPrincipals.key expected)
                "A verified interactive bearer binds its human subject"
        | _ -> failtest "A verified interactive bearer must select its human subject"

        Expect.equal calls.Value 1 "One bearer authentication is requested")

let private bearerRefusals () =
    for result in
        [
            AuthenticateResult.Fail("synthetic authentication failure")
            authenticated [ Claim("azp", ""); Claim("sub", "person-1") ]
            authenticated [ Claim("azp", "claimgrind-cli") ]
        ] do
        withAuthentication result (fun provider calls ->
            let request = context provider
            request.Request.Headers.Authorization <- "Bearer synthetic-token"

            Expect.equal
                (actorPost request)
                (Error GateFailure.BearerInvalid)
                "Invalid bearer has no actor"

            Expect.equal calls.Value 1 "Bearer failure never falls back to a cookie")

let private bearerShapeRefusals () =
    withAuthentication (servicePrincipal "claimgrind-cli" "person-1") (fun provider calls ->
        let refused configure expected =
            let request = context provider
            request.Request.Headers.Authorization <- "Bearer synthetic-token"
            configure request

            Expect.equal
                (actorPost request)
                (Error expected)
                "Bearer transport is refused before authentication"

        refused (fun request -> request.Request.Scheme <- "http") GateFailure.NotHttps

        refused
            (fun request ->
                request.Request.Headers.Origin <- origin.GetLeftPart(UriPartial.Authority))
            GateFailure.BearerOriginPresent

        refused
            (fun request -> request.Request.ContentType <- "text/plain")
            GateFailure.UnsupportedMediaType

        refused
            (fun request -> request.Request.ContentLength <- Nullable 33L)
            GateFailure.BodyTooLarge

        Expect.equal calls.Value 0 "Malformed bearer transport cannot reach authentication")

let private browserIdentity () =
    withAuthentication (authenticatedBrowser [ Claim("sub", "person-2") ]) (fun provider calls ->
        let request = cookieContext provider

        match actorPost request, PrincipalIdentity.human configuration.Issuer "person-2" with
        | Ok actual, Ok expected ->
            Expect.equal
                actual
                (expected
                 |> AuthenticatedPrincipals.withCredential (
                     VerifiedCredential.Browser BrowserCredential.StatusOnly
                 )
                 |> SignedIn.Proven)
                "A browser cookie binds its human subject and status-only proof"
        | _ -> failtest "A valid browser cookie must select its human subject"

        Expect.isOk (actorGet request) "A browser cookie admits a read"
        Expect.equal calls.Value 2 "Each browser request rechecks its ticket")

    for result in [ AuthenticateResult.Fail("synthetic cookie failure"); authenticated [] ] do
        withAuthentication result (fun provider calls ->
            let request = cookieContext provider

            Expect.equal
                (actorPost request)
                (Error GateFailure.SessionInvalid)
                "Invalid cookie has no actor"

            Expect.equal calls.Value 1 "Cookie refusal reaches authentication once")

let private browserProofRefusal () =
    withAuthentication (authenticated [ Claim("sub", "person-2") ]) (fun provider calls ->
        let request = cookieContext provider

        Expect.equal
            (actorGet request)
            (Error GateFailure.SessionInvalid)
            "An authenticated cookie without a credential proof cannot enter a read"

        Expect.equal
            (actorPost request)
            (Error GateFailure.SessionInvalid)
            "An authenticated cookie without a credential proof cannot enter a write"

        Expect.equal calls.Value 2 "Both request methods refuse at the authentication boundary")

let private browserShapeRefusals () =
    withAuthentication (authenticatedBrowser [ Claim("sub", "person-2") ]) (fun provider calls ->
        let refused configure expected =
            let request = cookieContext provider
            configure request

            Expect.equal
                (actorPost request)
                (Error expected)
                "Browser transport refuses unsafe shape"

        refused (fun request -> request.Request.Scheme <- "http") GateFailure.NotHttps

        refused
            (fun request -> request.Request.Headers.Remove("Origin") |> ignore)
            GateFailure.OriginRejected

        refused
            (fun request -> request.Request.Headers["Sec-Fetch-Site"] <- "cross-site")
            GateFailure.FetchMetadataRejected

        refused
            (fun request -> request.Request.ContentType <- "text/plain")
            GateFailure.UnsupportedMediaType

        refused
            (fun request -> request.Request.ContentLength <- Nullable 33L)
            GateFailure.BodyTooLarge

        Expect.equal calls.Value 0 "Unsafe origin and request shape cannot reach authentication"

        let csrfRequest = cookieContext provider

        Expect.equal
            (actorPostWith refusingAntiforgery csrfRequest)
            (Error GateFailure.AntiforgeryRejected)
            "An authenticated browser needs an antiforgery token"

        Expect.equal calls.Value 1 "Antiforgery follows the ticket check")

let private endedSession () =
    withAuthentication (AuthenticateResult.Fail("synthetic ended session")) (fun provider calls ->
        let request = cookieContext provider

        Expect.equal
            (actorPostWith refusingAntiforgery request)
            (Error GateFailure.SessionInvalid)
            "An ended session takes precedence over an invalid antiforgery token"

        Expect.equal calls.Value 1 "The ticket is checked once")

let private getShapeRefusals () =
    withAuthentication (servicePrincipal "claimgrind-cli" "person-1") (fun provider calls ->
        let refused configure expected =
            let request = context provider
            request.Request.Headers.Authorization <- "Bearer synthetic-token"
            configure request
            Expect.equal (actorGet request) (Error expected) "GET transport refuses unsafe shape"

        refused (fun request -> request.Request.Scheme <- "http") GateFailure.NotHttps

        refused
            (fun request ->
                request.Request.Headers.Origin <- origin.GetLeftPart(UriPartial.Authority))
            GateFailure.BearerOriginPresent

        refused
            (fun request -> request.Connection.RemoteIpAddress <- IPAddress.Parse("192.0.2.1"))
            GateFailure.PeerRejected

        Expect.equal calls.Value 0 "Unsafe GET transport cannot reach authentication")

let private approvalBesideCredentials () =
    let signedIn =
        authenticated
            [
                Claim("azp", "claimgrind-cli-approval")
                Claim("sub", "person-1")
                Claim("typ", "ID")
                Claim("nonce", "fingerprint")
                Claim("iat", "1800000000", ClaimValueTypes.Integer64)
                Claim("auth_time", "1800000000", ClaimValueTypes.Integer64)
                ClaimGrind.TestSupport.SyntheticMethod.claim ()
            ]

    let operation = Guid.Parse "019a0000-0000-7000-8000-000000000001"

    let presented result configure =
        withAuthentication result (fun provider calls ->
            let request = context provider
            configure request

            let outcome =
                (RequestGate.presentedApproval configuration (Some operation) request)
                    .GetAwaiter()
                    .GetResult()

            outcome, calls.Value)

    let bearer (request: HttpContext) =
        request.Request.Headers.Authorization <- "Bearer synthetic-token"

    let approval (request: HttpContext) =
        request.Request.Headers["ClaimGrind-Approval"] <- "synthetic-approval"

    let person =
        PrincipalIdentity.human configuration.Issuer "person-1"
        |> Result.defaultWith (fun _ -> failtest "Synthetic principal is valid")
        |> AuthenticatedPrincipals.key

    let at = DateTimeOffset.FromUnixTimeSeconds 1800000000L

    Expect.equal
        (presented signedIn (fun request ->
            bearer request
            approval request))
        (Ok(
            PresentedApproval.Verified
                {
                    Person = person
                    Fingerprint = "fingerprint"
                    SignIn = { IssuedAt = at; AuthenticatedAt = at }
                }
         ),
         1)
        "What the approving sign-in proves"

    Expect.equal
        (presented signedIn bearer)
        (Ok PresentedApproval.Missing, 0)
        "A request without one is not authenticated twice"

    Expect.equal
        (presented signedIn (fun request ->
            bearer request
            request.Request.Headers.Cookie <- $"__Host-ClaimGrindApproval.{operation}=synthetic"))
        (Ok PresentedApproval.Missing, 0)
        "A browser's approval proves nothing beside a bearer credential"

    Expect.equal
        (presented signedIn (fun request ->
            request.Request.Headers.Cookie <- "__Host-ClaimGrindSession=synthetic-opaque"
            approval request))
        (Ok(PresentedApproval.Unusable ApprovalProblem.Unverified), 0)
        "The command line's approval proves nothing beside a browser session"

    for failure, expected in
        [
            OidcDependencyException OidcDependencyFailure.Unavailable :> exn,
            Error GateFailure.IdentityProviderUnavailable
            OidcDependencyException OidcDependencyFailure.Untrusted :> exn,
            Error GateFailure.IdentityProviderUntrusted
            Microsoft.IdentityModel.Tokens.SecurityTokenExpiredException() :> exn,
            Ok(PresentedApproval.Unusable ApprovalProblem.Expired)
            Microsoft.IdentityModel.Tokens.SecurityTokenInvalidSignatureException() :> exn,
            Ok(PresentedApproval.Unusable ApprovalProblem.Unverified)
        ] do
        Expect.equal
            (presented (AuthenticateResult.Fail failure) (fun request ->
                bearer request
                approval request))
            (expected, 1)
            $"{failure.GetType().Name}"

let private serviceContextRequiresCredential () =
    let principal =
        PrincipalIdentity.human configuration.Issuer "person-2"
        |> Result.defaultWith (fun _ -> failtest "Synthetic principal is valid")

    let core = Stub().InvocationContext(AuthenticatedPrincipals.key principal)

    Expect.throwsT<InvalidOperationException>
        (fun () -> AuthenticatedPrincipals.serviceContext principal core |> ignore)
        "A missed gate cannot pass a proofless HTTP principal into Core"

[<Tests>]
let tests =
    testList
        "Web actor gate after synthetic authentication"
        [
            testCase "bearer actor gate binds verified client and subject" bearerIdentity
            testCase "failed or malformed bearer identities never select an actor" bearerRefusals
            testCase
                "bearer transport refuses unsafe shapes before authentication"
                bearerShapeRefusals
            testCase "an ended browser session takes precedence over antiforgery" endedSession
            testCase "browser cookie gate binds and rechecks a human actor" browserIdentity
            testCase "browser cookie gate refuses missing credential proof" browserProofRefusal
            testCase "an approval is read only beside a bearer credential" approvalBesideCredentials
            testCase
                "HTTP service context refuses missing credential proof"
                serviceContextRequiresCredential
            testCase
                "browser cookie refuses unsafe transport before actor lookup"
                browserShapeRefusals
            testCase "bearer GET rejects unsafe transport before actor lookup" getShapeRefusals
        ]
