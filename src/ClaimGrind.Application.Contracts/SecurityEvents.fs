namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain

/// Security-relevant observations the core reports for operators. Each has a stable token; the
/// adapters that log them choose their format and rate.
[<RequireQualifiedAccess>]
type SecurityEvent =
    /// Stored access requests that did not verify were omitted from a read.
    | AccessRequestUnverified
    /// The recovery witness lists a restore its owner accepted under a recorded gap. Reported at
    /// the writer's startup check and at each full verification while the witness keeps it.
    | HistoryGapAccepted
    /// The recovery witness lists a correction of its anchor by its owner. Reported where an
    /// accepted gap is.
    | AnchorCorrected
    /// The recovery witness stopped answering. Until it answers again, no protected request is
    /// served. Reported once per outage.
    | WitnessUnavailable
    /// The recovery witness answered again. Reported once per outage.
    | WitnessRecovered
    /// The writer admits a socket peer that runs as its own user, which can read every key it
    /// holds. Reported once at the writer's start.
    | PeerSharesWriterUser
    /// Issuer discovery or signing keys the writer had trusted were refused, for the cause its
    /// detail names. Reported once each time trust is lost; trust established again resets it.
    | IdentityTrustLost
    /// A person's stored authority (sign-in, enabled state, credential boundary or roles) differs
    /// from the person accepted history records; requests by that person are refused. Reported once
    /// per person while the writer runs.
    | PersonDiverged
    /// A person's sign-in stated no method the installation accepts and was refused before anyone
    /// was looked up, so the event names nobody. Counted once for each browser sign-in and for each
    /// request that carried such an access token.
    | SecondFactorMissing
    /// A change to access or identity, or a deletion, was recorded with the approval that its
    /// requester gave for it. Reported once for each, not for a repeated request.
    | ApprovalUsed
    /// Such a request came with an approval that does not fit it, for the cause its detail names, and
    /// recorded nothing. A request that came with none is not reported.
    | ApprovalRefused
    /// The identity provider said that a person signed out there, and that ended sessions here.
    /// Reported once for each message that ended any.
    | ProviderSignOut
    /// A message about a sign-out at the provider did not prove to be one, for the cause its detail
    /// names, and ended nothing.
    | ProviderSignOutRefused

/// Why a message that claims a sign-out at the identity provider was refused.
[<RequireQualifiedAccess>]
type SignOutProblem =
    /// It is not a form with one well-formed signed token.
    | Unreadable
    /// The token does not say that it is a logout token.
    | TypeRejected
    | AlgorithmRejected
    /// The provider publishes no key of the name the token gives.
    | KeyUnknown
    | SignatureInvalid
    | IssuerRejected
    /// It is not for the Web client, or not for it alone.
    | AudienceRejected
    /// It has expired, or was issued too long ago or in the future.
    | TimeRejected
    /// It does not state the sign-out event.
    | EventMissing
    /// It has a nonce, which only an ID token may have.
    | NoncePresent
    /// It has no identifier of its own.
    | IdentifierMissing
    /// It names neither a person nor a session, or one of them unusably.
    | NobodyNamed

/// Why an approval that came with a request was refused.
[<RequireQualifiedAccess>]
type ApprovalProblem =
    /// It is no approval that the identity provider signed for this installation.
    | Unverified
    /// The sign-in that gave it stated no method the installation accepts.
    | SecondFactorMissing
    | OtherPerson
    /// It was given for another request, or this one was altered since.
    | OtherRequest
    | Expired

/// Why the writer stopped trusting the identity provider's discovery or signing keys.
[<RequireQualifiedAccess>]
type IdentityTrustCause =
    /// Discovery answered 404: the configured issuer, such as its realm, no longer exists.
    | DiscoveryNotFound
    /// Discovery answered another client error.
    | DiscoveryRefused
    /// Discovery names an issuer other than the configured one.
    | IssuerChanged
    /// Discovery lacks or malforms a required endpoint or field.
    | MetadataInvalid
    /// The signing keys' location answered a client error.
    | KeysRefused
    /// The signing keys hold no usable signing key or cannot be read.
    | KeysInvalid
    /// The provider's TLS certificate or connection was refused.
    | TlsRefused

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module SecurityEvent =
    let vocabulary =
        Vocabulary.ofUnion<SecurityEvent> "securityEvent" TokenCasing.ScreamingSnake None

    let all = Vocabulary.entries vocabulary
    let token = Vocabulary.token vocabulary

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module IdentityTrustCause =
    let vocabulary =
        Vocabulary.ofUnion<IdentityTrustCause> "identityTrustCause" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ApprovalProblem =
    let vocabulary =
        Vocabulary.ofUnion<ApprovalProblem> "approvalProblem" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module SignOutProblem =
    let vocabulary =
        Vocabulary.ofUnion<SignOutProblem> "signOutProblem" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary
