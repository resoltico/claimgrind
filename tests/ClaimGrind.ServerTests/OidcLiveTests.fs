module ClaimGrind.ServerTests.OidcLiveTests

open ClaimGrind.TestSupport

open System
open System.Net.Http
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Server
open ClaimGrind.ServerTests.OidcLiveApi
open ClaimGrind.ServerTests.OidcLiveBrowser

let private wrongRoot issuer =
    task {
        use key = RSA.Create 2048

        let request =
            CertificateRequest(
                "CN=unrelated-root",
                key,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1
            )

        request.CertificateExtensions.Add(X509BasicConstraintsExtension(true, false, 0, true))

        use root =
            request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1.),
                DateTimeOffset.UtcNow.AddDays 1.
            )

        use client = new HttpClient(AuthMiddleware.syntheticTrustHandler root)

        let! denied =
            task {
                try
                    use! _response = client.GetAsync(issuer + "/.well-known/openid-configuration")
                    return false
                with :? HttpRequestException ->
                    return true
            }

        Expect.isTrue denied "Unrelated issuer CA refused"
    }

let private qualify
    (server: IdentityServer.Identity)
    (stage: string -> unit)
    (token: CancellationToken)
    =
    task {
        use credentials = JsonDocument.Parse server.Credentials

        let text (name: string) =
            credentials.RootElement.GetProperty(name).GetString() |> nonNull

        let configuration =
            {
                Issuer = Uri server.Issuer
                TrustRoot = Some server.Root
                ClientId = text "webClientId"
                ClientSecret = text "webClientSecret"
                ApiAudience = text "apiAudience"
                CliClientId = text "publicClientId"
                CliApprovalClientId = text "approvalClientId"
                WebApprovalClientId = text "webApprovalClientId"
                WebApprovalClientSecret = text "webApprovalClientSecret"
                AcceptedMethods = ClaimGrind.TestSupport.SyntheticMethod.accepted
                ServiceClientIds = set [ text "serviceClientId"; text "secondServiceClientId" ]
            }

        stage "TLS refusal"
        do! wrongRoot server.Issuer
        use handler = AuthMiddleware.syntheticTrustHandler server.Root
        handler.UseCookies <- true
        use identity = new HttpClient(handler, Timeout = TimeSpan.FromSeconds 30.)
        stage "create Application fixture"

        use! core =
            OidcCoreFixture.createFor configuration.Issuer.AbsoluteUri IdentityRealm.ownerSubject

        stage "construct authenticated host"

        use host =
            new OidcHostFixture.Host(
                configuration,
                server.Root,
                core.Actor,
                stage,
                installation = core.InstallationId,
                sessions = core.Sessions
            )

        stage "PKCE browser"

        let! cookies = login host.Client identity credentials.RootElement stage

        let idToken =
            host.IdToken
            |> Option.defaultWith (fun () -> failtest "ID token was not observed.")

        stage "reused provider session"
        // Longer than the clock allowance, so the first authentication predates the next sign-in.
        do! Task.Delay(TimeSpan.FromSeconds 5., token)
        let! reused = reuseSession host.Client identity
        Expect.equal reused (401, false) "A sign-in needs an authentication made during it"
        stage "repeated sign-in"
        let! repeated = login host.Client identity credentials.RootElement stage
        Expect.isNonEmpty repeated "The same browser signs in again with its credentials"

        let owes user expected =
            task {
                use handler = AuthMiddleware.syntheticTrustHandler server.Root
                handler.UseCookies <- true
                use owing = new HttpClient(handler, Timeout = TimeSpan.FromSeconds 30.)

                let! answer =
                    passOverOwedAction
                        host.Client
                        owing
                        (credentials.RootElement.GetProperty("users")[user])

                Expect.equal
                    answer
                    expected
                    "A password alone does not get past what the provider still asks for"
            }

        stage "enrolment passed over"
        do! owes 1 AsksForSecondFactor
        stage "new password passed over"
        do! owes 2 AsksForNewPassword

        let! status = bearerRequest host.Client idToken
        Expect.equal status 401 "An ID token is not API access"
        stage "bearer controls"
        // The service was admitted just before the synthetic browser flow. A real newly
        // issued credential needs an unambiguous whole second beyond the clock lead.
        do! Task.Delay(TimeSpan.FromSeconds 3., token)

        do!
            qualifyBearers
                server.Issuer
                identity
                host.Client
                credentials.RootElement
                cookies
                core.CaseId

        stage "approval"
        // Not the browser of the sign-ins above: its cookies are this person's own.
        use approving = AuthMiddleware.syntheticTrustHandler server.Root
        approving.UseCookies <- true
        use browser = new HttpClient(approving, Timeout = TimeSpan.FromSeconds 30.)

        do!
            OidcLiveApproval.qualify
                configuration.Issuer.AbsoluteUri
                browser
                host.Client
                credentials.RootElement
                core
                (ClaimGrind.Domain.PrincipalKey.human
                    configuration.Issuer.AbsoluteUri
                    IdentityRealm.ownerSubject
                 |> Result.defaultWith (string >> invalidOp))

        stage "approval of the disclosure trail"

        do!
            OidcLiveApproval.qualifyTrail
                configuration.Issuer.AbsoluteUri
                browser
                host.Client
                credentials.RootElement
                core
                (ClaimGrind.Domain.PrincipalKey.human
                    configuration.Issuer.AbsoluteUri
                    IdentityRealm.ownerSubject
                 |> Result.defaultWith (string >> invalidOp))

        stage "approval in the browser"
        // The first session is as old as the installation, too early to prove anything to it.
        let! session = login host.Client browser credentials.RootElement ignore

        do!
            OidcLiveApproval.qualifyBrowser
                configuration.Issuer.AbsoluteUri
                browser
                host.Client
                credentials.RootElement
                session
                core

        stage "CLI client credentials"
        do! CliIdentityClient.qualify server host.Client core.InstallationId core.CaseId stage token
        stage "signing-key rotation"
        do! qualifyRotation server.Issuer identity host.Client credentials.RootElement
    }

