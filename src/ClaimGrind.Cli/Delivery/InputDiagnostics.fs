namespace ClaimGrind.Cli

open ClaimGrind.Domain

[<RequireQualifiedAccess>]
type CliGuidance =
    | ProtocolGuidance
    | ConfigurationIssue

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module CliGuidance =
    let vocabulary =
        Vocabulary.ofUnion<CliGuidance> "guidance" TokenCasing.ScreamingSnake (Some "CLI_")

    let token = Vocabulary.token vocabulary

[<RequireQualifiedAccess>]
type CliSetting =
    | ServiceUrl
    | Issuer
    | ClientId
    | ApprovalClientId
    | AuthMode
    | SecretFile
    | OidcTrustRoot
    | ServiceTrustRoot
    | Language
    | DisplayLocale
    | Profile
    | ProfileLanguage
    | ProfileDisplayLocale
    | CopyDestination

[<RequireQualifiedAccess>]
type ConfigurationIssue =
    | Missing
    | HttpsRequired
    | UrlComponentsRefused
    | OriginRequired
    | IssuerExactMatch
    | ClientIdBlank
    | ClientIdPadded
    | ClientIdTooLong
    | AuthModeUnknown
    | AbsolutePathRequired
    | PrivateInputRefused
    | TrustRootUnreadable
    | TrustRootChangeable
    | TrustRootInvalid
    | TrustRootRequiresLocalEndpoint
    | LanguageUnknown
    | DisplayLocaleUnknown
    | ProfileInvalid
    | ProfileLocationInvalid
    | CopyDestinationNotAbsolute
    | CopyDestinationExists
    | CopyDestinationRefused
    | PlatformUnsupported

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module CliSetting =
    let vocabulary = Vocabulary.ofUnion<CliSetting> "setting" TokenCasing.CamelCase None

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ConfigurationIssue =
    let vocabulary =
        Vocabulary.ofUnion<ConfigurationIssue> "issue" TokenCasing.ScreamingSnake None

    let all = Vocabulary.entries vocabulary
    let token = Vocabulary.token vocabulary

module InputDiagnostics =
    let configurationId = CliGuidance.token CliGuidance.ConfigurationIssue
    let copyDestinationFlag = "--copy-with-system-trust"
    let localId = "CLI_LOCAL_FAILURE"
    let protocolId = CliGuidance.token CliGuidance.ProtocolGuidance

    // These are external environment-variable bindings, not case-name tokens.
    let settingName =
        function
        | CliSetting.ServiceUrl -> "CLAIMGRIND_SERVICE_URL"
        | CliSetting.Issuer -> "CLAIMGRIND_OIDC_ISSUER"
        | CliSetting.ClientId -> "CLAIMGRIND_OIDC_CLIENT_ID"
        | CliSetting.ApprovalClientId -> "CLAIMGRIND_OIDC_APPROVAL_CLIENT_ID"
        | CliSetting.AuthMode -> "CLAIMGRIND_CLI_AUTH_MODE"
        | CliSetting.SecretFile -> "CLAIMGRIND_OIDC_CLIENT_SECRET_FILE"
        | CliSetting.OidcTrustRoot -> "CLAIMGRIND_CLI_OIDC_TRUST_ROOT_FILE"
        | CliSetting.ServiceTrustRoot -> "CLAIMGRIND_CLI_SERVICE_TRUST_ROOT_FILE"
        | CliSetting.Language -> "CLAIMGRIND_LANGUAGE"
        | CliSetting.DisplayLocale -> "CLAIMGRIND_DISPLAY_LOCALE"
        | CliSetting.Profile -> "profile.json"
        | CliSetting.ProfileLanguage -> "profile.json language"
        | CliSetting.ProfileDisplayLocale -> "profile.json displayLocale"
        | CliSetting.CopyDestination -> copyDestinationFlag

    let configurationSettings =
        Vocabulary.all CliSetting.vocabulary
        |> List.map (fun setting -> setting, settingName setting)

    let settings =
        configurationSettings
        |> List.filter (fun (setting, _) ->
            match setting with
            | CliSetting.Profile
            | CliSetting.ProfileLanguage
            | CliSetting.ProfileDisplayLocale
            | CliSetting.CopyDestination -> false
            | _ -> true)

/// Existing CLI admission/read bounds; help and boundary consumers share these exact values.
module CliConfigurationLimits =
    [<Literal>]
    let Interactive = "interactive"

    [<Literal>]
    let Automation = "automation"

    let authModes = [ Interactive; Automation ]
    let MaximumClientIdCodeUnits = 256
    let MaximumSecretBytes = 4096
    let MaximumTrustRootBytes = 16384
