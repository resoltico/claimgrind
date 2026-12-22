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

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module SecurityEvent =
    let vocabulary =
        Vocabulary.ofUnion<SecurityEvent> "securityEvent" TokenCasing.ScreamingSnake None

    let all = Vocabulary.entries vocabulary
    let token = Vocabulary.token vocabulary
