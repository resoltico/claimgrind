namespace ClaimGrind.Cli

open System
open System.IO
open System.Net.Http
open System.Threading
open ClaimGrind.Application.Contracts
open Duende.IdentityModel.OidcClient
open System.Threading.Tasks

module InteractiveAuthorization =
    [<NoEquality; NoComparison>]
    type internal Interaction =
        {
            Clock: TimeProvider
            Launch: string -> CancellationToken -> Task<Result<unit, AccessFailure>>
            ShowAddress: string -> unit
            Language: string
        }

    let private tokenEndpoint (options: OidcClientOptions) () =
        match options.ProviderInformation with
        | null -> None
        | provider ->
            match Uri.TryCreate(provider.TokenEndpoint, UriKind.Absolute) with
            | true, uri -> Option.ofObj uri
            | _ -> None

    let internal configuration (issuer: Uri) clientId (browser: LoopbackBrowser) =
        let options =
            OidcClientOptions(
                Authority = issuer.AbsoluteUri,
                ClientId = clientId,
                Scope = "openid",
                RedirectUri = browser.RedirectUri,
                Browser = browser,
                LoadProfile = false,
                BackchannelTimeout = TimeSpan.FromSeconds 20.
            )

        let exact = ExactIssuer(issuer, options.Policy.Discovery)
        options.Policy.Discovery.AuthorityValidationStrategy <- exact
        options, exact

    let private failed (browser: LoopbackBrowser) (transport: OidcBackchannel) =
        browser.Failure
        |> Option.defaultValue (
            if transport.Dispatch.IsSome then
                AccessFailure.OidcTokenUnavailable
            else
                AccessFailure.OidcCallbackInvalid
        )

    /// One sign-in in the browser, with the credentials asked for again whatever session it holds.
    let private signIn
        interaction
        (handler: HttpMessageHandler)
        (issuer: Uri)
        clientId
        parameters
        (receive: Uri -> OidcBackchannel -> LoginResult -> Result<'granted, AccessFailure>)
        (cancelled: CancellationToken)
        =
        task {
            use browser =
                new LoopbackBrowser(
                    interaction.Language,
                    interaction.Launch,
                    interaction.ShowAddress
                )

            let options, exact = configuration issuer clientId browser
            let clock = interaction.Clock
            use transport = new OidcBackchannel(handler, tokenEndpoint options, clock)
            use client = new HttpClient(transport, false)
            client.Timeout <- options.BackchannelTimeout
            client.MaxResponseContentBufferSize <- 65536L
            options.BackchannelHandler <- transport
            options.HttpClientFactory <- Func<OidcClientOptions, HttpClient>(fun _ -> client)
            let oidc = Duende.IdentityModel.OidcClient.OidcClient options

            let! result =
                task {
                    try
                        let request = LoginRequest()
                        request.FrontChannelExtraParameters.Add("prompt", "login")
                        request.FrontChannelExtraParameters.Add("max_age", "0")

                        for name, value in parameters do
                            request.FrontChannelExtraParameters.Add(name, value)

                        let! result = oidc.LoginAsync(request, cancelled)

                        try
                            match tokenEndpoint options () with
                            | Some _ when result.IsError -> return Error(failed browser transport)
                            | Some endpoint -> return receive endpoint transport result
                            | None -> return Error AccessFailure.OidcMetadataInvalid
                        finally
                            result.RefreshTokenHandler |> Option.ofObj |> Option.iter _.Dispose()
                    with
                    | :? OperationCanceledException
                    | :? HttpRequestException
                    | :? IO.IOException -> return Error AccessFailure.OidcTokenUnavailable
                    | :? InvalidOperationException
                    | :? ArgumentException -> return Error AccessFailure.OidcMetadataInvalid
                }

            do! browser.Complete(Result.isOk result)

            return
                if exact.Mismatch then
                    Error AccessFailure.OidcIssuerMismatch
                elif Result.isError result && transport.MetadataUnavailable then
                    Error AccessFailure.OidcMetadataUnavailable
                else
                    result
        }

    let private subject (result: LoginResult) =
        result.User
        |> Option.ofObj
        |> Option.bind (fun user -> user.FindFirst "sub" |> Option.ofObj)
        |> Option.map _.Value

    let internal obtainWith interaction handler issuer clientId cancelled =
        signIn
            interaction
            handler
            issuer
            clientId
            []
            (fun endpoint transport result ->
                match transport.Dispatch with
                | None -> Error AccessFailure.OidcTokenUnavailable
                | Some dispatch ->
                    AuthorizationGrant.fromResponse
                        {
                            Clock = interaction.Clock
                            Utc = dispatch.Utc
                            Timestamp = dispatch.Timestamp
                        }
                        endpoint
                        (subject result)
                        None
                        result.TokenResponse)
            cancelled

    /// The sign-in's ID token repeats the fingerprint, so it approves that request and no other.
    let internal approveWith interaction handler issuer clientId fingerprint cancelled =
        signIn
            interaction
            handler
            issuer
            clientId
            [ "nonce", ApprovalFingerprint.text fingerprint ]
            (fun _ _ result -> ApprovalToken.Admit result.IdentityToken)
            cancelled

    let internal manualSignIn (errors: TextWriter) language address =
        errors.WriteLine(
            MessageCatalogs.renderCli language (CliMessage.BrowserOpenManually address)
        )

    let private console () =
        let language = CliLanguage.effective ()

        {
            Clock = TimeProvider.System
            Launch = LoopbackTransport.launch
            ShowAddress = manualSignIn Console.Error language
            Language = language
        }

    let internal obtain handler issuer clientId cancelled =
        obtainWith (console ()) handler issuer clientId cancelled

    let internal approve handler issuer clientId fingerprint cancelled =
        approveWith (console ()) handler issuer clientId fingerprint cancelled
