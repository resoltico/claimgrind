namespace ClaimGrind.RecordFormat

/// Identifies the complete grammar of a fresh installation, including its ledger and payloads.
module InstallationFormat =
    [<Literal>]
    let Current = 5

    /// Binds stores and ledger roots to this grammar independently of public format numbering.
    [<Literal>]
    let Identity = "claimgrind-format-11-bounded-corrections"

    /// Whether a schema's comment names the grammar of some ClaimGrind build.
    let isIdentity (comment: string) =
        comment.StartsWith("claimgrind-format-", System.StringComparison.Ordinal)
