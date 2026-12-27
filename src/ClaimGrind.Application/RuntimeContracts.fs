namespace ClaimGrind.Application

open System
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

/// Immutable installation configuration read by installation checks.
type Installation =
    {
        InstallationId: Guid
        BusinessTimeZone: string
    }


type HousekeepingReport =
    {
        ObservedAt: DateTimeOffset
        SessionsDeleted: int64
        AccessRequestsDeleted: int64
    }


[<RequireQualifiedAccess>]
type StorageDependency =
    | Register
    | Sessions
    | Witness

/// A bounded diagnostic value. It deliberately has no exception, message, SQL or user-data field.
[<RequireQualifiedAccess>]
type FailurePhase =
    | Open
    | Read
    | Head
    | Append
    | Projection
    | Commit
    | Session
    | Housekeeping
    /// A wait for one of the recovery witness's call permits.
    | Admission
    /// A recovery-witness call on an open connection.
    | Call
    | Cleanup

[<RequireQualifiedAccess>]
type FailureClass =
    | Cancelled
    | Timeout
    | Provider
    | InputOutput
    | Installation
    | Internal

[<NoEquality; NoComparison>]
type FailureDiagnostic =
    {
        Correlation: Guid
        RequestCorrelation: Guid option
        Dependency: StorageDependency
        Phase: FailurePhase
        /// Time spent in the phase when it failed; none when no attempt was being timed.
        Elapsed: TimeSpan option
        Classification: FailureClass
        Methods: string array
    }

/// What an approval came with: a change, or a read under the ID its client chose for the approval.
[<RequireQualifiedAccess>]
type ApprovedRequest =
    | Change of operationId: Guid * command: ClaimGrind.Domain.TaskId
    | Read of approvalId: Guid option * query: QueryTaskId

/// One security event and how many occurrences one operation observed, with the request that
/// observed it when there was one.
type SecurityObservation =
    {
        Event: SecurityEvent
        Count: int
        RequestCorrelation: Guid option
        /// What the event is about, for the events that name it; empty otherwise.
        Details: SecurityEventDetail list
    }

and [<RequireQualifiedAccess>] SecurityEventDetail =
    | AcceptedGap of AcceptedHistoryGap
    | AnchorCorrection of AnchorCorrection
    /// How long the recovery witness was unavailable, and how many replies were refused or sent
    /// unanchored for want of it.
    | WitnessOutage of duration: TimeSpan * refused: int64
    /// Why trust in the identity provider was lost.
    | IdentityTrust of IdentityTrustCause
    /// The person whose stored authority differs from accepted history.
    | Person of actorId: Guid
    /// The request an approval came with, its requester, and why the approval was refused if it was.
    | Approval of request: ApprovedRequest * actorId: Guid * problem: ApprovalProblem option
    /// How many sessions one sign-out at the provider ended, and the accounts they had.
    | EndedByProvider of sessions: int * actorIds: Guid list
    | SignOutRefused of SignOutProblem


/// A read snapshot, not a history verification or an all-process drain assertion.
type InstallationStatus =
    {
        InstallationId: Guid
        Baseline: string
        BaselineSha256: string
        BusinessTimeZone: string
        ObservedAt: DateTimeOffset
        Position: LedgerPosition
        Maintenance: RegisterMaintenance
        RecoveryPublicationGeneration: int64
        InstallationFormat: int
        InitialOwner: ActorRef option
        Actors: int64
        Cases: int64
        WorkRecords: int64
        Reminders: int64
        Sessions: int64
        ExpiredSessions: int64
    }


[<RequireQualifiedAccess>]
type SessionEndReason =
    | Logout
    | Expired
    | Invalid
    /// The session was opened under another list of accepted sign-in methods, or before there was one.
    | AcceptedMethodsChanged
    /// The person signed in once more than the number of sessions one person may have.
    | PersonLimit
    /// The identity provider said that the person signed out there.
    | ProviderSignOut

/// Committed operational changes are returned to the host that owns session telemetry.
type SessionChanges<'value> =
    {
        Value: 'value
        Ended: SessionEndReason list
    }

module internal SessionChanges =
    let unchanged value = { Value = value; Ended = [] }

type HumanAuthentication =
    {
        IssuedAt: DateTimeOffset
        AuthenticatedAt: DateTimeOffset
    }

/// A person's validated sign-in, and whether it stated a method the installation accepts.
[<RequireQualifiedAccess>]
type PersonSignIn =
    | Proven of HumanAuthentication
    | Unproven of HumanAuthentication

