namespace ClaimGrind.Application.Contracts

open System
open ClaimGrind.Domain

/// Optional authenticated identity-provider hints, independently bounded by current single-line admission.
type RequesterClaims =
    private
        {
            NameHint: PartyName option
            UsernameHint: PartyName option
            EmailHint: PartyName option
            VerifiedEmail: bool
        }

    member this.Name = this.NameHint
    member this.PreferredUsername = this.UsernameHint
    member this.Email = this.EmailHint
    member this.EmailVerified = this.VerifiedEmail

module RequesterClaims =
    let admit name username email emailVerified =
        let hint value =
            value
            |> Option.bind (fun raw ->
                PartyName.parse raw |> Result.bind PartyName.admit |> Result.toOption)

        let email = hint email

        {
            NameHint = hint name
            UsernameHint = hint username
            EmailHint = email
            VerifiedEmail = email.IsSome && emailVerified
        }

    let empty = admit None None None false

type UnregisteredRequester =
    {
        Issuer: string
        Subject: string
        Claims: RequesterClaims
    }

type RequesterWithoutRoles =
    {
        Self: ActorRef
        InstallationId: Guid
        BusinessDate: DateOnly
        TimeZone: string
    }

[<RequireQualifiedAccess>]
type RequesterState =
    | Active of ActorContext
    | NoRoles of RequesterWithoutRoles
    | Disabled of ActorRef
    | NotRegistered of UnregisteredRequester
    | AccessPending of UnregisteredRequester
    | FormerIdentity
    | SignInRequired
    /// The one answer to a sign-in that stated no accepted method, whoever signed in.
    | SecondFactorRequired

module RequesterState =
    let kind =
        function
        | RequesterState.Active _ -> RequesterKind.Active
        | RequesterState.NoRoles _ -> RequesterKind.NoRoles
        | RequesterState.Disabled _ -> RequesterKind.Disabled
        | RequesterState.NotRegistered _ -> RequesterKind.NotRegistered
        | RequesterState.AccessPending _ -> RequesterKind.AccessPending
        | RequesterState.FormerIdentity -> RequesterKind.FormerIdentity
        | RequesterState.SignInRequired -> RequesterKind.SignInRequired
        | RequesterState.SecondFactorRequired -> RequesterKind.SecondFactorRequired

    let activeScope =
        function
        | RequesterState.Active context -> Some context
        | _ -> None

    let offersOwnSessionTermination =
        function
        | RequesterState.Active context ->
            OwnSessionScope.select (Some context.ActorId) true |> Option.isSome
        | RequesterState.NoRoles context ->
            OwnSessionScope.select (Some context.Self.ActorId) true |> Option.isSome
        | RequesterState.Disabled _
        | RequesterState.SignInRequired
        | RequesterState.SecondFactorRequired -> false
        | RequesterState.NotRegistered _
        | RequesterState.AccessPending _
        | RequesterState.FormerIdentity -> OwnSessionScope.select None false |> Option.isSome

type ContextReply =
    {
        Requester: RequesterState
        TerminationScope: SessionTerminationScope option
        SignInRetryAt: System.DateTimeOffset option
    }

type AccessRequest =
    {
        Principal: PrincipalKey
        FirstSeen: DateTimeOffset
        LastSeen: DateTimeOffset
        Claims: RequesterClaims
    }

module AccessRequest =
    let private retention = System.TimeSpan.FromDays 30.

    /// The access-request inbox keeps at most this many most recently seen requests.
    [<Literal>]
    let MaximumRetained = 1000

    let cutoff (observed: System.DateTimeOffset) = observed.ToUniversalTime() - retention

    let expiresAt (lastSeen: System.DateTimeOffset) = lastSeen.ToUniversalTime() + retention

type AccessRequestPage =
    {
        Basis: WorkDateBasis
        Items: AccessRequest list
        NextCursor: string option
        /// The list changed, as `ListTraversal` defines it. Always false on a first page.
        ListChanged: bool
    }
