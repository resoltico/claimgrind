namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain

/// Why the writer is not ready to serve requests, or a dependency it observes does not answer.
/// Each has a stable token for health answers and logs.
[<RequireQualifiedAccess>]
type ReadinessReason =
    /// The process is stopping and admits no new request.
    | Stopping
    /// The primary did not answer, or holds another installation or key generation.
    | RegisterUnavailable
    /// An owner paused the register for maintenance; writes are refused until it resumes.
    | RegisterPaused
    /// Verification recorded a divergence and paused the register until an owner investigates.
    | RegisterDiverged
    /// The recovery witness did not answer.
    | WitnessUnavailable
    /// The recovery witness answered but does not hold this primary as its active one.
    | WitnessInactive
    /// The identity provider's issuer metadata could not be fetched; sign-in fails until it can.
    | IdentityUnavailable

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ReadinessReason =
    let vocabulary =
        Vocabulary.ofUnion<ReadinessReason> "readiness" TokenCasing.ScreamingSnake None

    let all = Vocabulary.entries vocabulary
    let token = Vocabulary.token vocabulary