module PersonSignIn =
    let authentication =
        function
        | PersonSignIn.Proven value
        | PersonSignIn.Unproven value -> value

[<RequireQualifiedAccess>]
type BrowserCredential =
    | StatusOnly
    | Protected of
        installation: Guid *
        recoveryGeneration: Guid *
        actor: ActorId *
        generation: Sequence

/// What a browser session was opened with. An unproven sign-in is no credential, so no
/// application service can be made from it.
[<RequireQualifiedAccess>]
type BrowserAdmission =
    | Proven of BrowserCredential
    | Unproven

/// The transport supplies these facts only after validating its own credential.
[<RequireQualifiedAccess>]
type VerifiedCredential =
    | Browser of BrowserCredential
    | HumanBearer of HumanAuthentication
    | MachineBearer of issuedAt: DateTimeOffset

/// How long one sign-in is honoured, counted from the authentication time the credential states, in a
/// browser and for a bearer token alike. Refreshing alone does not move that time. A new sign-in in
/// the same provider session does, for the older tokens of that session too, so the provider's
/// session maximum is the outer limit for a refresh token.
module SignInLifetime =
    let maximum = TimeSpan.FromHours 8.

module internal CredentialFreshness =
    // Issuers are admitted only with synchronized clocks and this maximum possible lead.
    let maximumLead = TimeSpan.FromSeconds 2.

    let after (observed: DateTimeOffset) (cutoff: DateTimeOffset) (issued: DateTimeOffset) =
        cutoff <= observed
        && issued - cutoff > maximumLead
        && issued - observed <= maximumLead

    let human observed cutoff (proof: HumanAuthentication) =
        proof.AuthenticatedAt <= proof.IssuedAt
        && after observed cutoff proof.IssuedAt
        && after observed cutoff proof.AuthenticatedAt
        && observed - proof.AuthenticatedAt < SignInLifetime.maximum

    /// Issuers may lead or lag by the allowance and use whole-second authentication claims.
    let retryAt (observed: DateTimeOffset) (cutoff: DateTimeOffset) =
        let seconds =
            cutoff.ToUnixTimeSeconds() + int64 (maximumLead.TotalSeconds * 2.) + 1L

        if cutoff > observed || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds() then
            None
        else
            let retry = DateTimeOffset.FromUnixTimeSeconds seconds
            if observed < retry then Some retry else None

module HumanAuthentication =
    /// Whether the person authenticated during a sign-in that began at `started`, not before it.
    /// Issuers may lag by the allowance and state whole seconds, so the start is floored too.
    let during (started: DateTimeOffset) (proof: HumanAuthentication) =
        proof.AuthenticatedAt.ToUnixTimeSeconds()
        >= started.ToUnixTimeSeconds() - int64 CredentialFreshness.maximumLead.TotalSeconds

/// A sign-in at the identity provider that approves one request. The transport supplies it only after
/// checking the provider's signature, the client it was issued to and the methods it states.
type VerifiedApproval =
    {
        Person: ClaimGrind.Domain.PrincipalKey
        Fingerprint: string
        SignIn: HumanAuthentication
    }

/// What came with a request in place of an approval, or as one.
[<RequireQualifiedAccess>]
type PresentedApproval =
    | Missing
    | Unusable of ApprovalProblem
    | Verified of VerifiedApproval

/// What came with a read in place of an approval of its own, and where a proof for the next page goes.
[<NoEquality; NoComparison>]
type PresentedReadApproval =
    {
        /// The ID that the client chose for the approval, which the approval covers.
        Id: Guid option
        Proof: string option
        Proved: string -> unit
    }

module PresentedReadApproval =
    let missing =
        {
            Id = None
            Proof = None
            Proved = ignore
        }

module Approvals =
    /// How long after the sign-in an approval may be used.
    let lifetime = TimeSpan.FromMinutes 5.

    let internal problem person observed fingerprint (approval: VerifiedApproval) =
        let authenticated = approval.SignIn.AuthenticatedAt

        if approval.Person <> person then
            Some ApprovalProblem.OtherPerson
        elif not (ApprovalFingerprint.matches approval.Fingerprint fingerprint) then
            Some ApprovalProblem.OtherRequest
        elif
            authenticated > approval.SignIn.IssuedAt
            || authenticated - observed > CredentialFreshness.maximumLead
            || observed - authenticated > lifetime
        then
            Some ApprovalProblem.Expired
        else
            None

