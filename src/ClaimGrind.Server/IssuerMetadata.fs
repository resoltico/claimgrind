namespace ClaimGrind.Server

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Microsoft.IdentityModel.Protocols.OpenIdConnect
open ClaimGrind.Server.Composition
open ClaimGrind.Application.Contracts

[<RequireQualifiedAccess>]
type internal OidcDependencyFailure =
    | Unavailable
    | Untrusted

type internal OidcDependencyException(failure: OidcDependencyFailure) =
    inherit Exception("OIDC trust evidence could not be admitted.")
    member _.Failure = failure

/// A document the provider refused with a client error, for the cause it names.
type internal TrustRefusedException(cause: IdentityTrustCause) =
    inherit OidcDependencyException(OidcDependencyFailure.Untrusted)
    member _.Cause = cause

module internal OidcDependencyException =
    let rec tryFind (error: exn | null) =
        match error with
        | :? OidcDependencyException as failure -> Some failure.Failure
        | error when isNull error -> None
        | error -> tryFind ((nonNull error).InnerException)

module internal AuthDependencyFailure =
    let rec tryFind (error: exn | null) =
        match error with
        | :? SessionInterruptedException as interrupted ->
            match interrupted.Reason with
            | SessionInterruption.Unavailable -> Some HostFailureReason.SessionStoreUnavailable
            | SessionInterruption.LogoutUnconfirmed -> Some HostFailureReason.LogoutUnconfirmed
        | :? OidcDependencyException as identity ->
            match identity.Failure with
            | OidcDependencyFailure.Unavailable ->
                Some HostFailureReason.IdentityProviderUnavailable
            | OidcDependencyFailure.Untrusted -> Some HostFailureReason.IdentityProviderUntrusted
        | :? RuntimeStoppingException -> Some HostFailureReason.RuntimeStopping
        | :? AdmissionRejectedException -> Some HostFailureReason.RateLimited
        | :? BrowserSignInRejectedException -> Some HostFailureReason.SessionRejected
        | null -> None
        | unexpected -> tryFind unexpected.InnerException

