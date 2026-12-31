namespace ClaimGrind.Server.Administration

open ClaimGrind.CommandLine

open System
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Application
open ClaimGrind.Application
open ClaimGrind.RecordFormat

[<RequireQualifiedAccess; NoComparison>]
type DatabaseSuccess =
    | Initialized of Guid
    | InitializationSkipped of Guid
    | OwnerRecovery of OwnerRecoveryResult
    | AccessEnded of AccessEnded
    | MasterKeyRotated of installationId: Guid
    | EncryptionGenerationRotated of generation: Guid
    | Rebuilt of ProjectionRebuildReport
    | ProjectionsCurrent of LedgerPosition
    | AttachmentRepaired of AttachmentRepairReport
    | RestoredInstallationAdmitted of RestoreAdmissionReport
    | Status of InstallationStatus
    | Maintenance of MaintenanceObservation
    | Verified of LedgerPosition * VerificationNotice list * elapsedMilliseconds: int64

[<RequireQualifiedAccess; NoComparison>]
type Reply =
    | Succeeded of DatabaseSuccess
    | OutcomeUnknown of OperationId option
    /// Only a verification measures its time.
    | Diverged of VerificationDivergence * elapsedMilliseconds: int64 option
    /// The register verified, but the recovery witness does not hold it as its active primary.
    | Unanchored of elapsedMilliseconds: int64
    /// The register verified alone: the witness fences the restore the operator named, so it
    /// was not compared. Plain `Verified` means the witness agreed.
    | RegisterVerified of LedgerPosition * VerificationNotice list * elapsedMilliseconds: int64
    /// The register verified, but the recovery witness recorded a position beyond the primary's.
    | WitnessDiverged of elapsedMilliseconds: int64
    | Usage of UsageFrame
    | Version of VersionFrame
    | Fault of OperatorFault * configuration: (string * string) option

