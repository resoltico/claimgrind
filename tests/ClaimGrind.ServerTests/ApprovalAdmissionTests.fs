/// The writer reads an approval while a request already has its other credentials. A caller who
/// leaves at that moment must leave nothing behind that later changes need.
module ClaimGrind.ServerTests.ApprovalAdmissionTests

open System
open System.Net
open System.Net.Http
open System.Security.Claims
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.JwtBearer
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open ClaimGrind.Server
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.TestServerFixture
open ClaimGrind.Wire

/// Holds the provider's answers back while `Holding`, and counts the requests it held.
type private HeldProvider() =
    inherit HttpMessageHandler()
    let held = new SemaphoreSlim 0

    let release =
        TaskCompletionSource TaskCreationOptions.RunContinuationsAsynchronously

    member val Holding = true with get, set
    member _.Held = held
    member _.Release() = release.TrySetResult() |> ignore

    override this.SendAsync(_, cancelled) =
        task {
            if this.Holding then
                held.Release() |> ignore
                do! release.Task.WaitAsync cancelled

            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        }

type private AcceptedBearer(options, logger: ILoggerFactory, encoder) =
    inherit AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)

    override this.HandleAuthenticateAsync() =
        let now = string (DateTimeOffset.UtcNow.ToUnixTimeSeconds())

        let identity =
            ClaimsIdentity(
                [
                    Claim("azp", oidc.CliClientId)
                    Claim("sub", "synthetic-human")
                    Claim("typ", "Bearer")
                    Claim("claimgrind_principal", "human")
                    Claim("iat", now, ClaimValueTypes.Integer64)
                    Claim("auth_time", now, ClaimValueTypes.Integer64)
                    SyntheticMethod.claim ()
                ],
                "synthetic"
            )

        AuthenticationTicket(ClaimsPrincipal identity, this.Scheme.Name)
        |> AuthenticateResult.Success
        |> Task.FromResult

let private leavingWhileKeysAreHeld () =
    task {
        use provider = new HeldProvider()

        // The access token was already admitted, as it is when the cached keys expire while the
        // body arrives; the approval is what waits for the provider.
        let services (services: IServiceCollection) =
            services.AddSingleton<IssuerMetadata>(fun _ ->
                new IssuerMetadata(oidc, new HttpClient(provider, false), TimeProvider.System))
            |> ignore

            services
                .AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, AcceptedBearer>(
                    AuthMiddleware.BearerScheme,
                    fun _ -> ()
                )
                .AddJwtBearer(AuthMiddleware.ApprovalScheme)
            |> ignore

            services
                .AddOptions<JwtBearerOptions>(AuthMiddleware.ApprovalScheme)
                .Configure<IssuerMetadata>(fun options metadata ->
                    options.ConfigurationManager <- metadata

                    options.Events <-
                        JwtBearerEvents(
                            OnMessageReceived =
                                fun context ->
                                    context.Token <-
                                        string context.Request.Headers[Approval.HeaderName]

                                    Task.CompletedTask
                        ))
            |> ignore

        use host = new Host(true, serviceSetup = services)

        let change approval cancelled =
            host.SendResponse(
                HttpMethod.Post,
                "/api/operation.execute",
                Some(HandlerStub.commandInput),
                [
                    "Authorization", "Bearer synthetic"
                    "ClaimGrind-Contract", ContractIdentity.value
                    "ClaimGrind-Installation", HandlerStub.operationId.ToString "D"
                    if approval then
                        Approval.HeaderName, "synthetic.approval.token"
                ],
                cancellationToken = cancelled
            )

        // More than the permits one person, and the whole process, can hold.
        for attempt in 1 .. AdmissionPolicy.maximumCorePermits + 1 do
            use leaving = new CancellationTokenSource()
            let request = change true leaving.Token

            if attempt = 1 then
                let! reached = provider.Held.WaitAsync(TimeSpan.FromSeconds 5.)
                Expect.isTrue reached "The approval waits for the provider's keys"
            else
                do! Task.Delay 100

            Expect.isFalse request.IsCompleted $"Request {attempt} waits for the keys"
            leaving.Cancel()

            try
                use! response = request
                failtestf "The caller left, but got %A" response.StatusCode
            with :? OperationCanceledException ->
                ()

        use waited = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        use! response = change false waited.Token
        Expect.equal response.StatusCode HttpStatusCode.OK "A normal change is still admitted"
        provider.Release()
    }

[<Tests>]
let tests =
    testCaseAsync
        "callers who leave while an approval waits for the provider's keys keep no write permit"
        (async { do! leavingWhileKeysAreHeld () |> Async.AwaitTask })
