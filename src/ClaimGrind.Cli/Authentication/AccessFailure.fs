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
    | TlsTrustRootChangeable
    | TlsTrustRootInvalid
    | TlsTrustRootScopeInvalid
    | TlsTrustRootUnavailable

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module AccessFailure =
    let vocabulary =
        Vocabulary.ofUnion<AccessFailure> "AccessFailure" TokenCasing.ScreamingSnake None

    let all = Vocabulary.all vocabulary
    let token = Vocabulary.token vocabulary

    /// What a failed sign-in means to the person who ran the command.
    let internal reported =
        function
        | AccessFailure.OidcCredentialUnavailable ->
            CliFailure.ConfigurationIssue(
                CliSetting.SecretFile,
                ConfigurationIssue.PrivateInputRefused
            )
        | AccessFailure.OidcInteractionTimeout -> CliFailure.AuthenticationTimeout
        | AccessFailure.OidcIssuerMismatch ->
            CliFailure.ConfigurationIssue(CliSetting.Issuer, ConfigurationIssue.IssuerExactMatch)
        | AccessFailure.OidcMetadataUnavailable -> CliFailure.IdentityProviderUnavailable
        | _ -> CliFailure.AuthenticationFailed
