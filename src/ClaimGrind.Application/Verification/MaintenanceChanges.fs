namespace ClaimGrind.Application.Verification

open ClaimGrind.Application.Storage

/// Register maintenance changes whose resume first checks every person against accepted history,
/// so people written during a pause cannot serve until they equal what the ledger records.
module internal MaintenanceChanges =
    let private people connection installation cipher observedAt token =
        task {
            let! current =
                ContinuousVerification.authorityWithin
                    connection
                    installation
                    cipher
                    observedAt
                    token

            return Result.isOk current
        }

    let change source masterKey requested token =
        RegisterMaintenanceStore.changeWith people source masterKey requested token

    let changeForReopen source masterKey handle evidence token =
        RegisterMaintenanceStore.changeForReopen people source masterKey handle evidence token
