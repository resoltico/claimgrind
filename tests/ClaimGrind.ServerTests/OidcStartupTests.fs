module ClaimGrind.ServerTests.OidcStartupTests

open System
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Server
open ClaimGrind.Application
open ClaimGrind.Application.Contracts

type private Clock() =
    inherit TimeProvider()
    let mutable elapsed = 0L

    member _.Advance(seconds: int64) =
        elapsed <- elapsed + seconds * TimeSpan.TicksPerSecond

    override _.TimestampFrequency = TimeSpan.TicksPerSecond
    override _.GetTimestamp() = elapsed

type private SuspendedContent() =
    inherit HttpContent()

    override _.TryComputeLength(length) =
        length <- 0L
        false

    override _.SerializeToStreamAsync(_, _) = Task.Delay(Timeout.Infinite)
    override _.SerializeToStreamAsync(_, _, token) = Task.Delay(Timeout.Infinite, token)

type private DiscoveryHandler(issuer: Uri, endSession: bool) =
    inherit HttpMessageHandler()
    let observed = ResizeArray<Uri>()
    let mutable unavailable = false
    let mutable suspend = false
    let mutable answer: HttpStatusCode option = None
    let mutable named = issuer

    let key =
        use rsa = RSA.Create(2048)
        let parameters = rsa.ExportParameters(false)

        let encode (value: byte array) =
            System.Buffers.Text.Base64Url.EncodeToString(ReadOnlySpan<byte> value)

        let modulus = encode (nonNull parameters.Modulus)
        let exponent = encode (nonNull parameters.Exponent)

        $"""{{"keys":[{{"kty":"RSA","kid":"synthetic-first","use":"sig","n":"{modulus}","e":"{exponent}"}}]}}"""

    member _.Observed = List.ofSeq observed

    member _.Unavailable
        with set value = unavailable <- value

    member _.Suspend
        with set value = suspend <- value

    /// A status discovery answers with instead of its document.
    member _.Answer
        with set value = answer <- value

    /// The issuer the discovery document names.
    member _.Names
        with set value = named <- value

    override _.SendAsync(request, _) =
        let url = nonNull request.RequestUri
        observed.Add url

        let response =
            new HttpResponseMessage(
                if unavailable then
                    HttpStatusCode.ServiceUnavailable
                else
                    match answer with
                    | Some status when url.AbsolutePath <> "/keys/" -> status
                    | _ -> HttpStatusCode.OK
            )

        response.Content <-
            if suspend then
                new SuspendedContent() :> HttpContent
            elif url.AbsolutePath = "/keys/" then
                new StringContent(key, Encoding.UTF8) :> HttpContent
            else
                let logout =
                    if endSession then
                        ""","end_session_endpoint":"https://issuer.example.test/logout" """
                    else
                        ""

                new StringContent(
                    $"""{{"issuer":"{named.AbsoluteUri}","authorization_endpoint":"https://synthetic.example/auth/","token_endpoint":"https://synthetic.example/token/","jwks_uri":"https://synthetic.example/keys/"{logout}}}""",
                    Encoding.UTF8
                )
                :> HttpContent

        Task.FromResult(response)

let private configuration issuer =
    {
        Issuer = issuer
        TrustRoot = None
        ClientId = "web"
        ClientSecret = "synthetic"
        ApiAudience = "api"
        CliClientId = "cli"
        CliApprovalClientId = "cli-approval"
        WebApprovalClientId = "web-approval"
        WebApprovalClientSecret = "synthetic"
        AcceptedMethods = ClaimGrind.TestSupport.SyntheticMethod.accepted
        ServiceClientIds = Set.singleton "service"
    }

let private discoveryPaths () =
    for source in
        [
            "https://synthetic.example/"
            "https://synthetic.example/realm/"
            "https://synthetic.example/realm"
        ] do
        let authority = Uri source
        use handler = new DiscoveryHandler(authority, true)

        use issuer =
            new IssuerMetadata(configuration authority, new HttpClient(handler, false), Clock())

        let admitted =
            issuer.Get CancellationToken.None
            |> _.GetAwaiter().GetResult()
            |> Result.defaultWith (fun failure -> failtestf "Valid trust refused: %A" failure)

        Expect.equal
            admitted.EndSessionEndpoint
            "https://issuer.example.test/logout"
            "Provider endpoint"

        Expect.equal
            handler.Observed
            [
                Uri(source.TrimEnd('/') + "/.well-known/openid-configuration")
                Uri "https://synthetic.example/keys/"
            ]
            "Reads one exact issuer location before its advertised signing keys"

