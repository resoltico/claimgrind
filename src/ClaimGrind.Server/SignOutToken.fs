namespace ClaimGrind.Server

open System
open System.Text.Json
open System.Threading.Tasks
open Microsoft.IdentityModel.JsonWebTokens
open Microsoft.IdentityModel.Tokens
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

/// Whom a proven message names, in the provider's own words.
type internal NamedSignOut =
    {
        Person: PrincipalKey option
        Session: string option
    }

/// The logout token of OpenID Connect Back-Channel Logout 1.0. Whoever can send one that passes can
/// sign people out, so each rule refuses by itself.
module internal SignOutToken =
    [<Literal>]
    let private TokenType = "logout+jwt"

    [<Literal>]
    let private Event = "http://schemas.openid.net/event/backchannel-logout"

    /// How far the provider's clock may be from this one, as for sign-ins.
    let private skew = TimeSpan.FromMinutes 1.

    /// The provider sends the message as the person signs out and does not repeat it.
    let private longestDelivery = TimeSpan.FromMinutes 5.

    /// A token whose header can belong to a logout token. Nothing in it is proven yet.
    [<Sealed>]
    type Unproven internal (token: JsonWebToken) =
        member internal _.Token = token

        /// The published keys that may have signed it; all of them if it names none.
        member _.Candidates(keys: SecurityKey seq) =
            if String.IsNullOrEmpty token.Kid then
                List.ofSeq keys
            else
                keys
                |> Seq.filter (fun key ->
                    String.Equals(key.KeyId, token.Kid, StringComparison.Ordinal))
                |> List.ofSeq

        /// Whether newer keys could hold the one it names.
        member _.NamesKey = not (String.IsNullOrEmpty token.Kid)

    let read (raw: string) =
        try
            let token = JsonWebToken raw

            // Without this rule an ID token of the same provider could serve as a logout token.
            if not (String.Equals(token.Typ, TokenType, StringComparison.Ordinal)) then
                Error SignOutProblem.TypeRejected
            elif not (Array.contains token.Alg OidcAuthority.acceptedAlgorithms) then
                Error SignOutProblem.AlgorithmRejected
            else
                Ok(Unproven token)
        with
        | :? ArgumentException
        | :? FormatException
        | :? JsonException
        | :? SecurityTokenException -> Error SignOutProblem.Unreadable

    let private signedBy (keys: SecurityKey list) (token: JsonWebToken) =
        task {
            // The claims are judged below, each with its own cause.
            let parameters =
                TokenValidationParameters(
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = false,
                    ValidateIssuerSigningKey = true,
                    RequireSignedTokens = true,
                    ValidAlgorithms = OidcAuthority.acceptedAlgorithms,
                    IssuerSigningKeys = keys
                )

            let! result = JsonWebTokenHandler().ValidateTokenAsync(token, parameters)
            return result.IsValid
        }

    [<RequireQualifiedAccess>]
    type private Claim<'value> =
        | Absent
        | Unusable
        | Stated of 'value

    let private judge (issuer: Uri) client (now: DateTimeOffset) (claims: JsonElement) =
        let text (name: string) =
            match claims.TryGetProperty name with
            | false, _ -> Claim.Absent
            | true, value when value.ValueKind = JsonValueKind.String ->
                match value.GetString() with
                | NonNull stated when not (String.IsNullOrWhiteSpace stated) && stated.Length <= 512 ->
                    Claim.Stated stated
                | _ -> Claim.Unusable
            | true, _ -> Claim.Unusable

        let instant (name: string) =
            match claims.TryGetProperty name with
            | true, value when value.ValueKind = JsonValueKind.Number ->
                match value.TryGetInt64() with
                | true, seconds when
                    seconds >= 0L && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
                    ->
                    Some(DateTimeOffset.FromUnixTimeSeconds seconds)
                | _ -> None
            | _ -> None

        let audience =
            match claims.TryGetProperty "aud" with
            | true, value when value.ValueKind = JsonValueKind.Array && value.GetArrayLength() = 1 ->
                Some value[0]
            | true, value -> Some value
            | false, _ -> None
            |> Option.filter (fun value -> value.ValueKind = JsonValueKind.String)
            |> Option.bind (fun value -> Option.ofObj (value.GetString()))

        let timely =
            match instant "iat", instant "exp" with
            | Some issued, Some expires ->
                now - issued <= longestDelivery && issued - now <= skew && now - expires < skew
            | _ -> false

        let signOut =
            match claims.TryGetProperty "events" with
            | true, events when events.ValueKind = JsonValueKind.Object ->
                match events.TryGetProperty Event with
                | true, event -> event.ValueKind = JsonValueKind.Object
                | false, _ -> false
            | _ -> false

        let nonce, _ = claims.TryGetProperty "nonce"

        if text "iss" <> Claim.Stated issuer.AbsoluteUri then
            Error SignOutProblem.IssuerRejected
        elif audience <> Some client then
            Error SignOutProblem.AudienceRejected
        elif not timely then
            Error SignOutProblem.TimeRejected
        elif not signOut then
            Error SignOutProblem.EventMissing
        elif nonce then
            Error SignOutProblem.NoncePresent
        else
            // A repeated message ends at most what a new one would, so its identifier is not kept.
            match text "jti", text "sub", text "sid" with
            | (Claim.Absent | Claim.Unusable), _, _ -> Error SignOutProblem.IdentifierMissing
            | _, Claim.Unusable, _
            | _, _, Claim.Unusable
            | _, Claim.Absent, Claim.Absent -> Error SignOutProblem.NobodyNamed
            | _, Claim.Absent, Claim.Stated session ->
                Ok
                    {
                        Person = None
                        Session = Some session
                    }
            | _, Claim.Stated subject, session ->
                match PrincipalIdentity.human issuer subject with
                | Error _ -> Error SignOutProblem.NobodyNamed
                | Ok person ->
                    Ok
                        {
                            Person = Some(AuthenticatedPrincipals.key person)
                            Session =
                                match session with
                                | Claim.Stated name -> Some name
                                | Claim.Absent
                                | Claim.Unusable -> None
                        }

    /// Proves the signature by one of the candidate keys first, then judges what the token states.
    let verify issuer client now keys (unproven: Unproven) : Task<Result<NamedSignOut, _>> =
        task {
            let! signed = signedBy keys unproven.Token

            if not signed then
                return Error SignOutProblem.SignatureInvalid
            else
                try
                    use claims =
                        JsonDocument.Parse(
                            ReadOnlyMemory(
                                Base64UrlEncoder.DecodeBytes unproven.Token.EncodedPayload
                            )
                        )

                    return judge issuer client now claims.RootElement
                with :? JsonException ->
                    return Error SignOutProblem.Unreadable
        }
