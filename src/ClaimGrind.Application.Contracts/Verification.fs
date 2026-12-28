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
    /// anchored, as after a volume or snapshot rollback or rewritten history, or it pins another
    /// ledger key than the witness enrolled.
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

/// Why an operator accepted, at the recovery witness, a restore that lacks acknowledged history.
[<RequireQualifiedAccess>]
type RestoreGapReason =
    | WalUnavailable
    | DiscontinuousHistory

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module RestoreGapReason =
    let vocabulary =
        Vocabulary.ofUnion<RestoreGapReason> "gapReason" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary
    let tryParse = Vocabulary.tryParse vocabulary

/// A restore activated under a recorded gap: the ledger head the witness had anchored before it
/// and that the restore did not have to hold, and how many acknowledged disclosure positions past
/// the restored trail it waived.
type AcceptedHistoryGap =
    {
        Activation: Guid
        ActivatedAt: DateTimeOffset
        Reason: RestoreGapReason
        Waived: LedgerPosition option
        WaivedDisclosures: int64
    }

/// A correction recorded at the witness: the ledger anchor it replaced, the owner's reason, and
/// how many acknowledged disclosure positions past the trail position the owner kept it waived.
type AnchorCorrection =
    {
        Correction: int64
        CorrectedAt: DateTimeOffset
        Reason: string
        Waived: LedgerPosition
        WaivedDisclosures: int64
    }

/// The kinds of notice a passing verification reports, by stable token.
[<RequireQualifiedAccess>]
type VerificationNoticeKind =
    | HistoryGapAccepted
    | AnchorCorrected

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module VerificationNoticeKind =
    let vocabulary =
        Vocabulary.ofUnion<VerificationNoticeKind>
            "verificationNotice"
            TokenCasing.ScreamingSnake
            None

    let token = Vocabulary.token vocabulary

/// What a passing verification also reports. A notice does not fail verification; it keeps an
/// accepted loss of history visible on every run.
[<RequireQualifiedAccess>]
type VerificationNotice =
    | HistoryGapAccepted of AcceptedHistoryGap
    | AnchorCorrected of AnchorCorrection

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module VerificationNotice =
    let kind =
        function
        | VerificationNotice.HistoryGapAccepted _ -> VerificationNoticeKind.HistoryGapAccepted
        | VerificationNotice.AnchorCorrected _ -> VerificationNoticeKind.AnchorCorrected

/// Whether the recovery witness agrees with the register an owner verifies, beyond the anchored
/// ledger position that verification itself requires.
[<RequireQualifiedAccess>]
type WitnessAgreement =
    | Agrees
    /// The witness does not hold this database as its active primary, so it anchors none of its
    /// history.
    | Unanchored
    /// The witness recorded a flushed position beyond the one the primary reports.
    | WitnessDiverged
    /// The witness fences the restore the operator named, so it anchors no primary: the register
    /// was verified alone, and admission checks it against the fence.
    | RestoreFenced

/// The wire names of witness agreement outcomes.
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module WitnessAgreement =
    let vocabulary =
        Vocabulary.ofUnion<WitnessAgreement> "witness agreement" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

[<RequireQualifiedAccess>]
type VerificationResult =
    | Verified of LedgerPosition * VerificationNotice list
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

/// Which condition of the ledger anchor failed, so that an operator can tell a rolled-back primary
/// from a rewritten ledger. It is logged, never recorded or shown to a reader.
[<RequireQualifiedAccess>]
type LedgerAnchorBreach =
    /// The witness does not hold this installation.
    | NotEnrolled
    /// The register pins another ledger key than the witness.
    | OtherLedgerKey
    | EntryMissing
    | EntryDiffers
    /// The primary has flushed less than a position it acknowledged.
    | PrimaryBehind

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module LedgerAnchorBreach =
    let vocabulary =
        Vocabulary.ofUnion<LedgerAnchorBreach> "breach" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

/// A divergence is recorded and pauses the register until an operator resumes it.
[<RequireQualifiedAccess>]
type AuditOutcome =
    | Passed
    | Diverged of
        VerificationDivergence *
        breach: LedgerAnchorBreach option *
        maintenanceGeneration: int64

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
