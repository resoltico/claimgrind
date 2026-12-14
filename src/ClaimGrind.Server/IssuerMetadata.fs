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

[<RequireQualifiedAccess>]
type internal OidcDependencyFailure =
    | Unavailable
    | Untrusted

type internal OidcDependencyException(failure: OidcDependencyFailure) =
    inherit Exception("OIDC trust evidence could not be admitted.")
    member _.Failure = failure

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

    let retrieve (uri: Uri) token =
        task {
            use! response = client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)

            if not response.IsSuccessStatusCode then
                let failure =
                    if int response.StatusCode >= 500 || int response.StatusCode = 429 then
                        OidcDependencyFailure.Unavailable
                    else
                        OidcDependencyFailure.Untrusted

                raise (OidcDependencyException failure)

            do! response.Content.LoadIntoBufferAsync(65536L, token)
            return! response.Content.ReadAsByteArrayAsync(token)
        }

    let fetch () =
        task {
            let started = clock.GetTimestamp()
            use bound = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token)
            bound.CancelAfter fetchBudget

            try
                let! bytes =
                    retrieve (OidcAuthority.discoveryLocation configuration.Issuer) bound.Token

                match
                    OidcAuthority.validateMetadata configuration.Issuer (ReadOnlyMemory bytes)
                with
                | Error _ -> return Error OidcDependencyFailure.Untrusted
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
                        return Error OidcDependencyFailure.Untrusted
                    else
                        let! keys = retrieve (Uri metadata.JwksUri) bound.Token

                        let keySet =
                            Microsoft.IdentityModel.Tokens.JsonWebKeySet(
                                Text.Encoding.UTF8.GetString keys
                            )

                        let signing = keySet.GetSigningKeys()

                        if
                            bound.IsCancellationRequested
                            || clock.GetElapsedTime started >= fetchBudget
                        then
                            return Error OidcDependencyFailure.Unavailable
                        elif signing.Count = 0 then
                            return Error OidcDependencyFailure.Untrusted
                        else
                            for key in signing do
                                metadata.SigningKeys.Add key

                            return Ok metadata
            with
            | :? OidcDependencyException as error -> return Error error.Failure
            | :? HttpRequestException as error when
                error.HttpRequestError = HttpRequestError.SecureConnectionError
                ->
                return Error OidcDependencyFailure.Untrusted
            | :? HttpRequestException
            | :? OperationCanceledException -> return Error OidcDependencyFailure.Unavailable
            | :? ArgumentException
            | :? FormatException
            | :? Text.Json.JsonException
            | :? InvalidOperationException -> return Error OidcDependencyFailure.Untrusted
        }

    let get force (token: CancellationToken) =
        task {
            token.ThrowIfCancellationRequested()

            let request =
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
                            TaskCompletionSource<
                                Result<OpenIdConnectConfiguration, OidcDependencyFailure>
                             >(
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

            try
                return! request.WaitAsync(TimeSpan.FromSeconds 6., clock, token)
            with :? TimeoutException ->
                return Error OidcDependencyFailure.Unavailable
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
