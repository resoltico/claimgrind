namespace ClaimGrind.Wire

/// The names under which the host and its clients exchange credentials and identities.
module HttpNames =
    /// The contract identity the client was built against.
    [<Literal>]
    let ContractHeader = "ClaimGrind-Contract"

    /// The installation a request is meant for, and the one a reply comes from.
    [<Literal>]
    let InstallationHeader = "ClaimGrind-Installation"

    [<Literal>]
    let AntiforgeryHeader = "X-ClaimGrind-Antiforgery"

    /// The `__Host-` prefix makes browsers refuse the cookie from any other host or without TLS.
    [<Literal>]
    let SessionCookie = "__Host-ClaimGrindSession"
