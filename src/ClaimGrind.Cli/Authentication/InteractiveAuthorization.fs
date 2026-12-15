namespace ClaimGrind.Cli

open System
open System.IO
open System.Net.Http
open System.Threading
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
                Authority = issuer.OriginalString,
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

    let private received
        clock
        (browser: LoopbackBrowser)
        (transport: OidcBackchannel)
        endpoint
        (result: LoginResult)
        =
        if result.IsError then
            Error(
                browser.Failure
                |> Option.defaultValue (
                    if transport.Dispatch.IsSome then
                        AccessFailure.OidcTokenUnavailable
                    else
                        AccessFailure.OidcCallbackInvalid
                )
            )
        else
            match transport.Dispatch with
            | None -> Error AccessFailure.OidcTokenUnavailable
            | Some dispatch ->
                AuthorizationGrant.fromResponse
                    {
                        Clock = clock
                        Utc = dispatch.Utc
                        Timestamp = dispatch.Timestamp
                    }
                    endpoint
                    None
                    result.TokenResponse

    let internal obtainWith
        interaction
        (handler: HttpMessageHandler)
        (issuer: Uri)
        clientId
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
                        let! result = oidc.LoginAsync(request, cancelled)

                        try
                            match tokenEndpoint options () with
                            | Some endpoint ->
                                return received clock browser transport endpoint result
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

    let internal manualSignIn (errors: TextWriter) language address =
        errors.WriteLine(
            MessageCatalogs.renderCli language (CliMessage.BrowserOpenManually address)
        )

    let internal obtain handler issuer clientId cancelled =
        let language = CliLanguage.effective ()

        obtainWith
            {
                Clock = TimeProvider.System
                Launch = LoopbackTransport.launch
                ShowAddress = manualSignIn Console.Error language
                Language = language
            }
            handler
            issuer
            clientId
            cancelled
