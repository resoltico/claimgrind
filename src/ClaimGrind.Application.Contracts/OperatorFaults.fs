namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain

/// Owner diagnostics are independent of actor disclosure/refusal contracts and contain no raw input.
[<RequireQualifiedAccess>]
type OperatorFault =
    | InvocationInvalid
    | ConnectionFileRequired
    | ConnectionFileRefused
    | ConnectionFileInvalid
    | DataKeyFileRequired
    | DataKeyFileInvalid
    | DataKeyInvalid
    | EncryptionBudgetExhausted
    | LedgerKeyFileRequired
    | LedgerKeyFileInvalid
    | LedgerKeyMismatch
    | ConnectionInvalid
    | ConnectionRejected
    | UnsafeTransport
    | PermissionDenied
    | TimeZoneInvalid
    | InitialOwnerInvalid
    | OwnerIssuerRequired
    | OwnerIssuerTooLong
    | OwnerIssuerInvalidCharacters
    | OwnerIssuerAbsoluteHttpsRequired
    | OwnerIssuerUserInformationQueryOrFragment
    | OwnerIssuerOriginSlashRequired
    | OwnerIssuerNonCanonical
    | OwnerSignInIdInvalid
    | OwnerRecoveryRefused
    | OwnerRecoveryNameRequired
    | OwnerRecoveryIdentityReserved
    | PersonNotFound
    | AccessEndRefused
    | AlreadyInitialized
    | UnsupportedServer
    | UnsupportedDatabase
    | SchemaMismatch
    | FormatMismatch
    | WitnessMismatch
    | InstallationInvalid
    | HeadMismatch
    | MaintenanceRequired
    | MaintenanceConflict
    | StaleRecoveryPreparation
    | AttachmentFileRefused
    | AttachmentRepairRefused
    | CheckpointFileRefused
    | CheckpointInvalid
    | Unavailable
    | IntegrityFailure
    | Cancelled
    | InternalFailure

module OperatorFault =
    let vocabulary =
        Vocabulary.ofUnion<OperatorFault> "operatorFault" TokenCasing.ScreamingSnake None

    let all = Vocabulary.entries vocabulary
