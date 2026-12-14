namespace ClaimGrind.Domain

open System

/// Identity is the exact configured issuer plus its immutable subject or client ID.
/// Email, display name, groups and a database login are deliberately absent.
[<StructuralEquality; StructuralComparison>]
type PrincipalKey =
    private
    | HumanPrincipal of issuer: string * subject: string
    | ServicePrincipal of issuer: string * clientId: string

[<RequireQualifiedAccess>]
type IssuerProblem =
    | Required
    | TooLong
    | InvalidCharacters
    | AbsoluteHttpsRequired
    | UserInformationQueryOrFragment
    | OriginSlashRequired
    | NonCanonical

module PrincipalKey =
    [<Literal>]
    let MaximumIssuerCharacters = 2048

    [<Literal>]
    let MaximumSignInIdCharacters = 255

    let issuerScheme = Uri.UriSchemeHttps

    let issuerProblem (value: string) =
        if String.IsNullOrWhiteSpace value then
            Some IssuerProblem.Required
        elif value.Length > MaximumIssuerCharacters then
            Some IssuerProblem.TooLong
        elif not (UnicodeText.isPersisted value) then
            Some IssuerProblem.InvalidCharacters
        else
            match Uri.TryCreate(value, UriKind.Absolute) with
            | true, NonNull uri when uri.Scheme = issuerScheme ->
                if uri.UserInfo <> "" || uri.Query <> "" || uri.Fragment <> "" then
                    Some IssuerProblem.UserInformationQueryOrFragment
                elif String.Equals(uri.AbsoluteUri, value, StringComparison.Ordinal) then
                    None
                elif
                    uri.AbsolutePath = "/"
                    && String.Equals(uri.AbsoluteUri, value + "/", StringComparison.Ordinal)
                then
                    Some IssuerProblem.OriginSlashRequired
                else
                    Some IssuerProblem.NonCanonical
            | _ -> Some IssuerProblem.AbsoluteHttpsRequired

    let isIssuer value = issuerProblem value |> Option.isNone

    let private identifier (value: string) =
        not (String.IsNullOrEmpty value)
        && value.Length <= MaximumSignInIdCharacters
        && value[0] <> ' '
        && value[value.Length - 1] <> ' '
        && Seq.forall (fun character -> character >= ' ' && character <= '~') value

    let ofKind kind issuerValue subject =
        let issue target value =
            Refusal.invalidInput (
                target,
                if String.IsNullOrWhiteSpace value then
                    Violation.TextRequired
                else
                    Violation.PrincipalFormat
            )

        let validIssuer =
            if isIssuer issuerValue then
                Ok()
            else
                Error(issue InputTarget.PrincipalIssuer issuerValue)

        let validSubject =
            if identifier subject then
                Ok()
            else
                Error(issue InputTarget.PrincipalSubject subject)

        Admission.map2
            (fun () () ->
                match kind with
                | PrincipalKind.Human -> HumanPrincipal(issuerValue, subject)
                | PrincipalKind.Service -> ServicePrincipal(issuerValue, subject))
            validIssuer
            validSubject

    let human issuerValue subject =
        ofKind PrincipalKind.Human issuerValue subject

    let service issuerValue clientId =
        ofKind PrincipalKind.Service issuerValue clientId

    /// Admitted identity parts; each boundary owns its token spellings.
    let parts =
        function
        | HumanPrincipal(issuerValue, subject) -> PrincipalKind.Human, issuerValue, subject
        | ServicePrincipal(issuerValue, clientId) -> PrincipalKind.Service, issuerValue, clientId

    let toInput principal : PrincipalInput =
        let kind, issuer, subject = parts principal

        {
            Kind = kind
            Issuer = issuer
            Subject = subject
        }

    let isHuman =
        function
        | HumanPrincipal _ -> true
        | ServicePrincipal _ -> false

    /// A fixed-size index key preserves exact principal identity under a case-insensitive index.
    let naturalKey principal =
        let kind, issuer, subject = parts principal

        let frame (value: string) =
            let bytes = Text.Encoding.UTF8.GetBytes value
            let length = Array.zeroCreate<byte> 4
            Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length.AsSpan(), bytes.Length)
            Array.append length bytes

        [ Vocabulary.token PrincipalKind.vocabulary kind; issuer; subject ]
        |> List.map frame
        |> Array.concat
        |> Security.Cryptography.SHA256.HashData
        |> Convert.ToHexStringLower