/// The interactive and bearer handlers share one bounded issuer/configuration/key cache.
/// Freshness uses elapsed time; wall clock changes do not extend cached trust.
type internal IssuerMetadata
    (configuration: OidcConfiguration, client: HttpClient, clock: TimeProvider) =
    let sync = obj ()
    let mutable cached = None
    let mutable checkedAt = 0L
    let mutable refresh = false

    let mutable active: Task<Result<OpenIdConnectConfiguration, OidcDependencyFailure>> option =
        None

    let mutable disposed = false
    let lifetime = new CancellationTokenSource()
    let fetchBudget = TimeSpan.FromSeconds 5.

    // Trust was established and has not been reported lost since.
    let mutable trusted = false

    let retrieve (uri: Uri) (clientError: int -> IdentityTrustCause) token =
        task {
            use! response = client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)

            if not response.IsSuccessStatusCode then
                let status = int response.StatusCode

                if status >= 500 || status = 429 then
                    raise (OidcDependencyException OidcDependencyFailure.Unavailable)
                else
                    raise (TrustRefusedException(clientError status))

            do! response.Content.LoadIntoBufferAsync(65536L, token)
            return! response.Content.ReadAsByteArrayAsync(token)
        }

    let discoveryRefused status =
        if status = 404 then
            IdentityTrustCause.DiscoveryNotFound
        else
            IdentityTrustCause.DiscoveryRefused

    /// Whether discovery that failed validation names another issuer than the configured one.
    let changedIssuer (bytes: byte array) =
        try
            use document = Text.Json.JsonDocument.Parse(ReadOnlyMemory bytes)

            match document.RootElement.TryGetProperty "issuer" with
            | true, issuer when issuer.ValueKind = Text.Json.JsonValueKind.String ->
                not (
                    String.Equals(
                        issuer.GetString(),
                        configuration.Issuer.AbsoluteUri,
                        StringComparison.Ordinal
                    )
                )
            | _ -> false
        with _ ->
            false

    let untrusted cause =
        Error(OidcDependencyFailure.Untrusted, Some cause)

    let fetchEvidence () =
        task {
            let started = clock.GetTimestamp()
            use bound = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token)
            bound.CancelAfter fetchBudget
            let mutable reading = IdentityTrustCause.MetadataInvalid

            try
                let! bytes =
                    retrieve
                        (OidcAuthority.discoveryLocation configuration.Issuer)
                        discoveryRefused
                        bound.Token

                match
                    OidcAuthority.validateMetadata configuration.Issuer (ReadOnlyMemory bytes)
                with
                | Error _ when changedIssuer bytes ->
                    return untrusted IdentityTrustCause.IssuerChanged
                | Error _ -> return untrusted IdentityTrustCause.MetadataInvalid
                | Ok _ ->
                    let metadata =
                        Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration
                            .Create(Text.Encoding.UTF8.GetString bytes)

                    // Optional PAR is still controlled by the configured auth handler.
                    // Validate any advertised endpoint before a handler can use it.
                    if
                        not (String.IsNullOrEmpty metadata.PushedAuthorizationRequestEndpoint)
                        && Result.isError (
                            OidcAuthority.parse metadata.PushedAuthorizationRequestEndpoint
                        )
                    then
                        return untrusted IdentityTrustCause.MetadataInvalid
                    else
                        reading <- IdentityTrustCause.KeysInvalid

                        let! keys =
                            retrieve
                                (Uri metadata.JwksUri)
                                (fun _ -> IdentityTrustCause.KeysRefused)
                                bound.Token

                        let keySet =
                            Microsoft.IdentityModel.Tokens.JsonWebKeySet(
                                Text.Encoding.UTF8.GetString keys
                            )

                        let signing = keySet.GetSigningKeys()

                        if
                            bound.IsCancellationRequested
                            || clock.GetElapsedTime started >= fetchBudget
                        then
                            return Error(OidcDependencyFailure.Unavailable, None)
                        elif signing.Count = 0 then
                            return untrusted IdentityTrustCause.KeysInvalid
                        else
                            for key in signing do
                                metadata.SigningKeys.Add key

                            return Ok metadata
            with
            | :? TrustRefusedException as error -> return untrusted error.Cause
            | :? OidcDependencyException as error -> return Error(error.Failure, None)
            | :? HttpRequestException as error when
                error.HttpRequestError = HttpRequestError.SecureConnectionError
                ->
                return untrusted IdentityTrustCause.TlsRefused
            | :? HttpRequestException
            | :? OperationCanceledException -> return Error(OidcDependencyFailure.Unavailable, None)
            | :? ArgumentException
            | :? FormatException
            | :? Text.Json.JsonException
            | :? InvalidOperationException -> return untrusted reading
        }

    /// Reports the loss of established trust once, with its cause; an outage loses no trust.
    let fetch () =
        task {
            let! result = fetchEvidence ()

            match result with
            | Ok _ -> lock sync (fun () -> trusted <- true)
            | Error(OidcDependencyFailure.Untrusted, Some cause) ->
                let lost =
                    lock sync (fun () ->
                        let was = trusted
                        trusted <- false
                        was)

                if lost then
                    ClaimGrind.Application.Runtime.reportSecurityEventWith
                        ClaimGrind.Application.Contracts.SecurityEvent.IdentityTrustLost
                        [ ClaimGrind.Application.SecurityEventDetail.IdentityTrust cause ]
            | Error _ -> ()

            return Result.mapError fst result
        }

    /// The answer at hand, or the one the provider is asked for. It never waits.
    let request force =
        lock sync (fun () ->
            let elapsed = clock.GetElapsedTime checkedAt

            let usable =
                match cached with
                | Some(Ok _) ->
                    elapsed < TimeSpan.FromMinutes 2.
                    && (not refresh || elapsed < TimeSpan.FromSeconds 2.)
                | Some(Error _) -> elapsed < TimeSpan.FromSeconds 2.
                | None -> false

            match disposed, force, usable, active with
            | true, _, _, _ -> Task.FromResult(Error OidcDependencyFailure.Unavailable)
            | false, false, true, _ -> Task.FromResult cached.Value
            | false, _, _, Some current -> current
            | false, _, _, None ->
                let refreshRequested = refresh
                refresh <- false

                let pending =
                    TaskCompletionSource<Result<OpenIdConnectConfiguration, OidcDependencyFailure>>(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    )

                active <- Some pending.Task
                let work = fetch ()

                task {
                    try
                        let! result = work

                        lock sync (fun () ->
                            // A network observation must not invalidate previously trusted keys
                            // that ordinary authentication is still allowed to reuse.
                            if
                                not force
                                || refreshRequested
                                || Result.isOk result
                                || not (cached |> Option.exists Result.isOk)
                            then
                                cached <- Some result
                                checkedAt <- clock.GetTimestamp()

                            active <- None
                            pending.SetResult result)
                    with error ->
                        lock sync (fun () ->
                            active <- None
                            pending.SetException error)
                }
                |> ignore

                pending.Task)

    let answered (request: Task<Result<OpenIdConnectConfiguration, OidcDependencyFailure>>) token =
        task {
            try
                return! request.WaitAsync(TimeSpan.FromSeconds 6., clock, token)
            with :? TimeoutException ->
                return Error OidcDependencyFailure.Unavailable
        }

    let get force (token: CancellationToken) =
        task {
            token.ThrowIfCancellationRequested()
            return! answered (request force) token
        }

    let mutable soughtAt: int64 option = None

    /// The trusted keys at hand, without waiting for the provider, even where a sign-in has asked for
    /// newer ones.
    member _.Current =
        lock sync (fun () ->
            match cached with
            | Some(Ok metadata) when
                not disposed && clock.GetElapsedTime checkedAt < TimeSpan.FromMinutes 2.
                ->
                Some metadata
            | _ -> None)

    /// Looks for a key the trusted ones lack. The provider is asked at most every 2 seconds, however
    /// many ask; in between, the answer is what is already known.
    member _.Seek(token: CancellationToken) =
        task {
            token.ThrowIfCancellationRequested()

            // Who asks and what the others then find is decided in one step.
            let pending =
                lock sync (fun () ->
                    match soughtAt with
                    | Some last when clock.GetElapsedTime last < TimeSpan.FromSeconds 2. ->
                        // One that asked already may still be waiting for the answer.
                        request active.IsSome
                    | _ ->
                        soughtAt <- Some(clock.GetTimestamp())
                        request true)

            return! answered pending token
        }

    member _.Get(token) = get false token
    member _.GetFresh(token) = get true token

    member _.Client = client

    interface Microsoft.IdentityModel.Protocols.IConfigurationManager<
        Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration
               > with
        member this.GetConfigurationAsync token =
            task {
                match! this.Get token with
                | Ok value -> return value
                | Error failure -> return raise (OidcDependencyException failure)
            }

        member _.RequestRefresh() = lock sync (fun () -> refresh <- true)

    interface IDisposable with
        member _.Dispose() =
            let release =
                lock sync (fun () ->
                    if disposed then
                        false
                    else
                        disposed <- true
                        true)

            if release then
                lifetime.Cancel()
                client.Dispose()
                lifetime.Dispose()
