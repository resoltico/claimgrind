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

type private IssuerAnswer = Result<OpenIdConnectConfiguration, OidcDependencyFailure>

/// One question to the provider. The instant is when it was put, so that its age says what it can
/// have seen.
[<NoComparison; ReferenceEquality>]
type private IssuerQuestion =
    {
        PutAt: int64
        Answer: Task<IssuerAnswer>
    }

[<NoComparison; NoEquality>]
type private IssuerKnowledge =
    {
        /// The last trusted metadata and when it was read. Only its age ends it.
        Trusted: (OpenIdConnectConfiguration * int64) option
        /// The latest question, whether or not it is answered.
        Latest: IssuerQuestion option
        /// A handler met a key it does not know.
        RenewalWanted: bool
        /// Those who can only use an answer to a question that is still to be put.
        Searching: TaskCompletionSource<IssuerAnswer> option
        /// Trust was established and has not been reported lost since.
        Established: bool
        Disposed: bool
    }

/// The interactive and bearer handlers share one bounded issuer/configuration/key cache.
/// Freshness uses elapsed time; wall clock changes do not extend cached trust.
type internal IssuerMetadata
    (configuration: OidcConfiguration, client: HttpClient, clock: TimeProvider) =
    let sync = obj ()

    /// How long trusted metadata serves without another answer.
    let trustedFor = TimeSpan.FromMinutes 2.

    /// Between two questions to the provider, however many ask.
    let betweenQuestions = TimeSpan.FromSeconds 2.
    let fetchBudget = TimeSpan.FromSeconds 5.
    let lifetime = new CancellationTokenSource()

    let mutable knowledge =
        {
            Trusted = None
            Latest = None
            RenewalWanted = false
            Searching = None
            Established = false
            Disposed = false
        }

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
            let! result =
                task {
                    try
                        // Also a provider that ignores the cancellation leaves the question answered.
                        return!
                            fetchEvidence().WaitAsync(fetchBudget + TimeSpan.FromSeconds 1., clock)
                    with :? TimeoutException ->
                        return Error(OidcDependencyFailure.Unavailable, None)
                }

            let established = Result.isOk result

            match result with
            | Error(OidcDependencyFailure.Untrusted, Some cause) ->
                let lost =
                    lock sync (fun () ->
                        let was = knowledge.Established
                        knowledge <- { knowledge with Established = false }
                        was)

                if lost then
                    ClaimGrind.Application.Runtime.reportSecurityEventWith
                        ClaimGrind.Application.Contracts.SecurityEvent.IdentityTrustLost
                        [ ClaimGrind.Application.SecurityEventDetail.IdentityTrust cause ]
            | _ when established ->
                lock sync (fun () -> knowledge <- { knowledge with Established = true })
            | _ -> ()

            return Result.mapError fst result
        }

    let trusted () =
        match knowledge.Trusted with
        | Some(metadata, readAt) when
            not knowledge.Disposed && clock.GetElapsedTime readAt < trustedFor
            ->
            Some metadata
        | _ -> None

    /// How long until the provider may be asked again.
    let pause () =
        match knowledge.Latest with
        | Some latest -> betweenQuestions - clock.GetElapsedTime latest.PutAt
        | None -> TimeSpan.Zero

    let waiting () =
        knowledge.Latest |> Option.exists (fun latest -> not latest.Answer.IsCompleted)

    // These run under the lock. Whoever changes what is known decides there what follows from it.

    /// Puts the next question. Everybody who waited for one gets its answer.
    let rec put () =
        let answer =
            TaskCompletionSource<IssuerAnswer> TaskCreationOptions.RunContinuationsAsynchronously

        let searching = knowledge.Searching

        knowledge <-
            { knowledge with
                Latest =
                    Some
                        {
                            PutAt = clock.GetTimestamp()
                            Answer = answer.Task
                        }
                RenewalWanted = false
                Searching = None
            }

        let work = fetch ()

        task {
            let! result =
                task {
                    try
                        let! result = work
                        return Choice1Of2 result
                    with error ->
                        return Choice2Of2 error
                }

            lock sync (fun () ->
                let settle (one: TaskCompletionSource<IssuerAnswer>) =
                    match result with
                    | Choice1Of2 result -> one.TrySetResult result |> ignore
                    | Choice2Of2 error -> one.TrySetException error |> ignore

                match result with
                | Choice1Of2(Ok metadata) ->
                    knowledge <-
                        { knowledge with
                            Trusted = Some(metadata, clock.GetTimestamp())
                        }
                | _ -> ()

                settle answer
                Option.iter settle searching
                proceed ())
        }
        |> ignore

        answer.Task

    /// Puts the question that a search waits for, as soon as the provider may be asked again.
    and proceed () =
        if knowledge.Searching.IsSome && not (waiting ()) then
            let pause = pause ()

            if pause <= TimeSpan.Zero then
                put () |> ignore
            else
                // A timer counts whole milliseconds, and a part of one would be no wait at all.
                let pause = TimeSpan.FromMilliseconds(ceil pause.TotalMilliseconds)

                task {
                    try
                        do! Task.Delay(pause, clock, lifetime.Token)
                        lock sync proceed
                    with :? OperationCanceledException ->
                        ()
                }
                |> ignore

    let refused = Task.FromResult<IssuerAnswer>(Error OidcDependencyFailure.Unavailable)

    /// The latest answer, or the one to a question put now if the provider may be asked again.
    let ask () =
        match knowledge.Latest with
        | _ when knowledge.Disposed -> refused
        | Some latest when waiting () || pause () > TimeSpan.Zero -> latest.Answer
        | _ -> put ()

    /// The trusted keys at hand, without waiting for the provider, even where a sign-in has asked for
    /// newer ones.
    member _.Current = lock sync trusted

    /// Looks for a key that the trusted ones lack, for at most this long. Only an answer to a question
    /// put after the search began can show that the provider does not publish the key.
    member _.Seek(longest: TimeSpan) =
        task {
            let answer =
                lock sync (fun () ->
                    match knowledge.Searching with
                    | _ when knowledge.Disposed -> refused
                    | Some searching -> searching.Task
                    | None ->
                        let searching =
                            TaskCompletionSource<IssuerAnswer>
                                TaskCreationOptions.RunContinuationsAsynchronously

                        knowledge <-
                            { knowledge with
                                Searching = Some searching
                            }

                        proceed ()
                        searching.Task)

            try
                return! answer.WaitAsync(longest, clock)
            with :? TimeoutException ->
                return Error OidcDependencyFailure.Unavailable
        }

    /// The trusted metadata. A failed renewal does not end the trust that is left.
    member _.Get(token: CancellationToken) =
        task {
            token.ThrowIfCancellationRequested()

            let answer =
                lock sync (fun () ->
                    match trusted () with
                    | Some metadata when
                        not knowledge.RenewalWanted
                        || (not (waiting ()) && pause () > TimeSpan.Zero)
                        ->
                        Task.FromResult(Ok metadata)
                    | _ -> ask ())

            match! answer.WaitAsync token with
            | Ok metadata -> return Ok metadata
            | Error failure ->
                return lock sync trusted |> Option.map Ok |> Option.defaultValue (Error failure)
        }

    /// What the provider says now, or said less than 2 seconds ago.
    member _.GetFresh(token: CancellationToken) =
        task {
            token.ThrowIfCancellationRequested()
            return! (lock sync ask).WaitAsync token
        }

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

        member _.RequestRefresh() =
            lock sync (fun () -> knowledge <- { knowledge with RenewalWanted = true })

    interface IDisposable with
        member _.Dispose() =
            let searching =
                lock sync (fun () ->
                    if knowledge.Disposed then
                        None
                    else
                        let searching = knowledge.Searching

                        knowledge <-
                            { knowledge with
                                Disposed = true
                                Searching = None
                            }

                        Some searching)

            match searching with
            | None -> ()
            | Some searching ->
                searching
                |> Option.iter (fun one ->
                    one.TrySetResult(Error OidcDependencyFailure.Unavailable) |> ignore)

                lifetime.Cancel()
                client.Dispose()
                lifetime.Dispose()