let private failureCategory (error: exn) =
    match error with
    | WebStartupException problem ->
        System.Text.Encoding.UTF8.GetString(WebStartupDiagnostics.encode [ problem ])
    | :? HttpRequestException as failure -> "HTTP_" + string failure.HttpRequestError
    | :? OperationCanceledException -> "CANCELLATION"
    | :? AssertException -> "ASSERTION"
    | :? InvalidOperationException -> "INVALID_OPERATION"
    | :? System.IO.IOException -> "IO"
    | _ -> "OTHER"

let private liveIdentity () =
    task {
        let mutable stage = "create owned fixture"

        use! server =
            Task.FromResult(
                new IdentityServer.Identity(
                    "https://localhost:5443",
                    15,
                    (IdentityRealm.browserAccounts
                     |> List.map (fun account ->
                         { account with
                             Subject = Some IdentityRealm.ownerSubject
                         }))
                    @ [ IdentityRealm.enrollingAccount; IdentityRealm.renewingAccount ]
                )
            )

        use deadline = new CancellationTokenSource(TimeSpan.FromMinutes 3.)

        try
            stage <- "start owned fixture"
            do! server.Start deadline.Token
            do! qualify server (fun value -> stage <- value) deadline.Token
        with error ->
            let inner =
                error.InnerException
                |> Option.ofObj
                |> Option.map failureCategory
                |> Option.defaultValue "NONE"

            printfn "Synthetic fixture failure category: %s; inner=%s" (failureCategory error) inner

            match error with
            | CredentialDispatchMismatch(bearer, current, mixed) ->
                printfn
                    "Synthetic credential dispatch statuses: bearer=%d, case=%d, mixed=%d"
                    bearer
                    current
                    mixed
            | InvalidBearerAdmission(index, status) ->
                printfn "Synthetic invalid bearer index %d returned %d" index status
            | _ -> ()

            return
                failtest (
                    "Owned live identity fixture failed at "
                    + stage
                    + "; credentials and token values withheld."
                )
    }

[<Tests>]
let tests =
    testCaseTask
        "owned Keycloak proves HTTPS, PKCE, owed actions, bearer refusal controls and key rotation"
        liveIdentity