let private outage () =
    task {
        let authority = Uri "https://synthetic.example/"
        let clock = Clock()
        use handler = new DiscoveryHandler(authority, true)
        handler.Unavailable <- true

        use issuer =
            new IssuerMetadata(configuration authority, new HttpClient(handler, false), clock)

        let! cold = issuer.Get CancellationToken.None

        Expect.equal
            (Result.map ignore cold)
            (Error OidcDependencyFailure.Unavailable)
            "Cold 503 is recoverable"

        let! repeat = issuer.Get CancellationToken.None

        Expect.equal
            (Result.map ignore repeat)
            (Error OidcDependencyFailure.Unavailable)
            "Outage retries are bounded"

        Expect.equal handler.Observed.Length 1 "The cooldown coalesces consumers"

        handler.Unavailable <- false
        clock.Advance 3L
        let! ready = issuer.Get CancellationToken.None
        Expect.isOk ready "The same host can resume federation without restarting"

        handler.Unavailable <- true
        clock.Advance 121L
        let! expired = issuer.Get CancellationToken.None

        Expect.equal
            (Result.map ignore expired)
            (Error OidcDependencyFailure.Unavailable)
            "Expired trust cannot authorize new federation"
    }

/// Trust established once and then refused is reported with its cause, once per loss, while
/// ordinary use keeps the trusted metadata for its bounded lifetime and readiness names identity.
let private trustLost () =
    task {
        let authority = Uri "https://synthetic.example/realm"
        let clock = Clock()
        use handler = new DiscoveryHandler(authority, true)

        use issuer =
            new IssuerMetadata(configuration authority, new HttpClient(handler, false), clock)

        let correlation = Guid.NewGuid()
        let events = Collections.Concurrent.ConcurrentQueue<SecurityEventDetail list>()

        use _events =
            ClaimGrind.Application.Runtime.subscribeSecurityEvents (fun value ->
                if
                    value.Event = SecurityEvent.IdentityTrustLost
                    && value.RequestCorrelation = Some correlation
                then
                    events.Enqueue value.Details)

        use _correlated =
            ClaimGrind.Application.Storage.StorageDiagnostics.correlate correlation

        use stopping = new CancellationTokenSource()

        let readiness =
            Readiness.Checking(
                (fun token ->
                    task {
                        let! result = issuer.GetFresh token
                        return Result.isOk result
                    }),
                ReadinessReason.IdentityUnavailable,
                TimeSpan.FromSeconds 2.,
                stopping.Token,
                TimeProvider.System
            )

        do! readiness.Observe()
        Expect.isNone readiness.Reason "Trusted discovery leaves identity ready"
        handler.Answer <- Some HttpStatusCode.NotFound
        clock.Advance 3L
        let! refused = issuer.GetFresh CancellationToken.None

        Expect.equal
            (Result.map ignore refused)
            (Error OidcDependencyFailure.Untrusted)
            "Discovery that is not found any more is not trusted"

        let! cached = issuer.Get CancellationToken.None
        Expect.isOk cached "Ordinary use keeps the trusted metadata for its lifetime"
        clock.Advance 3L
        do! readiness.Observe()

        Expect.equal
            readiness.Reason
            (Some ReadinessReason.IdentityUnavailable)
            "The identity observation names the refused issuer"

        Expect.equal
            (List.ofSeq events)
            [ [ SecurityEventDetail.IdentityTrust IdentityTrustCause.DiscoveryNotFound ] ]
            "The loss is reported once with its cause, not once per observation"

        clock.Advance 121L
        let! expired = issuer.Get CancellationToken.None

        Expect.equal
            (Result.map ignore expired)
            (Error OidcDependencyFailure.Untrusted)
            "Once the trusted metadata expires, new federation is refused"

        handler.Answer <- None
        clock.Advance 3L
        let! restored = issuer.GetFresh CancellationToken.None
        Expect.isOk restored "The same issuer is trusted again"
        handler.Names <- Uri "https://other.example/realm"
        clock.Advance 3L
        let! changed = issuer.GetFresh CancellationToken.None

        Expect.equal
            (Result.map ignore changed)
            (Error OidcDependencyFailure.Untrusted)
            "Discovery naming another issuer is not trusted"

        Expect.equal
            (List.ofSeq events)
            [
                [ SecurityEventDetail.IdentityTrust IdentityTrustCause.DiscoveryNotFound ]
                [ SecurityEventDetail.IdentityTrust IdentityTrustCause.IssuerChanged ]
            ]
            "Trust lost again is reported again, naming the changed issuer"
    }

