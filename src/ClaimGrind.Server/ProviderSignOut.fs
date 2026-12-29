namespace ClaimGrind.Server

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.WebUtilities
open Microsoft.IdentityModel.Tokens
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Server.Composition

/// Answers the message in which the identity provider says that a person signed out there. It carries
/// no cookie: its signature is the credential, and it is proven before it can wait for the store.
[<Sealed>]
type internal ProviderSignOutEndpoint
    (
        oidc: OidcConfiguration,
        metadata: IssuerMetadata,
        sessions: ISessionStore,
        providerSessionTag: string -> string,
        clock: TimeProvider
    ) =
    // Messages that name a key nobody knows wait for the provider here, away from all others.
    let seeking = AdmissionLease.limiter AdmissionPolicy.unknownSignOutKeys 0

    let logoutToken (body: byte array) =
        try
            use form = new FormReader(Encoding.UTF8.GetString body)

            match form.ReadForm().TryGetValue "logout_token" with
            | true, values when values.Count = 1 -> Option.ofObj values[0]
            | _ -> None
        with :? InvalidDataException ->
            None

    let unavailable =
        function
        | OidcDependencyFailure.Unavailable -> HostFailureReason.IdentityProviderUnavailable
        | OidcDependencyFailure.Untrusted -> HostFailureReason.IdentityProviderUntrusted

    let seek (message: SignOutToken.Unproven) =
        task {
            use _wait = AdmissionLease.observeWait AdmissionGate.SignOutKeys
            use admission = seeking.AttemptAcquire 1

            if not admission.IsAcquired then
                return Error HostFailureReason.RateLimited
            else
                use _active = AdmissionLease.observeWork AdmissionGate.SignOutKeys
                let! found = metadata.Seek AdmissionPolicy.signOutKeyWait

                return
                    found
                    |> Result.map (fun found -> message.Candidates found.SigningKeys)
                    |> Result.mapError unavailable
        }

    // A sender that stops waiting for the answer does not take its message back, so neither wait for
    // the provider ends with the request. Each has its own bound.
    let keysFor (message: SignOutToken.Unproven) =
        task {
            let! known =
                match metadata.Current with
                | Some current -> Task.FromResult(Ok current)
                | None -> metadata.Get CancellationToken.None

            match known with
            | Error failure -> return Error(unavailable failure)
            | Ok current ->
                match message.Candidates current.SigningKeys with
                | [] when message.NamesKey -> return! seek message
                | keys -> return Ok keys
        }

    let finish (named: NamedSignOut) =
        task {
            let signOut =
                match named.Session, named.Person with
                | Some session, person ->
                    ProviderSignOut.Session(providerSessionTag session, person)
                | None, Some person -> ProviderSignOut.Person person
                | None, None -> invalidOp "A proven message names a person or a session."

            // The provider may stop waiting for the answer; what it said still holds.
            let! changes = sessions.EndFromProvider(signOut, CancellationToken.None)
            let actors = WebMetrics.sessionChanges changes

            if not changes.Ended.IsEmpty then
                Runtime.reportSecurityEventWith
                    SecurityEvent.ProviderSignOut
                    [ SecurityEventDetail.EndedByProvider(changes.Ended.Length, actors) ]
        }

    let answer (context: HttpContext) =
        task {
            let refused problem =
                Runtime.reportSecurityEventWith
                    SecurityEvent.ProviderSignOutRefused
                    [ SecurityEventDetail.SignOutRefused problem ]

                // The answer does not say why; the log does.
                Error HostFailureReason.InputInvalid

            match! HttpBody.readRequest AdmissionPolicy.signOutMessageBytes context with
            | Error problem -> return Error(RouteSupport.bodyFailureReason context problem)
            | Ok body ->
                match
                    logoutToken body
                    |> Option.map SignOutToken.read
                    |> Option.defaultValue (Error SignOutProblem.Unreadable)
                with
                | Error problem -> return refused problem
                | Ok message ->
                    match! keysFor message with
                    | Error reason -> return Error reason
                    | Ok [] -> return refused SignOutProblem.KeyUnknown
                    | Ok keys ->
                        match!
                            SignOutToken.verify
                                oidc.Issuer
                                oidc.ClientId
                                (clock.GetUtcNow())
                                keys
                                message
                        with
                        | Error problem -> return refused problem
                        | Ok named ->
                            try
                                do! finish named
                                return Ok()
                            with
                            | :? AdmissionRejectedException ->
                                return Error HostFailureReason.RateLimited
                            | error when Runtime.isSessionStoreUnavailable error ->
                                return Error HostFailureReason.SessionStoreUnavailable
        }

    let isForm (context: HttpContext) =
        match
            Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(
                Microsoft.Extensions.Primitives.StringSegment context.Request.ContentType
            )
        with
        | true, NonNull value ->
            value.MediaType.Equals(
                "application/x-www-form-urlencoded",
                StringComparison.OrdinalIgnoreCase
            )
        | _ -> false

    member _.Handle (context: HttpContext) (next: RequestDelegate) : Task =
        task {
            if context.Request.Path.Value <> HostPaths.providerSignOut.Path then
                do! next.Invoke context
            elif not (HttpMethods.IsPost context.Request.Method) then
                do! (RouteSupport.methodRejected context HttpMethods.Post []).ExecuteAsync context
            elif not (isForm context) then
                do!
                    (RouteSupport.gateFailure context GateFailure.UnsupportedMediaType).ExecuteAsync
                        context
            else
                match! answer context with
                | Ok() ->
                    HttpHeaders.noStore context
                    context.Response.ContentLength <- Nullable 0L
                | Error reason -> do! (RouteSupport.hostFailure context reason).ExecuteAsync context
        }

    interface IDisposable with
        member _.Dispose() = seeking.Dispose()
