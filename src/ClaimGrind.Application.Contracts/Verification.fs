namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain


open System

[<RequireQualifiedAccess>]
type VerificationFinding =
    | Link
    | OperationEffectGroup
    | EntryHash
    | Signature
    | Commitment
    | MissingRoot
    | PayloadFormat
    | RevisionSequence
    | HistoryStart
    | StateSequence
    | ErasureIncomplete
    | PayloadWithoutErasure
    | PeopleFold
    | ActorNotEnabled
    | HumanRequired
    | OwnerRequired
    | CaseProjection
    | CasePaymentsProjection
    | CaseStatusProjection
    | CaseProgressProjection
    | CaseChangedAtProjection
    | CaseSearchProjection
    | AttachmentPayloads
    | AttachmentReferences
    | CaseAttachmentsProjection
    | CaseNotesProjection
    | CasePartiesProjection
    | CaseWorkProjection
    | CaseReceivedOnProjection
    | CaseClaimedAmountProjection
    | CaseClaimedCurrencyProjection
    | CasePayableAmountProjection
    | CasePaymentReviewProjection
    | CaseOutcomeProjection
    | CasePaymentTotalsProjection
    | CasePayableCurrencyProjection
    | PeopleProjection
    | PeopleProfileProjection
    | Head
    | CheckpointInstallation
    | CheckpointPredatesBootstrap
    | Bootstrap
    | ExpiryFrontier
    | ExpectedPosition
    /// The disclosure trail's chain, signatures or retention boundary do not hold.
    | DisclosureTrail
    /// The disclosure trail no longer holds the position the recovery witness anchored.
    | DisclosureAnchor
    /// The register is behind, or no longer holds, the ledger position the recovery witness
    /// anchored, as after a volume or snapshot rollback or rewritten history.
    | LedgerAnchor
    /// A ledger entry records a database login other than the one its kind of authority appends
    /// through: the runtime login for application operations, administration for operator ones.
    | LedgerAttribution

[<RequireQualifiedAccess>]
type AttachmentEvidenceIssue =
    | Missing
    | Extra
    | Mismatched
    | Unreadable

module AttachmentEvidenceIssue =
    let vocabulary =
        Vocabulary.ofUnion<AttachmentEvidenceIssue> "issue" TokenCasing.ScreamingSnake None

type AttachmentEvidence =
    {
        Issue: AttachmentEvidenceIssue
        CaseId: CaseId option
        AttachmentId: AttachmentId option
        EffectIndex: int option
    }

type VerificationDivergence =
    {
        Sequence: Sequence option
        Finding: VerificationFinding
        Attachment: AttachmentEvidence option
    }

[<RequireQualifiedAccess>]
type VerificationResult =
    | Verified of LedgerPosition
    | Diverged of VerificationDivergence

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module VerificationFinding =
    let vocabulary =
        Vocabulary.ofUnion<VerificationFinding> "finding" TokenCasing.ScreamingSnake None

    let all = Vocabulary.entries vocabulary
    let token = Vocabulary.token vocabulary

/// Continuous verification: a bounded check that authority-bearing projections equal their
/// folded history, and the full verification of the register.
[<RequireQualifiedAccess>]
type AuditCheck =
    | Authority
    | Full

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module AuditCheck =
    let vocabulary =
        Vocabulary.ofUnion<AuditCheck> "check" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

/// What a completed full verification covered: the ledger head it verified, and its outcome.
type FullAudit =
    {
        ObservedAt: DateTimeOffset
        Head: LedgerPosition
        /// The finding when the run diverged; None when it passed.
        Diverged: VerificationFinding option
    }

/// The last full verification storage records as completed. A record is trusted for scheduling
/// only if its signature verifies under the installation's key and its head is in the ledger.
[<RequireQualifiedAccess>]
type FullAuditRecord =
    | Missing
    | Completed of FullAudit
    | Unverified
    /// The recorded head is not an entry of the current ledger, as after a rollback.
    | BeyondLedger

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module FullAuditRecord =
    /// When the next full verification is due. Without a trusted record, or with one from the
    /// future, it is due now; otherwise one interval after the recorded observation.
    let due (interval: TimeSpan) (now: DateTimeOffset) record =
        match record with
        | FullAuditRecord.Completed audit when audit.ObservedAt <= now ->
            audit.ObservedAt + interval
        | FullAuditRecord.Completed _
        | FullAuditRecord.Missing
        | FullAuditRecord.Unverified
        | FullAuditRecord.BeyondLedger -> now

/// A divergence is recorded and pauses the register until an operator resumes it.
[<RequireQualifiedAccess>]
type AuditOutcome =
    | Passed
    | Diverged of VerificationDivergence * maintenanceGeneration: int64

type ProjectionRebuildReport =
    {
        Position: LedgerPosition
        PreviousDivergence: VerificationDivergence option
    }

/// Owner restore admission preserves a trusted prefix and confirms operational expiry atomically.
type RestoreAdmissionReport =
    {
        Checkpoint: InstallationCheckpoint
        InvalidatedSessions: int64
    }

type AttachmentRepairReport =
    {
        CaseId: CaseId
        BlobId: AttachmentId
        AcceptedAt: EffectPosition
    }
