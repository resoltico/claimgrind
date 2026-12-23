namespace ClaimGrind.Server

open System
open System.IO
open System.Globalization
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Application
open ClaimGrind.Domain
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Antiforgery
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Http

[<RequireQualifiedAccess>]
type internal SessionInterruption =
    | Unavailable
    | LogoutUnconfirmed

type internal SessionInterruptedException(reason: SessionInterruption) =
    inherit Exception("Browser session work was interrupted.")
    member _.Reason = reason

type internal BrowserSignInRejectedException() =
    inherit Exception("Browser sign-in proof was refused.")

module internal BrowserTicket =
    let flowProperty = "ClaimGrind.BrowserFlow"
    let idTokenProperty = "ClaimGrind.IdToken"
    let private issueProperty = "ClaimGrind.BrowserIssued"
    let private authenticationProperty = "ClaimGrind.BrowserAuthenticated"

    let private startProperty = "ClaimGrind.BrowserSignInStarted"

    /// Records when a sign-in began. The handler returns these properties only through its
    /// protected state, so the browser that carries them can neither read nor change them.
    let recordStart (properties: AuthenticationProperties) (started: DateTimeOffset) =
        properties.Items[startProperty] <-
            started.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)

    let takeStart (properties: AuthenticationProperties) =
        match properties.Items.TryGetValue startProperty with
        | true, NonNull value ->
            properties.Items.Remove startProperty |> ignore

            match Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, instant when instant <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() ->
                Some(DateTimeOffset.FromUnixTimeMilliseconds instant)
            | _ -> None
        | _ -> None

    let recordProof (properties: AuthenticationProperties) (proof: HumanAuthentication) =
        let seconds (instant: DateTimeOffset) =
            instant.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)

        properties.Items[issueProperty] <- seconds proof.IssuedAt
        properties.Items[authenticationProperty] <- seconds proof.AuthenticatedAt

    let takeProof (properties: AuthenticationProperties) =
        let take key =
            match properties.Items.TryGetValue key with
            | true, NonNull value ->
                properties.Items.Remove key |> ignore

                match Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
                | true, seconds when seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ->
                    Some(DateTimeOffset.FromUnixTimeSeconds seconds)
                | _ -> None
            | _ -> None

        match take issueProperty, take authenticationProperty with
        | Some issued, Some authenticated ->
            Some
                {
                    IssuedAt = issued
                    AuthenticatedAt = authenticated
                }
        | _ -> None

    let private credentialProperty = "ClaimGrind.BrowserCredential"
    let private requestScope = obj ()

    let markRequest key (context: HttpContext) =
        let digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key: string))
        context.Items[requestScope] <- Convert.ToHexStringLower digest

    let scope (context: HttpContext) =
        match context.Items.TryGetValue requestScope with
        | true, (:? string as value) -> value
        | _ -> ""

    let bind (properties: AuthenticationProperties) credential =
        properties.Items[credentialProperty] <-
            match credential with
            | BrowserCredential.StatusOnly -> "status"
            | BrowserCredential.Protected(installation, recovery, actor, generation) ->
                String.Join(
                    "/",
                    installation.ToString("D"),
                    recovery.ToString("D"),
                    ActorId.format actor,
                    (Sequence.value generation).ToString(CultureInfo.InvariantCulture)
                )

    let credential (properties: AuthenticationProperties) =
        match properties.Items.TryGetValue credentialProperty with
        | true, "status" -> Some BrowserCredential.StatusOnly
        | true, NonNull value ->
            match value.Split '/' with
            | [| installation; recovery; actor; generation |] ->
                match
                    Guid.TryParseExact(installation, "D"),
                    Guid.TryParseExact(recovery, "D"),
                    Guid.TryParseExact(actor, "D"),
                    Int64.TryParse(generation, NumberStyles.None, CultureInfo.InvariantCulture)
                with
                | (true, installation), (true, recovery), (true, actor), (true, generation) ->
                    match ActorId.create actor, Sequence.create generation with
                    | Some actor, Some generation ->
                        Some(BrowserCredential.Protected(installation, recovery, actor, generation))
                    | _ -> None
                | _ -> None
            | _ -> None
        | _ -> None

