namespace ClaimGrind.Server

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Text.Json
open System.Security.Claims
open System.Globalization
open ClaimGrind.Application

module OidcAuthority =
    /// How the provider may sign what it states: ID tokens, access tokens and logout tokens alike.
    let internal acceptedAlgorithms =
        [|
            Microsoft.IdentityModel.Tokens.SecurityAlgorithms.RsaSha256
            Microsoft.IdentityModel.Tokens.SecurityAlgorithms.RsaSsaPssSha256
        |]

    let private httpsUri allowQuery (value: string) =
        try
            let uri = Uri(value, UriKind.Absolute)

            if
                uri.Scheme = Uri.UriSchemeHttps
                && uri.UserInfo = ""
                && (allowQuery || uri.Query = "")
                && uri.Fragment = ""
                && uri.HostNameType <> UriHostNameType.Unknown
            then
                Ok uri
            else
                Error AuthenticationFailure.UriInvalid
        with :? UriFormatException ->
            Error AuthenticationFailure.UriInvalid

    let parse value = httpsUri false value

    let discoveryLocation (issuer: Uri) =
        Uri(issuer.AbsoluteUri.TrimEnd('/') + "/.well-known/openid-configuration")

    let validateMetadata (issuer: Uri) (source: ReadOnlyMemory<byte>) =
        try
            use document = JsonDocument.Parse(source)
            let root = document.RootElement

            let names =
                if root.ValueKind = JsonValueKind.Object then
                    root.EnumerateObject() |> Seq.map _.Name |> Seq.toList
                else
                    []

            let text (name: string) =
                match
                    root.ValueKind = JsonValueKind.Object,
                    names.Length = (names |> Set.ofList |> Set.count)
                with
                | true, true ->
                    match root.TryGetProperty(name) with
                    | true, property when property.ValueKind = JsonValueKind.String ->
                        property.GetString() |> Option.ofObj
                    | _ -> None
                | _ -> None

            match
                text "issuer", text "authorization_endpoint", text "token_endpoint", text "jwks_uri"
            with
            | Some actual, Some authorization, Some token, Some jwks when
                String.Equals(actual, issuer.AbsoluteUri, StringComparison.Ordinal)
                && ([ authorization; token; jwks ]
                    |> List.forall (fun value -> Result.isOk (parse value)))
                ->
                match
                    text "end_session_endpoint" |> Option.bind (httpsUri true >> Result.toOption)
                with
                | Some endpoint -> Ok endpoint
                | None -> Error AuthenticationFailure.MetadataInvalid
            | _ -> Error AuthenticationFailure.MetadataInvalid
        with :? JsonException ->
            Error AuthenticationFailure.MetadataInvalid