/// The stored facts a protected session ticket is sealed to. A ticket opens only under the row that
/// carries the same facts, so no writer can move a ticket to another cookie key, principal,
/// credential or deadline.
type SessionBinding =
    {
        /// Lowercase hexadecimal SHA-256 of the cookie's session key; the key itself is never stored.
        KeyDigest: string
        PrincipalKey: string
        Installation: Guid
        RecoveryGeneration: Guid
        CredentialActor: Guid option
        CredentialGeneration: int64 option
        /// The keyed tag of the provider's session the sign-in belongs to, if the provider named one.
        ProviderSession: string option
        AbsoluteExpiry: DateTimeOffset
        IdleSeconds: double
    }

module SessionBinding =
    /// Ordered, culture-invariant purposes for the ticket protector.
    let purposes binding =
        let optional format value =
            value |> Option.map format |> Option.defaultValue "-"

        [|
            binding.KeyDigest
            binding.PrincipalKey
            binding.Installation.ToString("D")
            binding.RecoveryGeneration.ToString("D")
            optional (fun (value: Guid) -> value.ToString("D")) binding.CredentialActor
            optional
                (fun (value: int64) -> value.ToString(Globalization.CultureInfo.InvariantCulture))
                binding.CredentialGeneration
            optional id binding.ProviderSession
            binding.AbsoluteExpiry
                .ToUnixTimeMilliseconds()
                .ToString(Globalization.CultureInfo.InvariantCulture)
            BitConverter
                .DoubleToInt64Bits(binding.IdleSeconds)
                .ToString(Globalization.CultureInfo.InvariantCulture)
        |]

/// A stored ticket and the row facts it must have been sealed to.
type StoredSessionTicket =
    {
        Binding: SessionBinding
        Payload: byte array
    }

/// A live session as a request found it.
type RetrievedSession =
    {
        Ticket: StoredSessionTicket
        End: SessionEnd
    }

/// A sign-in the provider answered, which completes the flow that the browser started.
type CompletedSignIn =
    {
        Flow: Guid
        Person: PersonSignIn
        /// The keyed tag of the provider's name for its session. Without one, only a message about the
        /// person can end the ClaimGrind session.
        ProviderSession: string option
    }

/// Whom the identity provider signed out, in a message that proved to be its own.
[<RequireQualifiedAccess>]
type ProviderSignOut =
    /// Everywhere: every session of the person, and every sign-in already under way.
    | Person of PrincipalKey
    /// From one of the provider's sessions, by its keyed tag, and the person if the message names one.
    | Session of tag: string * person: PrincipalKey option

/// Operational browser flows and tickets use locally committed ordering evidence.
type ISessionStore =
    abstract StartFlow: CancellationToken -> Task<Guid>

    abstract Create:
        PrincipalKey *
        CompletedSignIn option *
        (SessionBinding -> BrowserAdmission -> byte array) *
        DateTimeOffset option *
        TimeSpan *
        TimeSpan *
        CancellationToken ->
            Task<SessionChanges<string>>

    /// The time since the person last did something, if the request states it, moves the session's
    /// activity to that moment. Without it the session is read and its idle time goes on.
    abstract Retrieve:
        string * TimeSpan option * CancellationToken ->
            Task<SessionChanges<RetrievedSession option>>

    /// Replaces the ticket after checking the stored one; both are sealed to the row's binding.
    abstract Renew:
        string *
        PrincipalKey *
        (SessionBinding -> byte array) *
        (SessionBinding -> byte array -> bool) *
        CancellationToken ->
            Task<SessionChanges<unit>>

    abstract Remove: string * SessionEndReason * CancellationToken -> Task<SessionChanges<unit>>

    /// Ends the sessions a sign-out at the provider names, and answers with the accounts they had.
    abstract EndFromProvider: ProviderSignOut * CancellationToken -> Task<SessionChanges<Guid list>>

type InitialOwner =
    {
        Principal: PrincipalKey
        Profile: ActorProfileInput
        Roles: Role list
    }


type OwnerRecoveryInput =
    {
        Principal: PrincipalKey
        ActorId: ActorId option
        Name: string option
    }

[<RequireQualifiedAccess>]
type OwnerRecoveryResult =
    | Recovered of ActorId * OperationId
    | Unchanged of ActorId

/// Whose access to end: a person, or whoever has this sign-in identity now.
[<RequireQualifiedAccess>]
type AccessSelector =
    | Person of ActorId
    | SignInIdentity of PrincipalKey

type AccessEnded =
    {
        ActorId: ActorId
        OperationId: OperationId
    }

[<RequireQualifiedAccess>]
type AdministrationFailure =
    | Fault of OperatorFault
    | OutcomeUnknown