type internal BrowserAntiforgeryScope() =
    interface IAntiforgeryAdditionalDataProvider with
        member _.GetAdditionalData context = BrowserTicket.scope context

        member _.ValidateAdditionalData(context, issued) =
            String.Equals(issued, BrowserTicket.scope context, StringComparison.Ordinal)

/// Cookies contain only a protected random lookup key; PostgreSQL owns ticket deadlines.
[<Sealed>]
type internal OidcTicketStore
    (
        issuer: Uri,
        idle: TimeSpan,
        absolute: TimeSpan,
        storage: ISessionStore,
        protection: IDataProtectionProvider,
        diagnose: string -> unit
    ) =
    // Each ticket is sealed to its row: the cookie key digest, principal, credential and deadlines.
    // A ticket copied to another row, or a row whose facts were changed, does not open.
    let protector binding =
        protection.CreateProtector(
            "ClaimGrind.Server.DatabaseSessionTicket.2",
            SessionBinding.purposes binding
        )

    let protect binding ticket =
        let clear = TicketSerializer.Default.Serialize ticket

        try
            if clear.Length > 524288 then
                invalidOp "The OIDC session ticket is too large."

            (protector binding).Protect clear
        finally
            CryptographicOperations.ZeroMemory clear

    let decode binding bytes =
        let clear = (protector binding).Unprotect bytes

        try
            if clear.Length > 524288 then
                raise (InvalidDataException "Invalid session ticket.")

            TicketSerializer.Default.Deserialize clear |> Option.ofObj
        finally
            CryptographicOperations.ZeroMemory clear

    let report code =
        try
            diagnose code
        with
        | :? IOException
        | :? ObjectDisposedException -> ()

    let unavailable () = report "OIDC_SESSION_UNAVAILABLE"

    let whenUnavailable reason =
        unavailable ()
        SessionInterruptedException(reason)

    let unreadable () = report "OIDC_SESSION_UNREADABLE"

    let principal (ticket: AuthenticationTicket) =
        PrincipalIdentity.fromBrowserSession issuer ticket.Principal
        |> Result.map AuthenticatedPrincipals.key
        |> Result.defaultWith (fun _ -> raise (InvalidDataException "Invalid session principal."))

    /// The ticket's own credential must state the facts its row carries.
    let describes (binding: SessionBinding) credential =
        match credential with
        | Some BrowserCredential.StatusOnly ->
            binding.CredentialActor.IsNone && binding.CredentialGeneration.IsNone
        | Some(BrowserCredential.Protected(installation, recovery, actor, generation)) ->
            installation = binding.Installation
            && recovery = binding.RecoveryGeneration
            && Some(ActorId.value actor) = binding.CredentialActor
            && Some(Sequence.value generation) = binding.CredentialGeneration
        | None -> false

    let associated expected credential binding bytes =
        try
            decode binding bytes
            |> Option.exists (fun ticket ->
                PrincipalKey.naturalKey (principal ticket) = expected
                && (BrowserTicket.credential ticket.Properties) = credential
                && describes binding credential)
        with
        | :? CryptographicException
        | :? InvalidDataException
        | :? EndOfStreamException
        | :? FormatException
        | :? OverflowException
        | :? ArgumentException -> false

    let store (ticket: AuthenticationTicket) token =
        task {
            let login =
                match ticket.Properties.Items.TryGetValue BrowserTicket.flowProperty with
                | true, NonNull raw ->
                    match
                        Guid.TryParseExact(raw, "D"), BrowserTicket.takeProof ticket.Properties
                    with
                    | (true, flow), Some proof -> Some(flow, proof)
                    | _ -> raise (BrowserSignInRejectedException())
                | _ when ticket.Properties.Items.ContainsKey BrowserTicket.idTokenProperty ->
                    raise (BrowserSignInRejectedException())
                | _ -> None

            let seal binding credential =
                ticket.Properties.Items.Remove BrowserTicket.flowProperty |> ignore
                BrowserTicket.bind ticket.Properties credential
                protect binding ticket

            let expiry = ticket.Properties.ExpiresUtc |> Option.ofNullable

            try
                let! changes =
                    storage.Create(principal ticket, login, seal, expiry, idle, absolute, token)

                let key = WebMetrics.sessionChanges changes
                WebMetrics.sessionStarted ()
                return key
            with
            | :? System.Security.Authentication.AuthenticationException ->
                return raise (BrowserSignInRejectedException())
            | error when Runtime.isSessionStoreUnavailable error ->
                return raise (whenUnavailable SessionInterruption.Unavailable)
        }

    let renew key (ticket: AuthenticationTicket) token =
        task {
            try
                if ticket.Properties.Items.ContainsKey BrowserTicket.flowProperty then
                    raise (InvalidDataException "A new sign-in requires a new browser ticket.")

                let! changes =
                    storage.Renew(
                        key,
                        principal ticket,
                        (fun binding -> protect binding ticket),
                        associated
                            (PrincipalKey.naturalKey (principal ticket))
                            (BrowserTicket.credential ticket.Properties),
                        token
                    )

                WebMetrics.sessionChanges changes
            with error when Runtime.isSessionStoreUnavailable error ->
                return raise (whenUnavailable SessionInterruption.Unavailable)
        }

    let retrieve key token : Task<AuthenticationTicket | null> =
        task {
            try
                let! changes = storage.Retrieve(key, token)
                let stored = WebMetrics.sessionChanges changes

                match stored with
                | None -> return null
                | Some stored ->
                    try
                        match decode stored.Binding stored.Payload with
                        | Some ticket when
                            PrincipalKey.naturalKey (principal ticket) = stored.Binding.PrincipalKey
                            && describes stored.Binding (BrowserTicket.credential ticket.Properties)
                            ->
                            return (ticket: AuthenticationTicket | null)
                        | _ ->
                            let! changes = storage.Remove(key, SessionEndReason.Invalid, token)
                            WebMetrics.sessionChanges changes
                            unreadable ()
                            return null
                    with
                    | :? CryptographicException
                    | :? InvalidDataException
                    | :? EndOfStreamException
                    | :? FormatException
                    | :? OverflowException
                    | :? ArgumentException ->
                        let! changes = storage.Remove(key, SessionEndReason.Invalid, token)
                        WebMetrics.sessionChanges changes
                        unreadable ()
                        return null
            with error when Runtime.isSessionStoreUnavailable error ->
                return raise (whenUnavailable SessionInterruption.Unavailable)
        }

    let remove key token =
        task {
            try
                let! changes = storage.Remove(key, SessionEndReason.Logout, token)
                WebMetrics.sessionChanges changes
            with error when Runtime.isSessionStoreUnavailable error ->
                return raise (whenUnavailable SessionInterruption.LogoutUnconfirmed)
        }

    let withContext (context: HttpContext) token action =
        task {
            use linked =
                CancellationTokenSource.CreateLinkedTokenSource(token, context.RequestAborted)

            return! action linked.Token
        }

    member _.StartFlow token =
        task {
            try
                return! storage.StartFlow token
            with error when Runtime.isSessionStoreUnavailable error ->
                return raise (whenUnavailable SessionInterruption.Unavailable)
        }

    interface ITicketStore with
        member _.StoreAsync(ticket) = store ticket CancellationToken.None
        member _.StoreAsync(ticket, token) = store ticket token

        member _.StoreAsync(ticket, context, token) =
            task {
                let! key = withContext context token (store ticket)
                BrowserTicket.markRequest key context
                return key
            }

        member _.RetrieveAsync(key) = retrieve key CancellationToken.None
        member _.RetrieveAsync(key, token) = retrieve key token

        member _.RetrieveAsync(key, context, token) =
            task {
                let! ticket = withContext context token (retrieve key)

                if not (isNull ticket) then
                    BrowserTicket.markRequest key context

                return ticket
            }

        member _.RenewAsync(key, ticket) =
            renew key ticket CancellationToken.None :> Task

        member _.RenewAsync(key, ticket, token) = renew key ticket token :> Task

        member _.RenewAsync(key, ticket, context, token) =
            withContext context token (renew key ticket) :> Task

        member _.RemoveAsync(key) =
            remove key CancellationToken.None :> Task

        member _.RemoveAsync(key, token) = remove key token :> Task

        member _.RemoveAsync(key, context, token) =
            withContext context token (remove key) :> Task