let private missingLogout () =
    task {
        let authority = Uri "https://synthetic.example/realm"
        use handler = new DiscoveryHandler(authority, false)

        use issuer =
            new IssuerMetadata(configuration authority, new HttpClient(handler, false), Clock())

        let! unavailable = issuer.Get CancellationToken.None

        Expect.equal
            (Result.map ignore unavailable)
            (Error OidcDependencyFailure.Untrusted)
            "Missing required metadata cannot establish trust"

        Expect.equal handler.Observed.Length 1 "Keys are never fetched from rejected metadata"
    }

let private suspendedBody () =
    task {
        let authority = Uri "https://synthetic.example/"
        use handler = new DiscoveryHandler(authority, true)
        handler.Suspend <- true

        use issuer =
            new IssuerMetadata(configuration authority, new HttpClient(handler, false), Clock())

        let! unavailable =
            (issuer.Get CancellationToken.None).WaitAsync(TimeSpan.FromSeconds 8.)

        Expect.equal
            (Result.map ignore unavailable)
            (Error OidcDependencyFailure.Unavailable)
            "The provider deadline covers body reads"
    }

/// A token naming an unknown key asks for a refresh (RefreshOnIssuerKeyNotFound). Such requests
/// cannot drive the provider faster than one metadata fetch per two seconds, however many arrive.
let private unknownKeyRefreshBounded () =
    task {
        let authority = Uri "https://synthetic.example/"
        let clock = Clock()
        use handler = new DiscoveryHandler(authority, true)

        use issuer =
            new IssuerMetadata(configuration authority, new HttpClient(handler, false), clock)

        let manager =
            issuer
            :> Microsoft.IdentityModel.Protocols.IConfigurationManager<
                Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration
                >

        let! _ = manager.GetConfigurationAsync CancellationToken.None
        let loaded = handler.Observed.Length

        for _ in 1..50 do
            manager.RequestRefresh()
            let! _ = manager.GetConfigurationAsync CancellationToken.None
            ()

        Expect.equal
            handler.Observed.Length
            loaded
            "Refresh requests within the floor fetch nothing"

        clock.Advance 2L
        manager.RequestRefresh()
        let! _ = manager.GetConfigurationAsync CancellationToken.None
        Expect.equal handler.Observed.Length (2 * loaded) "A refresh after the floor fetches once"

        for _ in 1..50 do
            manager.RequestRefresh()
            let! _ = manager.GetConfigurationAsync CancellationToken.None
            ()

        Expect.equal handler.Observed.Length (2 * loaded) "The floor restarts at each fetch"
    }

/// Answers like the handler below it, but only once the test lets it.
type private HeldHandler(inner: HttpMessageHandler) =
    inherit HttpMessageHandler()
    let next = new HttpMessageInvoker(inner, false)
    member val Hold = Task.CompletedTask with get, set

    override this.SendAsync(request, token) =
        task {
            do! this.Hold.WaitAsync token
            return! next.SendAsync(request, token)
        }

/// Whoever looks for an unknown key needs an answer to a question put after the search began. The
/// keys at hand, or on their way, would refuse a message that the provider has just signed with a new
/// one.
let private searchesShareOneAnswer () =
    task {
        let authority = Uri "https://synthetic.example/"
        use discovery = new DiscoveryHandler(authority, true)
        use handler = new HeldHandler(discovery)

        use issuer =
            new IssuerMetadata(
                configuration authority,
                new HttpClient(handler, false),
                TimeProvider.System
            )

        let! _ = issuer.Get CancellationToken.None
        let perQuestion = discovery.Observed.Length
        let mutable questions = 1

        let searchTogether () =
            use together = new Barrier(32)
            let searches = Array.zeroCreate<Task> 32

            let threads =
                [
                    for index in 0..31 ->
                        Thread(fun () ->
                            together.SignalAndWait()
                            searches[index] <- issuer.Seek(TimeSpan.FromSeconds 14.))
                ]

            threads |> List.iter _.Start()
            threads |> List.iter _.Join()
            searches

        // At once after a question, and while another is on its way.
        for before in [ ignore; (fun () -> Thread.Sleep 2100) ] do
            before ()
            let held = TaskCompletionSource()
            handler.Hold <- held.Task
            let asked = issuer.GetFresh CancellationToken.None

            if not asked.IsCompleted then
                questions <- questions + 1

            let searches = searchTogether ()
            handler.Hold <- Task.CompletedTask
            held.SetResult()
            let! _ = asked
            let early = searches |> Array.filter _.IsCompleted |> Array.length
            Expect.equal early 0 "No answer from before the search counts"
            do! Task.WhenAll searches
            questions <- questions + 1

        Expect.equal questions 4 "One of the rounds met a question under way"

        Expect.equal
            discovery.Observed.Length
            (perQuestion * questions)
            "Searches at one instant share one question"
    }