/// Stable evidence of the last admission, enablement change or identity replacement.
type CredentialBoundary =
    {
        CredentialGeneration: Sequence
        CredentialCutoff: DateTimeOffset
    }

[<RequireQualifiedAccess>]
type ScopeKind =
    | Installation
    | Case

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ScopeKind =
    let vocabulary =
        Vocabulary.ofUnion<ScopeKind> "scope" TokenCasing.ScreamingSnake None

    let all = Vocabulary.all vocabulary
    let token = Vocabulary.token vocabulary

[<RequireQualifiedAccess>]
type Scope =
    | Installation
    | Case of CaseId

type ActorGrant = Grant<Scope>

type Actor =
    {
        ActorId: ActorId
        Principal: PrincipalKey
        Enabled: bool
        Profile: ActorProfile option
    }

module Actor =
    let reference availability (actor: Actor) =
        let kind, _, _ = PrincipalKey.parts actor.Principal
        ActorRef.create actor.ActorId kind availability actor.Profile

    let currentReference (actor: Actor) =
        reference
            (if actor.Enabled then
                 ActorAvailability.Available
             else
                 ActorAvailability.Disabled)
            actor

type ActorAccess =
    {
        Actor: Actor
        Grants: ActorGrant list
    }

    member this.ActorId = this.Actor.ActorId
    member this.Principal = this.Actor.Principal
    member this.Enabled = this.Actor.Enabled

/// Only roles that can influence this decision are loaded. Operation identity may add a second case.
type AccessView =
    {
        Actor: Actor option
        Installation: Role list
        Cases: Map<CaseId, Role list>
        HasScopedCases: bool
        HasAssignedRoles: bool
        RequesterStatus: RequesterKind option
    }

module AccessView =
    let empty =
        {
            Actor = None
            Installation = []
            Cases = Map.empty
            HasScopedCases = false
            HasAssignedRoles = false
            RequesterStatus = None
        }

    let ofActor (actor: ActorAccess option) =
        match actor with
        | None -> empty
        | Some actor ->
            let installation =
                actor.Grants
                |> List.choose (fun grant ->
                    if grant.Scope = Scope.Installation then
                        Some grant.Role
                    else
                        None)

            let cases =
                actor.Grants
                |> List.choose (fun grant ->
                    match grant.Scope with
                    | Scope.Case id -> Some(id, grant.Role)
                    | _ -> None)
                |> List.groupBy fst
                |> List.map (fun (id, grants) -> id, grants |> List.map snd)
                |> Map.ofList

            {
                Actor = Some actor.Actor
                Installation = installation
                Cases = cases
                HasScopedCases = false
                HasAssignedRoles = not actor.Grants.IsEmpty
                RequesterStatus = None
            }

    let requesterKind view =
        match view.RequesterStatus, view.Actor with
        | Some status, _ -> status
        | None, None -> RequesterKind.NotRegistered
        | None, Some actor when not actor.Enabled -> RequesterKind.Disabled
        | None, Some _ when not view.HasAssignedRoles -> RequesterKind.NoRoles
        | None, Some _ -> RequesterKind.Active

    let inactiveRefusal view =
        match requesterKind view with
        | RequesterKind.Active -> None
        | status -> Some(Refusal.Access(AccessRefusal.RequesterNotActive status))

[<RequireQualifiedAccess>]
type CaseVisibility =
    | Every
    | Scoped

/// Assignment state describes registration/enabling and assigned roles, never effective authorization.
[<RequireQualifiedAccess>]
type AccountState =
    | Active
    | NoRoles
    | Disabled

module AccountState =
    let vocabulary =
        Vocabulary.ofUnion<AccountState> "accountState" TokenCasing.ScreamingSnake None

    let classify enabled hasAssignedRoles =
        if not enabled then AccountState.Disabled
        elif hasAssignedRoles then AccountState.Active
        else AccountState.NoRoles

/// Bounded directory facts retain recognized assignments, including those currently ineligible.
type ActorRoleSummary =
    {
        Role: Role
        Installation: bool
        CaseCount: int64
    }

module ActorRoleSummary =
    let ordered values =
        values |> List.sortBy (fun value -> Role.all |> List.findIndex ((=) value.Role))

    let valid (values: ActorRoleSummary list) =
        values.Length <= Role.all.Length
        && (values |> List.map _.Role |> List.distinct |> List.length) = values.Length
        && (values
            |> List.forall (fun value ->
                value.CaseCount >= 0L
                && value.CaseCount <= SafeInteger.Maximum
                && (value.Installation || value.CaseCount > 0L)))
