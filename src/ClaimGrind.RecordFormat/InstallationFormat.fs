namespace ClaimGrind.RecordFormat

/// Identifies the complete grammar of a fresh installation, including its ledger and payloads.
module InstallationFormat =
    [<Literal>]
    let Current = 1

    /// Binds stores and ledger roots to this grammar independently of public format numbering.
    [<Literal>]
    let Identity = "claimgrind-format-1-canonical-scalars"
