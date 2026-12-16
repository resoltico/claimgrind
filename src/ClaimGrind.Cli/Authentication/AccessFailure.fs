namespace ClaimGrind.Cli

open ClaimGrind.Domain

[<RequireQualifiedAccess>]
type AccessFailure =
    | OidcInteractionTimeout
    | OidcBrowserUnavailable
    | OidcCallbackInvalid
    | OidcCredentialUnavailable
    | OidcGrantInvalid
    | OidcMetadataInvalid
    | OidcIssuerMismatch
    | OidcMetadataUnavailable
    | OidcResponseInvalid
    | OidcTokenEndpointInvalid
    | OidcTokenUnavailable
    | TlsTrustRootInvalid
    | TlsTrustRootScopeInvalid
    | TlsTrustRootUnavailable

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module AccessFailure =
    let vocabulary =
        Vocabulary.ofUnion<AccessFailure> "AccessFailure" TokenCasing.ScreamingSnake None

    let all = Vocabulary.all vocabulary
    let token = Vocabulary.token vocabulary