let private searchIsBounded () =
    task {
        let authority = Uri "https://synthetic.example/"
        use discovery = new DiscoveryHandler(authority, true)

        let issuer =
            new IssuerMetadata(
                configuration authority,
                new HttpClient(discovery, false),
                TimeProvider.System
            )

        let! _ = issuer.Get CancellationToken.None
        discovery.Suspend <- true
        let elapsed = Diagnostics.Stopwatch.StartNew()
        let! bounded = issuer.Seek(TimeSpan.FromMilliseconds 200.)

        // The question it waits for is put after 2 seconds at the earliest.
        Expect.isLessThan
            elapsed.Elapsed
            (TimeSpan.FromSeconds 1.5)
            "The search does not wait for the provider"

        Expect.equal
            (Result.map ignore bounded)
            (Error OidcDependencyFailure.Unavailable)
            "The search ends at its bound"

        let ending = issuer.Seek(TimeSpan.FromSeconds 14.)
        (issuer :> IDisposable).Dispose()
        let! ended = ending.WaitAsync(TimeSpan.FromSeconds 5.)

        Expect.equal
            (Result.map ignore ended)
            (Error OidcDependencyFailure.Unavailable)
            "The end of the host ends it too"
    }

/// A token that names an unknown key asks for newer keys. If the provider is away just then, the
/// trusted ones must go on serving everybody else.
let private failedRenewalKeepsTrust () =
    task {
        let authority = Uri "https://synthetic.example/"
        let clock = Clock()
        use handler = new DiscoveryHandler(authority, true)

        use issuer =
            new IssuerMetadata(configuration authority, new HttpClient(handler, false), clock)

        let manager =
            issuer
            :> Microsoft.IdentityModel.Protocols.IConfigurationManager<
                Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration
                >

        let! _ = manager.GetConfigurationAsync CancellationToken.None
        handler.Unavailable <- true

        for _ in 1..5 do
            clock.Advance 3L
            manager.RequestRefresh()
            let! served = issuer.Get CancellationToken.None
            Expect.isOk served "The trusted keys serve until they are too old"

        clock.Advance 121L
        let! expired = issuer.Get CancellationToken.None
        Expect.isError expired "Then nothing is trusted without the provider"
    }

/// The waits for keys and for the store end before the front and the example edge give up.
let private waitsEndBeforeProxies () =
    let edge =
        IO.File.ReadAllLines(
            IO.Path.Combine(
                ClaimGrind.TestSupport.RepositoryRoot.find (),
                "deployment/streaming/nginx.conf.template"
            )
        )
        |> Array.pick (fun line ->
            match line.Trim().Split ' ' with
            | [| "proxy_read_timeout"; value |] ->
                Some(TimeSpan.FromSeconds(float (value.TrimEnd(';', 's'))))
            | _ -> None)

    // Reading the message ends after 10 seconds at the latest, and asking for the first keys after 6.
    let longest =
        TimeSpan.FromSeconds 16.
        + AdmissionPolicy.signOutKeyWait
        + AdmissionPolicy.providerSignOutWait

    Expect.isLessThan longest edge "The edge waits longer"
    Expect.isLessThan longest AdmissionPolicy.relayDeadline "The front waits longer"

[<Tests>]
let tests =
    testList
        "OIDC issuer evidence"
        [
            testCase "one exact discovery path for root and path issuers" discoveryPaths
            testTask "outage and restoration use the same lifecycle" { do! outage () }
            testTask "missing trust evidence fails closed" { do! missingLogout () }
            testTask "trust lost after it was established is reported with its cause" {
                do! trustLost ()
            }
            testTask "a stalled body reaches a bounded dependency outcome" { do! suspendedBody () }
            testTask "searches for an unknown key at one instant share the provider's answer" {
                do! searchesShareOneAnswer ()
            }
            testTask "a search for an unknown key ends at its bound or with the host" {
                do! searchIsBounded ()
            }
            testTask "a failed renewal keeps the trusted keys" { do! failedRenewalKeepsTrust () }
            testCase "waits for a sign-out end before the proxies give up" waitsEndBeforeProxies
            testTask "unknown-key refresh requests are rate limited" {
                do! unknownKeyRefreshBounded ()
            }
        ]
