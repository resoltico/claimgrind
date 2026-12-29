namespace ClaimGrind.Server

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts

open System
open System.Net
open System.Threading.Tasks
open Microsoft.AspNetCore.Antiforgery
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.Http

[<RequireQualifiedAccess>]
type internal CredentialMode =
    | Missing
    | BrowserCookie
    | Bearer
    | Mixed

module RequestGate =
    let private oidcHuman (configuration: OidcConfiguration) (context: HttpContext) =
        task {
            let! authentication =
                context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme)

            if not authentication.Succeeded then
                return Error GateFailure.SessionInvalid
            else
                match authentication.Principal |> Option.ofObj with
                | None -> return Error GateFailure.SessionInvalid
                | Some principal ->
                    match PrincipalIdentity.fromBrowserSession configuration.Issuer principal with
                    | Ok actor ->
                        match
                            authentication.Properties
                            |> Option.ofObj
                            |> Option.bind BrowserTicket.admission
                        with
                        | Some(BrowserAdmission.Proven proof) ->
                            return
                                actor
                                |> AuthenticatedPrincipals.withCredential (
                                    VerifiedCredential.Browser proof
                                )
                                |> SignedIn.Proven
                                |> Ok
                        | Some BrowserAdmission.Unproven ->
                            return Ok(SignedIn.Unproven(AuthenticatedPrincipals.key actor))
                        | None -> return Error GateFailure.SessionInvalid
                    | Error _ -> return Error GateFailure.SessionInvalid
        }

    let bearerActor (configuration: OidcConfiguration) (context: HttpContext) =
        task {
            let! authentication = context.AuthenticateAsync(AuthMiddleware.BearerScheme)

            if not authentication.Succeeded then
                return
                    match OidcDependencyException.tryFind authentication.Failure with
                    | Some OidcDependencyFailure.Unavailable ->
                        Error GateFailure.IdentityProviderUnavailable
                    | Some OidcDependencyFailure.Untrusted ->
                        Error GateFailure.IdentityProviderUntrusted
                    | None -> Error GateFailure.BearerInvalid
            else
                match authentication.Principal |> Option.ofObj with
                | None -> return Error GateFailure.BearerInvalid
                | Some principal ->
                    match
                        PrincipalIdentity.fromAccessToken
                            configuration.Issuer
                            configuration.CliClientId
                            configuration.ServiceClientIds
                            configuration.AcceptedMethods
                            principal
                    with
                    | Ok(SignedIn.Unproven _ as actor) ->
                        Runtime.reportSecurityEvent SecurityEvent.SecondFactorMissing

                        return Ok actor
                    | Ok actor -> return Ok actor
                    | Error _ -> return Error GateFailure.BearerInvalid
        }

    /// One credential mode per request. A failed bearer never falls back to a browser cookie.
    let internal credentialMode (context: HttpContext) =
        let suppliedBearer = context.Request.Headers.ContainsKey("Authorization")
        let suppliedCookie = context.Request.Cookies.ContainsKey("__Host-ClaimGrindSession")

        match suppliedBearer, suppliedCookie with
        | true, true -> CredentialMode.Mixed
        | true, false -> CredentialMode.Bearer
        | false, true -> CredentialMode.BrowserCookie
        | false, false -> CredentialMode.Missing

    /// The approval beside a credential. The command line brings its own as a token in a header, and a
    /// browser the one sealed in its cookie for this operation. Neither proves anything beside the
    /// other's credential.
    let internal presentedApproval
        (configuration: OidcConfiguration)
        operation
        (context: HttpContext)
        =
        task {
            let bearer = credentialMode context = CredentialMode.Bearer

            if not (context.Request.Headers.ContainsKey Approval.HeaderName) then
                return
                    operation
                    |> Option.filter (fun _ -> not bearer)
                    |> Option.map (BrowserApproval.presented context)
                    |> Option.defaultValue PresentedApproval.Missing
                    |> Ok
            elif not bearer then
                return Ok(PresentedApproval.Unusable ApprovalProblem.Unverified)
            else
                let! authentication = context.AuthenticateAsync AuthMiddleware.ApprovalScheme

                match
                    OidcDependencyException.tryFind authentication.Failure,
                    Option.ofObj authentication.Principal
                with
                | Some OidcDependencyFailure.Unavailable, _ ->
                    return Error GateFailure.IdentityProviderUnavailable
                | Some OidcDependencyFailure.Untrusted, _ ->
                    return Error GateFailure.IdentityProviderUntrusted
                | None, Some principal when authentication.Succeeded ->
                    return
                        PrincipalIdentity.fromApproval
                            configuration.Issuer
                            configuration.CliApprovalClientId
                            configuration.AcceptedMethods
                            principal
                        |> Ok
                | None, _ ->
                    return
                        match authentication.Failure with
                        | :? Microsoft.IdentityModel.Tokens.SecurityTokenExpiredException ->
                            ApprovalProblem.Expired
                        | _ -> ApprovalProblem.Unverified
                        |> PresentedApproval.Unusable
                        |> Ok
        }

    /// The refusal for a credential mode the route does not authenticate.
    let internal unsupportedCredential =
        function
        | CredentialMode.Missing -> GateFailure.CredentialMissing
        | CredentialMode.Mixed -> GateFailure.CredentialsMixed
        | CredentialMode.Bearer -> GateFailure.BearerNotAccepted
        | CredentialMode.BrowserCookie -> GateFailure.SessionInvalid

    let verifiedPrincipal (configuration: OidcConfiguration) (context: HttpContext) =
        match credentialMode context with
        | CredentialMode.Mixed
        | CredentialMode.Missing as mode -> Task.FromResult(Error(unsupportedCredential mode))
        | CredentialMode.Bearer -> bearerActor configuration context
        | CredentialMode.BrowserCookie -> oidcHuman configuration context

    let internal oneHeader name (context: HttpContext) =
        match context.Request.Headers.TryGetValue(name) with
        | true, values when values.Count = 1 ->
            Option.ofObj values[0] |> Option.filter (not << String.IsNullOrWhiteSpace)
        | _ -> None

    let private exactHost (origin: Uri) (context: HttpContext) =
        match oneHeader "Host" context with
        | Some supplied ->
            String.Equals(supplied, origin.Authority, StringComparison.OrdinalIgnoreCase)
        | None -> false

    let connection (endpoint: WebBinding) (context: HttpContext) =
        if not (exactHost endpoint.Origin context) then
            Error GateFailure.HostMismatch
        elif not (WebBindings.acceptsPeer endpoint context.Connection.RemoteIpAddress) then
            Error GateFailure.PeerRejected
        else
            Ok()

    let trustedConnection endpoint context =
        connection endpoint context |> Result.isOk

    let private secureConnection endpoint (context: HttpContext) =
        connection endpoint context
        |> Result.bind (fun () ->
            if context.Request.IsHttps then
                Ok()
            else
                Error GateFailure.NotHttps)

    let private matchingOrigin (endpoint: WebBinding) (context: HttpContext) =
        let expected = endpoint.Origin.GetLeftPart(UriPartial.Authority)

        match oneHeader "Origin" context with
        | Some supplied -> String.Equals(supplied, expected, StringComparison.Ordinal)
        | None -> false

    let private sameOriginFetch (context: HttpContext) =
        match oneHeader "Sec-Fetch-Site" context with
        | None -> not (context.Request.Headers.ContainsKey "Sec-Fetch-Site")
        | Some supplied ->
            String.Equals(supplied, "same-origin", StringComparison.OrdinalIgnoreCase)

    let private contentType (context: HttpContext) =
        context.Request.Headers.ContentType
        |> Seq.map string
        |> Seq.toList
        |> HttpJson.acceptsMedia

    let private identityEncoding (context: HttpContext) =
        not (context.Request.Headers.ContainsKey "Content-Encoding")
        || (oneHeader "Content-Encoding" context
            |> Option.exists (fun value ->
                String.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)))

    let private postShapeWith acceptsMedia origin maximumBytes context =
        match connection origin context with
        | Error failure -> Error failure
        | Ok() when not (matchingOrigin origin context) -> Error GateFailure.OriginRejected
        | Ok() when not (sameOriginFetch context) -> Error GateFailure.FetchMetadataRejected
        | Ok() when not (identityEncoding context) || not (acceptsMedia context) ->
            Error GateFailure.UnsupportedMediaType
        | Ok() when HttpBody.declaredOverLimit (int64 maximumBytes) context ->
            Error GateFailure.BodyTooLarge
        | Ok() -> Ok()

    let postShape origin maximumBytes context =
        postShapeWith contentType origin maximumBytes context

    let validateAntiforgery (antiforgery: IAntiforgery) (context: HttpContext) =
        task {
            try
                do! antiforgery.ValidateRequestAsync(context)
                return Ok()
            with :? AntiforgeryValidationException ->
                return Error GateFailure.AntiforgeryRejected
        }

    let private bearerShape acceptsMedia origin maximumBytes (context: HttpContext) =
        match secureConnection origin context with
        | Error failure -> Error failure
        | Ok() when context.Request.Headers.ContainsKey("Origin") ->
            Error GateFailure.BearerOriginPresent
        | Ok() when not (identityEncoding context) || not (acceptsMedia context) ->
            Error GateFailure.UnsupportedMediaType
        | Ok() when HttpBody.declaredOverLimit (int64 maximumBytes) context ->
            Error GateFailure.BodyTooLarge
        | Ok() -> Ok()

    let actorGet configuration origin (context: HttpContext) =
        match secureConnection origin context with
        | Error failure -> Task.FromResult(Error failure)
        | Ok() when
            credentialMode context = CredentialMode.Bearer
            && context.Request.Headers.ContainsKey("Origin")
            ->
            Task.FromResult(Error GateFailure.BearerOriginPresent)
        | Ok() -> verifiedPrincipal configuration context

    let internal antiforgeryHeader = "X-ClaimGrind-Antiforgery"

    let private hasSingletonAntiforgery context =
        oneHeader antiforgeryHeader context
        |> Option.exists (fun value -> not (value.Contains ','))

    let private verifyBrowserPost headerOnly configuration antiforgery context =
        task {
            match! verifiedPrincipal configuration context with
            | Error failure -> return Error failure
            | Ok _ when headerOnly && not (hasSingletonAntiforgery context) ->
                return Error GateFailure.AntiforgeryRejected
            | Ok principal ->
                let! validated = validateAntiforgery antiforgery context
                return validated |> Result.map (fun () -> principal)
        }

    let private browserPost
        acceptsMedia
        headerOnly
        configuration
        origin
        maximumBytes
        antiforgery
        context
        =
        match postShapeWith acceptsMedia origin maximumBytes context with
        | Error reason -> Task.FromResult(Error reason)
        | Ok() -> verifyBrowserPost headerOnly configuration antiforgery context

    let private actorPostWith
        acceptsMedia
        headerOnly
        configuration
        origin
        maximumBytes
        antiforgery
        (context: HttpContext)
        =
        match credentialMode context with
        | CredentialMode.Missing
        | CredentialMode.Mixed as mode -> Task.FromResult(Error(unsupportedCredential mode))
        | CredentialMode.Bearer ->
            match bearerShape acceptsMedia origin maximumBytes context with
            | Error failure -> Task.FromResult(Error failure)
            | Ok() -> verifiedPrincipal configuration context
        | CredentialMode.BrowserCookie ->
            if not context.Request.IsHttps then
                Task.FromResult(Error GateFailure.NotHttps)
            else
                browserPost
                    acceptsMedia
                    headerOnly
                    configuration
                    origin
                    maximumBytes
                    antiforgery
                    context

    let actorPost configuration origin maximumBytes antiforgery context =
        actorPostWith contentType false configuration origin maximumBytes antiforgery context

    let internal actorUpload acceptsMedia configuration origin maximumBytes antiforgery context =
        actorPostWith acceptsMedia true configuration origin maximumBytes antiforgery context