module PrincipalIdentity =
    let private nonBlank (value: string) =
        not (String.IsNullOrWhiteSpace value) && value.Length <= 512

    let human (issuer: Uri) subject =
        if nonBlank subject then
            AuthenticatedPrincipals.human issuer.AbsoluteUri subject
        else
            Error AuthenticationFailure.SubjectInvalid

    let service (issuer: Uri) clientId =
        if nonBlank clientId then
            AuthenticatedPrincipals.service issuer.AbsoluteUri clientId
        else
            Error AuthenticationFailure.ClientInvalid

    let private authenticatedIdentity (principal: ClaimsPrincipal) =
        match principal.Identities |> Seq.toList with
        | [ identity ] when identity.IsAuthenticated -> Some identity
        | _ -> None

    let private uniqueClaim (name: string) (identity: ClaimsIdentity) =
        match
            identity.Claims
            |> Seq.filter (fun claim -> String.Equals(claim.Type, name, StringComparison.Ordinal))
            |> Seq.toList
        with
        | [ claim ] -> Some claim
        | _ -> None

    let private singleClaim name identity =
        uniqueClaim name identity |> Option.map _.Value

    let private claims (identity: ClaimsIdentity) =
        let emailVerified =
            match uniqueClaim "email_verified" identity with
            | Some claim when claim.ValueType = ClaimValueTypes.Boolean ->
                String.Equals(claim.Value, "true", StringComparison.OrdinalIgnoreCase)
            | _ -> false

        ClaimGrind.Application.Contracts.RequesterClaims.admit
            (singleClaim "name" identity)
            (singleClaim "preferred_username" identity)
            (singleClaim "email" identity)
            emailVerified

    let fromBrowserSession issuer principal =
        match authenticatedIdentity principal with
        | Some identity ->
            match singleClaim "sub" identity with
            | Some subject ->
                human issuer subject
                |> Result.map (AuthenticatedPrincipals.withClaims (claims identity))
            | None -> Error AuthenticationFailure.SubjectInvalid
        | None -> Error AuthenticationFailure.SubjectInvalid

    let private optionalClaim name (identity: ClaimsIdentity) =
        match
            identity.Claims
            |> Seq.filter (fun claim -> String.Equals(claim.Type, name, StringComparison.Ordinal))
            |> Seq.toList
        with
        | [] -> Ok None
        | [ claim ] when nonBlank claim.Value -> Ok(Some claim.Value)
        | _ -> Error AuthenticationFailure.ClaimAmbiguous

    let private clientIdentity identity =
        match optionalClaim "azp" identity, optionalClaim "client_id" identity with
        | Ok(Some first), Ok(Some second) when first = second -> Some first
        | Ok(Some value), Ok None -> Some value
        | _ -> None

    let private instant name identity =
        let numeric =
            [
                ClaimValueTypes.Integer
                ClaimValueTypes.Integer32
                ClaimValueTypes.Integer64
            ]

        uniqueClaim name identity
        |> Option.bind (fun claim ->
            match Int64.TryParse(claim.Value, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, seconds when
                List.contains claim.ValueType numeric
                && seconds >= 0L
                && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
                ->
                Some(DateTimeOffset.FromUnixTimeSeconds seconds)
            | _ -> None)

    /// The methods the provider states. A validated token presents each text element of the claim as
    /// a claim of its own, and a lone text like a list of one; anything else is not text.
    let private statedMethods (identity: ClaimsIdentity) =
        identity.Claims
        |> Seq.filter (fun claim ->
            String.Equals(claim.Type, "amr", StringComparison.Ordinal)
            && claim.ValueType = ClaimValueTypes.String)
        |> Seq.map _.Value

    /// The one place that decides whether a person's sign-in is proven, for the browser's ID token
    /// and the command line's access token alike.
    let private personSignIn accepted identity =
        match instant "iat" identity, instant "auth_time" identity with
        | Some issued, Some authenticated when authenticated <= issued ->
            let authentication =
                {
                    IssuedAt = issued
                    AuthenticatedAt = authenticated
                }

            if AcceptedMethods.provenBy (statedMethods identity) accepted then
                Some(PersonSignIn.Proven authentication)
            else
                Some(PersonSignIn.Unproven authentication)
        | _ -> None

    let browserSignIn accepted principal =
        authenticatedIdentity principal
        |> Option.bind (fun identity ->
            if singleClaim "typ" identity = Some "ID" then
                personSignIn accepted identity
            else
                None)

    /// The provider's name for the session that the sign-in belongs to, if it states one.
    let providerSession principal =
        authenticatedIdentity principal
        |> Option.bind (singleClaim "sid")
        |> Option.filter nonBlank

    /// What the ID token of an approving sign-in proves. Its nonce is the fingerprint of the approved
    /// request; whether that is the request at hand is the writer's to decide.
    let fromApproval issuer client accepted principal =
        let unusable = PresentedApproval.Unusable

        match authenticatedIdentity principal with
        | Some identity when
            singleClaim "typ" identity = Some "ID" && clientIdentity identity = Some client
            ->
            match
                singleClaim "sub" identity |> Option.map (human issuer),
                singleClaim "nonce" identity,
                personSignIn accepted identity
            with
            | Some(Ok _), Some _, Some(PersonSignIn.Unproven _) ->
                unusable ClaimGrind.Application.Contracts.ApprovalProblem.SecondFactorMissing
            | Some(Ok person), Some fingerprint, Some(PersonSignIn.Proven signIn) ->
                PresentedApproval.Verified
                    {
                        Person = AuthenticatedPrincipals.key person
                        Fingerprint = fingerprint
                        SignIn = signIn
                    }
            | _ -> unusable ClaimGrind.Application.Contracts.ApprovalProblem.Unverified
        | _ -> unusable ClaimGrind.Application.Contracts.ApprovalProblem.Unverified

    let fromAccessToken issuer cliClient serviceClients accepted principal =
        match authenticatedIdentity principal with
        | None -> Error AuthenticationFailure.PrincipalUnauthenticated
        | Some identity ->
            let admit principal proof =
                principal
                |> Result.map (
                    AuthenticatedPrincipals.withClaims (claims identity)
                    >> AuthenticatedPrincipals.withCredential proof
                    >> SignedIn.Proven
                )

            match
                singleClaim "typ" identity,
                clientIdentity identity,
                singleClaim "claimgrind_principal" identity
            with
            | Some "Bearer", Some client, Some "human" when client = cliClient ->
                match singleClaim "sub" identity, personSignIn accepted identity with
                | Some subject, Some(PersonSignIn.Proven proof) ->
                    admit (human issuer subject) (VerifiedCredential.HumanBearer proof)
                | Some subject, Some(PersonSignIn.Unproven _) ->
                    human issuer subject
                    |> Result.map (AuthenticatedPrincipals.key >> SignedIn.Unproven)
                | _ -> Error AuthenticationFailure.PrincipalInvalid
            | Some "Bearer", Some client, Some "service" when Set.contains client serviceClients ->
                match instant "iat" identity with
                | Some issued ->
                    admit (service issuer client) (VerifiedCredential.MachineBearer issued)
                | None -> Error AuthenticationFailure.PrincipalInvalid
            | _ -> Error AuthenticationFailure.PrincipalInvalid