/// Administrative successes share failures with other public outcomes; uncertainty remains distinct.
module Replies =
    open Codec

    // An administrative head may be genesis; accepted receipts still require a positive sequence.
    let private administrativePosition =
        (record (fun sequence hash ->
            {
                LedgerPosition.Sequence = sequence
                EntryHash = hash
            })
        : Fields<LedgerPosition, _>)
        |> field
            "sequence"
            _.Sequence
            (integer 0L SafeInteger.Maximum
             |> map (Sequence.create >> Option.get) Sequence.value)
        |> field
            "entryHash"
            _.EntryHash
            (ResponseScalars.digest
             |> map
                 (Convert.FromHexString >> EntryHash.ofBytes >> Option.get)
                 (EntryHash.toBytes >> Convert.ToHexStringLower))
        |> build

    let private attachmentIdentity =
        uuid |> map (AttachmentId.create >> Option.get) AttachmentId.value

    let private attachmentEffect =
        record (fun sequence index -> EffectPosition.create sequence index |> Option.get)
        |> field
            "sequence"
            EffectPosition.sequence
            (integer 1L SafeInteger.Maximum
             |> map (Sequence.create >> Option.get) Sequence.value)
        |> field "effectIndex" EffectPosition.index (integer 0L 49L |> map int int64)
        |> build

    let private attachmentEvidence =
        record (fun issue caseId attachmentId effectIndex ->
            {
                AttachmentEvidence.Issue = issue
                CaseId = caseId
                AttachmentId = attachmentId
                EffectIndex = effectIndex
            })
        |> field
            "issue"
            _.Issue
            (enumeration (Vocabulary.entries AttachmentEvidenceIssue.vocabulary))
        |> field "caseId" _.CaseId (nullable ResponseScalars.caseId)
        |> field "attachmentId" _.AttachmentId (nullable attachmentIdentity)
        |> field "effectIndex" _.EffectIndex (nullable (integer 0L 49L |> map int int64))
        |> build


    /// A restore accepted under a recorded gap, or an anchor correction: what each waived.
    let private verificationNotice =
        tagged
            "VerificationNotice"
            [
                variant
                    (VerificationNoticeKind.token VerificationNoticeKind.HistoryGapAccepted)
                    VerificationNotice.HistoryGapAccepted
                    (function
                    | VerificationNotice.HistoryGapAccepted gap -> Some gap
                    | _ -> None)
                    (record (fun activation activatedAt reason waived waivedDisclosures ->
                        {
                            Activation = activation
                            ActivatedAt = activatedAt
                            Reason = reason
                            Waived = waived
                            WaivedDisclosures = waivedDisclosures
                        })
                     |> field "activation" _.Activation uuid
                     |> field "activatedAt" _.ActivatedAt instant
                     |> field
                         "reason"
                         _.Reason
                         (enumeration (Vocabulary.entries RestoreGapReason.vocabulary))
                     |> field "waived" _.Waived (nullable administrativePosition)
                     |> field
                         "waivedDisclosures"
                         _.WaivedDisclosures
                         (integer 0L SafeInteger.Maximum))
                variant
                    (VerificationNoticeKind.token VerificationNoticeKind.AnchorCorrected)
                    VerificationNotice.AnchorCorrected
                    (function
                    | VerificationNotice.AnchorCorrected correction -> Some correction
                    | _ -> None)
                    (record (fun correction correctedAt reason waived waivedDisclosures ->
                        {
                            Correction = correction
                            CorrectedAt = correctedAt
                            Reason = reason
                            Waived = waived
                            WaivedDisclosures = waivedDisclosures
                        })
                     |> field "correction" _.Correction (integer 1L SafeInteger.Maximum)
                     |> field "correctedAt" _.CorrectedAt instant
                     |> field "reason" _.Reason (boundedText 1 500)
                     |> field "waived" _.Waived administrativePosition
                     |> field
                         "waivedDisclosures"
                         _.WaivedDisclosures
                         (integer 0L SafeInteger.Maximum))
            ]

    // Accepted gaps and corrections are permanent, so their number only grows.
    let private verificationNotices = list Int32.MaxValue verificationNotice

    let private divergenceCodec =
        (record (fun sequence finding attachment ->
            {
                VerificationDivergence.Sequence = sequence
                Finding = finding
                Attachment = attachment
            })
        : Fields<VerificationDivergence, _>)
        |> field
            "sequence"
            _.Sequence
            (nullable (
                integer 0L SafeInteger.Maximum
                |> map (Sequence.create >> Option.get) Sequence.value
            ))
        |> field "finding" _.Finding (enumeration VerificationFinding.all)
        |> field "attachment" _.Attachment (nullable attachmentEvidence)
        |> build

    let private rebuildFields =
        (record (fun position divergence ->
            {
                ProjectionRebuildReport.Position = position
                PreviousDivergence = divergence
            })
        : Fields<ProjectionRebuildReport, _>)
        |> field "position" _.Position administrativePosition
        |> field "previousDivergence" _.PreviousDivergence (nullable divergenceCodec)

    let private maintenanceFields: Fields<MaintenanceObservation, _> =
        record (fun state instant position changed ->
            {
                MaintenanceObservation.State = state
                ObservedAt = instant
                Position = position
                Changed = changed
            })
        |> field
            "maintenance"
            (fun (value: MaintenanceObservation) -> value.State)
            ResponseCodecs.registerMaintenance
        |> field "observedAt" _.ObservedAt instant
        |> field "position" _.Position administrativePosition
        |> field "changed" _.Changed boolean

    let private countCodec = integer 0L SafeInteger.Maximum

    let private initializationFields = record id |> field "installationId" id uuid

    let private statusFields: Fields<InstallationStatus, _> =
        record
            (fun
                installation
                baseline
                digest
                zone
                instant
                position
                maintenance
                publication
                installationFormat
                owner
                actors
                cases
                sessions
                expired
                work
                reminders ->
                {
                    InstallationStatus.InstallationId = installation
                    Baseline = baseline
                    BaselineSha256 = digest
                    BusinessTimeZone = zone
                    ObservedAt = instant
                    Position = position
                    Maintenance = maintenance
                    RecoveryPublicationGeneration = publication
                    InstallationFormat = installationFormat
                    InitialOwner = owner
                    Actors = actors
                    Cases = cases
                    Sessions = sessions
                    ExpiredSessions = expired
                    WorkRecords = work
                    Reminders = reminders
                })
        |> field "installationId" (fun (value: InstallationStatus) -> value.InstallationId) uuid
        |> field "baseline" _.Baseline (boundedText 1 64)
        |> field "baselineSha256" _.BaselineSha256 ResponseScalars.digest
        |> field "businessTimeZone" _.BusinessTimeZone (boundedText 1 128)
        |> field "observedAt" _.ObservedAt instant
        |> field "position" _.Position administrativePosition
        |> field "maintenance" _.Maintenance ResponseCodecs.registerMaintenance
        |> field "recoveryPublicationGeneration" _.RecoveryPublicationGeneration countCodec
        |> field "installationFormat" _.InstallationFormat (integer 1L 32767L |> map int int64)
        |> field "initialOwner" _.InitialOwner (nullable ResponseCodecs.actorRef)
        |> field "actors" _.Actors countCodec
        |> field "cases" _.Cases countCodec
        |> field "sessions" _.Sessions countCodec
        |> field "expiredSessions" _.ExpiredSessions countCodec
        |> field "workRecords" _.WorkRecords countCodec
        |> field "reminders" _.Reminders countCodec

    // This closed codec table pairs every success constructor with its inverse projection; it has no nested decisions.
    let private successVariants =
        [
            variant
                "MASTER_KEY_ROTATED"
                (DatabaseSuccess.MasterKeyRotated >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.MasterKeyRotated installation) ->
                    Some installation
                | _ -> None)
                (record id |> field "installationId" id uuid)

            variant
                "ENCRYPTION_GENERATION_ROTATED"
                (DatabaseSuccess.EncryptionGenerationRotated >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.EncryptionGenerationRotated generation) ->
                    Some generation
                | _ -> None)
                (record id |> field "generation" id uuid)

            variant
                "STATUS"
                (DatabaseSuccess.Status >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.Status value) -> Some value
                | _ -> None)
                statusFields
            variant
                "MAINTENANCE"
                (DatabaseSuccess.Maintenance >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.Maintenance value) -> Some value
                | _ -> None)
                maintenanceFields
            variant
                "PROJECTIONS_CURRENT"
                (DatabaseSuccess.ProjectionsCurrent >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.ProjectionsCurrent position) -> Some position
                | _ -> None)
                (record id |> field "position" id administrativePosition)
            variant
                "REBUILT"
                (DatabaseSuccess.Rebuilt >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.Rebuilt report) -> Some report
                | _ -> None)
                rebuildFields
            variant
                "ATTACHMENT_REPAIRED"
                (DatabaseSuccess.AttachmentRepaired >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.AttachmentRepaired value) -> Some value
                | _ -> None)
                ((record (fun caseId id position ->
                    {
                        AttachmentRepairReport.CaseId = caseId
                        BlobId = id
                        AcceptedAt = position
                    })
                 : Fields<AttachmentRepairReport, _>)
                 |> field "caseId" _.CaseId ResponseScalars.caseId
                 |> field "blobId" _.BlobId attachmentIdentity
                 |> field "acceptedAt" _.AcceptedAt attachmentEffect)
            variant
                "RESTORED_INSTALLATION_ADMITTED"
                (DatabaseSuccess.RestoredInstallationAdmitted >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.RestoredInstallationAdmitted report) ->
                    Some report
                | _ -> None)
                (record (fun checkpoint count ->
                    {
                        RestoreAdmissionReport.Checkpoint = checkpoint
                        InvalidatedSessions = count
                    })
                 |> field "checkpoint" _.Checkpoint CheckpointRecord.codec
                 |> field
                     "invalidatedSessions"
                     _.InvalidatedSessions
                     (integer 0L SafeInteger.Maximum))
            variant
                "INITIALIZED"
                (DatabaseSuccess.Initialized >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.Initialized id) -> Some id
                | _ -> None)
                initializationFields
            variant
                "INITIALIZATION_SKIPPED"
                (DatabaseSuccess.InitializationSkipped >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.InitializationSkipped id) -> Some id
                | _ -> None)
                initializationFields
            variant
                "OWNER_RECOVERED"
                (OwnerRecoveryResult.Recovered
                 >> DatabaseSuccess.OwnerRecovery
                 >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.OwnerRecovery(OwnerRecoveryResult.Recovered(actor,
                                                                                              operation))) ->
                    Some(actor, operation)
                | _ -> None)
                (record (fun actor operation -> actor, operation)
                 |> field "actorId" fst ResponseScalars.actorId
                 |> field "operationId" snd ResponseScalars.operationId)
            variant
                "ACCESS_ENDED"
                (DatabaseSuccess.AccessEnded >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.AccessEnded ended) -> Some ended
                | _ -> None)
                (record (fun actor operation ->
                    {
                        AccessEnded.ActorId = actor
                        OperationId = operation
                    })
                 |> field "actorId" _.ActorId ResponseScalars.actorId
                 |> field "operationId" _.OperationId ResponseScalars.operationId)
            variant
                "OWNER_UNCHANGED"
                (OwnerRecoveryResult.Unchanged
                 >> DatabaseSuccess.OwnerRecovery
                 >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.OwnerRecovery(OwnerRecoveryResult.Unchanged actor)) ->
                    Some actor
                | _ -> None)
                (record id |> field "actorId" id ResponseScalars.actorId)
            variant
                "VERIFIED"
                (DatabaseSuccess.Verified >> Reply.Succeeded)
                (function
                | Reply.Succeeded(DatabaseSuccess.Verified(position, notices, elapsed)) ->
                    Some(position, notices, elapsed)
                | _ -> None)
                (record (fun position notices elapsed -> position, notices, elapsed)
                 |> field "position" (fun (position, _, _) -> position) administrativePosition
                 |> field "notices" (fun (_, notices, _) -> notices) verificationNotices
                 |> field
                     "elapsedMilliseconds"
                     (fun (_, _, elapsed) -> elapsed)
                     (integer 0L SafeInteger.Maximum))
        ]

    let private operationVariants =
        [
            variant
                "OPERATOR_FAULT"
                Reply.Fault
                (function
                | Reply.Fault(fault, configuration) -> Some(fault, configuration)
                | _ -> None)
                (record (fun fault configuration -> fault, configuration)
                 |> field "fault" fst (enumeration OperatorFault.all)
                 |> optionalField
                     "configuration"
                     snd
                     (record (fun setting guidance -> setting, guidance)
                      |> field "setting" fst text
                      |> field "guidance" snd text
                      |> build))
            variant
                "OUTCOME_UNKNOWN"
                Reply.OutcomeUnknown
                (function
                | Reply.OutcomeUnknown operation -> Some operation
                | _ -> None)
                (record id |> optionalField "operationId" id ResponseScalars.operationId)
            variant
                "DIVERGED"
                Reply.Diverged
                (function
                | Reply.Diverged(finding, elapsed) -> Some(finding, elapsed)
                | _ -> None)
                ((record (fun sequence finding attachment elapsed ->
                    {
                        VerificationDivergence.Sequence = sequence
                        Finding = finding
                        Attachment = attachment
                    },
                    elapsed)
                 : Fields<VerificationDivergence * int64 option, _>)
                 |> field
                     "sequence"
                     (fst >> _.Sequence)
                     (nullable (
                         integer 0L SafeInteger.Maximum
                         |> map (Sequence.create >> Option.get) Sequence.value
                     ))
                 |> field "finding" (fst >> _.Finding) (enumeration VerificationFinding.all)
                 |> field "attachment" (fst >> _.Attachment) (nullable attachmentEvidence)
                 |> optionalField "elapsedMilliseconds" snd (integer 0L SafeInteger.Maximum))
        ]

    let private witnessVariants =
        [
            variant
                "REGISTER_VERIFIED"
                Reply.RegisterVerified
                (function
                | Reply.RegisterVerified(position, notices, elapsed) ->
                    Some(position, notices, elapsed)
                | _ -> None)
                (record (fun position notices (_: WitnessAgreement) elapsed ->
                    position, notices, elapsed)
                 |> field "position" (fun (position, _, _) -> position) administrativePosition
                 |> field "notices" (fun (_, notices, _) -> notices) verificationNotices
                 |> field
                     "witness"
                     (fun _ -> WitnessAgreement.RestoreFenced)
                     (enumeration (
                         Vocabulary.entries WitnessAgreement.vocabulary
                         |> List.filter (fun (agreement, _) ->
                             agreement = WitnessAgreement.RestoreFenced)
                     ))
                 |> field
                     "elapsedMilliseconds"
                     (fun (_, _, elapsed) -> elapsed)
                     (integer 0L SafeInteger.Maximum))
            variant
                "UNANCHORED"
                Reply.Unanchored
                (function
                | Reply.Unanchored elapsed -> Some elapsed
                | _ -> None)
                (record id |> field "elapsedMilliseconds" id (integer 0L SafeInteger.Maximum))
            variant
                "WITNESS_DIVERGED"
                Reply.WitnessDiverged
                (function
                | Reply.WitnessDiverged elapsed -> Some elapsed
                | _ -> None)
                (record id |> field "elapsedMilliseconds" id (integer 0L SafeInteger.Maximum))
        ]

    let private discoveryVariants =
        [
            variant
                "USAGE_ERROR"
                Reply.Usage
                (function
                | Reply.Usage usage -> Some usage
                | _ -> None)
                UsageFrame.fields
            variant
                "VERSION"
                Reply.Version
                (function
                | Reply.Version version -> Some version
                | _ -> None)
                VersionFrame.fields
        ]

    let codec =
        tagged
            "DatabaseReply"
            (successVariants @ operationVariants @ witnessVariants @ discoveryVariants)

    let private faultExitCode =
        function
        | OperatorFault.InvocationInvalid -> ExitCode.Usage
        | OperatorFault.Cancelled -> ExitCode.Cancelled
        | OperatorFault.Unavailable
        | OperatorFault.IntegrityFailure
        | OperatorFault.InternalFailure -> ExitCode.Failed
        | OperatorFault.ConnectionFileRequired
        | OperatorFault.ConnectionFileRefused
        | OperatorFault.ConnectionFileInvalid
        | OperatorFault.DataKeyFileRequired
        | OperatorFault.DataKeyFileInvalid
        | OperatorFault.DataKeyInvalid
        | OperatorFault.EncryptionBudgetExhausted
        | OperatorFault.LedgerKeyFileRequired
        | OperatorFault.LedgerKeyFileInvalid
        | OperatorFault.LedgerKeyMismatch
        | OperatorFault.ConnectionInvalid
        | OperatorFault.ConnectionRejected
        | OperatorFault.UnsafeTransport
        | OperatorFault.PermissionDenied
        | OperatorFault.TimeZoneInvalid
        | OperatorFault.InitialOwnerInvalid
        | OperatorFault.OwnerIssuerRequired
        | OperatorFault.OwnerIssuerTooLong
        | OperatorFault.OwnerIssuerInvalidCharacters
        | OperatorFault.OwnerIssuerAbsoluteHttpsRequired
        | OperatorFault.OwnerIssuerUserInformationQueryOrFragment
        | OperatorFault.OwnerIssuerOriginSlashRequired
        | OperatorFault.OwnerIssuerNonCanonical
        | OperatorFault.OwnerSignInIdInvalid
        | OperatorFault.OwnerRecoveryRefused
        | OperatorFault.OwnerRecoveryNameRequired
        | OperatorFault.OwnerRecoveryIdentityReserved
        | OperatorFault.PersonNotFound
        | OperatorFault.AccessEndRefused
        | OperatorFault.AlreadyInitialized
        | OperatorFault.UnsupportedServer
        | OperatorFault.UnsupportedDatabase
        | OperatorFault.SchemaMismatch
        | OperatorFault.FormatMismatch
        | OperatorFault.WitnessMismatch
        | OperatorFault.InstallationInvalid
        | OperatorFault.HeadMismatch
        | OperatorFault.MaintenanceRequired
        | OperatorFault.MaintenanceConflict
        | OperatorFault.StaleRecoveryPreparation
        | OperatorFault.AttachmentFileRefused
        | OperatorFault.AttachmentRepairRefused
        | OperatorFault.CheckpointFileRefused
        | OperatorFault.CheckpointInvalid -> ExitCode.Rejected

    let exitCode =
        function
        | Reply.Succeeded _
        | Reply.RegisterVerified _ -> ExitCode.Success
        | Reply.Fault(_, Some _) -> ExitCode.Configuration
        | Reply.Fault(fault, None) -> faultExitCode fault
        | Reply.Usage _ -> ExitCode.Usage
        | Reply.OutcomeUnknown _ -> ExitCode.OutcomeUnknown
        | Reply.Diverged _
        | Reply.Unanchored _
        | Reply.WitnessDiverged _ -> ExitCode.Diverged
        | Reply.Version _ -> ExitCode.Success

    let encode reply =
        Codec.encode codec reply, ExitCode.value (exitCode reply)

    let encryptionGenerationRotated generation =
        Reply.Succeeded(DatabaseSuccess.EncryptionGenerationRotated generation)
        |> encode

    let masterKeyRotated installation =
        Reply.Succeeded(DatabaseSuccess.MasterKeyRotated installation) |> encode

    let initialized (installation: Installation) =
        Reply.Succeeded(DatabaseSuccess.Initialized installation.InstallationId)
        |> encode

    let initializationSkipped (installation: Installation) =
        Reply.Succeeded(DatabaseSuccess.InitializationSkipped installation.InstallationId)
        |> encode

    let ownerRecovery result =
        Reply.Succeeded(DatabaseSuccess.OwnerRecovery result) |> encode

    let accessEnded ended =
        Reply.Succeeded(DatabaseSuccess.AccessEnded ended) |> encode

    /// Head is the canonical checkpoint artifact, directly reusable as --checkpoint FILE.
    let head checkpoint =
        CheckpointRecord.encode checkpoint, ExitCode.value ExitCode.Success

    let status value =
        Reply.Succeeded(DatabaseSuccess.Status value) |> encode

    let maintenance value =
        Reply.Succeeded(DatabaseSuccess.Maintenance value) |> encode

    let operatorFault fault = encode (Reply.Fault(fault, None))

    let configurationFault (fault, diagnosis) =
        encode (Reply.Fault(fault, Some diagnosis))

    let unknown operation =
        Reply.OutcomeUnknown operation |> encode

    let verification elapsed =
        function
        | VerificationResult.Verified _, WitnessAgreement.Unanchored ->
            encode (Reply.Unanchored elapsed)
        | VerificationResult.Verified _, WitnessAgreement.WitnessDiverged ->
            encode (Reply.WitnessDiverged elapsed)
        | VerificationResult.Verified(position, notices), WitnessAgreement.RestoreFenced ->
            encode (Reply.RegisterVerified(position, notices, elapsed))
        | VerificationResult.Verified(position, notices), WitnessAgreement.Agrees ->
            encode (Reply.Succeeded(DatabaseSuccess.Verified(position, notices, elapsed)))
        | VerificationResult.Diverged finding, _ -> encode (Reply.Diverged(finding, Some elapsed))

    let rebuild =
        function
        | Ok {
                 PreviousDivergence = None
                 Position = position
             } -> encode (Reply.Succeeded(DatabaseSuccess.ProjectionsCurrent position))
        | Ok report -> encode (Reply.Succeeded(DatabaseSuccess.Rebuilt report))
        | Error finding -> encode (Reply.Diverged(finding, None))

    let restoreAdmission =
        function
        | Ok report -> encode (Reply.Succeeded(DatabaseSuccess.RestoredInstallationAdmitted report))
        | Error finding -> encode (Reply.Diverged(finding, None))

    let usage error = encode (Reply.Usage error)

    let version () =
        let identity = BuildIdentity.current

        Reply.Version
            {
                Product = identity.Product
                Version = identity.Version
                AssemblyVersion = identity.AssemblyVersion
                FileVersion = identity.FileVersion
            }
        |> encode

    let write (output: IO.Stream) (bytes: byte array, code, deliveryUnknown) =
        try
            output.Write bytes
            output.WriteByte(byte '\n')
            output.Flush()
            code
        with _ ->
            ExitCode.value (
                if deliveryUnknown then
                    ExitCode.OutcomeUnknown
                else
                    ExitCode.Failed
            )


    let attachmentRepair =
        function
        | Ok report -> encode (Reply.Succeeded(DatabaseSuccess.AttachmentRepaired report))
        | Error finding -> encode (Reply.Diverged(finding, None))
