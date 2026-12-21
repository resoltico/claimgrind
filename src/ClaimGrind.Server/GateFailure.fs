namespace ClaimGrind.Server

open ClaimGrind.Domain

/// Each case names one refusing check, so request diagnostics can tell causes apart even where
/// several share one wire refusal code (see `RouteSupport.gateFailure`).
[<RequireQualifiedAccess>]
type GateFailure =
    | HostMismatch
    | PeerRejected
    | NotHttps
    /// The path only names a route once decoded or normalized, or cannot be relayed as sent.
    | TargetRejected
    | OriginRejected
    | FetchMetadataRejected
    | BearerOriginPresent
    | UnsupportedMediaType
    | BodyTooLarge
    | SignInUnavailable
    | CredentialMissing
    | CredentialsMixed
    | BearerNotAccepted
    | SessionInvalid
    | BearerInvalid
    | IdentityProviderUnavailable
    | IdentityProviderUntrusted
    | AntiforgeryRejected
    | AdmissionRejected

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module GateFailure =
    let private vocabulary =
        Vocabulary.ofUnion<GateFailure> "gate" TokenCasing.ScreamingSnake None

    /// Request-log token for the refusing check. Diagnostics only, not a wire contract.
    let token = Vocabulary.token vocabulary
