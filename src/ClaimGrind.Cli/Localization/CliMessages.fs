namespace ClaimGrind.Cli

open System
open Microsoft.FSharp.Reflection
open ClaimGrind.Presentation

/// A producer-owned message identity. Named union fields are its exact interpolation arguments.
[<AttributeUsage(AttributeTargets.All, AllowMultiple = false)>]
type MessageKeyAttribute(key: string) =
    inherit Attribute()
    member _.Key = key

type ProducedMessage =
    {
        Key: string
        Arguments: Map<string, string>
    }

[<RequireQualifiedAccess>]
type CliMessage =
    | [<MessageKey("cli.configuration.saved")>] ConfigurationSaved of
        profile: string *
        settings: string
    | [<MessageKey("cli.help.exitCodes")>] HelpExitCodes of
        success: string *
        rejected: string *
        failed: string *
        unknown: string *
        usage: string *
        internalError: string *
        configuration: string *
        cancelled: string
    | [<MessageKey("cli.help.globalOptions")>] GlobalOptions
    | [<MessageKey("cli.help.commandOptions")>] CommandOptions
    | [<MessageKey("cli.help.topics")>] Topics
    | [<MessageKey("cli.help.option.file")>] FileOption
    | [<MessageKey("cli.help.option.confirm")>] ConfirmOption
    | [<MessageKey("cli.help.option.output")>] OutputOption
    | [<MessageKey("cli.help.choices")>] HelpChoices
    | [<MessageKey("cli.help.codeChoices")>] CodeChoices of command: string
    | [<MessageKey("cli.help.option.erasureTokenFile")>] ErasureTokenFileOption
    | [<MessageKey("cli.help.option.all")>] AllOption
    | [<MessageKey("cli.help.option.preview")>] PreviewOption
    | [<MessageKey("cli.help.option.dryRun")>] DryRunOption
    | [<MessageKey("cli.help.option.installationId")>] InstallationIdOption
    | [<MessageKey("cli.help.idFromCommand")>] IdFromCommand of command: string
    | [<MessageKey("cli.help.commands")>] HelpCommands of command: string
    | [<MessageKey("cli.help.dryRunUsage")>] DryRunUsage of usage: string
    | [<MessageKey("cli.help.erasureAutomationUsage")>] ErasureAutomationUsage of usage: string
    | [<MessageKey("cli.help.erasurePreviewUsage")>] ErasurePreviewUsage of usage: string
    | [<MessageKey("cli.help.erasureInteractiveUsage")>] ErasureInteractiveUsage of usage: string
    | [<MessageKey("cli.help.defaultValue")>] DefaultValue of value: string
    | [<MessageKey("cli.family.work")>] WorkCommands
    | [<MessageKey("cli.family.note")>] NoteCommands
    | [<MessageKey("cli.family.attachment")>] AttachmentCommands
    | [<MessageKey("cli.family.link")>] LinkCommands
    | [<MessageKey("cli.family.payment")>] PaymentCommands
    | [<MessageKey("cli.family.reminder")>] ReminderCommands
    | [<MessageKey("label.browserSessions")>] BrowserSessions
    | [<MessageKey("cli.text.notRecorded")>] NotRecorded
    | [<MessageKey("cli.text.operationalUnresolved")>] OperationalUnresolved
    | [<MessageKey("cli.text.conflictMore")>] ConflictMore of command: string
    | [<MessageKey("cli.text.observed")>] Observed of
        observed: string *
        businessDate: string *
        timeZone: string

    | [<MessageKey("cli.help.liveTraversal")>] LiveTraversalHelp
    | [<MessageKey("cli.usage.unknownCommand")>] UnknownCommand of command: string
    | [<MessageKey("cli.usage.unknownSchema")>] UnknownSchema of schema: string
    | [<MessageKey("cli.usage.confirmationRequired")>] ConfirmationRequired of value: string
    | [<MessageKey("cli.usage.unknownOption")>] UnknownOption of flag: string
    | [<MessageKey("cli.usage.unknownOptionFor")>] UnknownOptionFor of
        flag: string *
        command: string
    | [<MessageKey("cli.usage.suggestion")>] Suggestion of suggestion: string
    | [<MessageKey("cli.usage.missingOption")>] MissingOption of flag: string
    | [<MessageKey("cli.usage.missingOperand")>] MissingOperand of operand: string
    | [<MessageKey("cli.usage.extraOperand")>] ExtraOperand of operand: string
    | [<MessageKey("cli.usage.invalidInteger")>] InvalidInteger of flag: string * value: string
    | [<MessageKey("cli.usage.invalidUuid")>] InvalidUuid of flag: string
    | [<MessageKey("cli.usage.invalidBoolean")>] InvalidBoolean of flag: string
    | [<MessageKey("cli.usage.collectionJson")>] InvalidCollectionJson of flag: string
    | [<MessageKey("cli.usage.collectionDuplicateMember")>] CollectionDuplicateMember of
        flag: string
    | [<MessageKey("cli.usage.collectionExpectedObject")>] CollectionExpectedObject of flag: string
    | [<MessageKey("cli.usage.collectionUnknownMember")>] CollectionUnknownMember of flag: string
    | [<MessageKey("cli.usage.collectionInvalidMember")>] CollectionInvalidMember of flag: string
    | [<MessageKey("cli.usage.collectionTooLarge")>] CollectionTooLarge of flag: string
    | [<MessageKey("cli.usage.collectionCount")>] InvalidCollectionCount of
        flag: string *
        minimum: string *
        maximum: string
    | [<MessageKey("cli.failure.RECOVERY_ROOT_NOT_ABSOLUTE")>] RecoveryRootNotAbsolute of
        setting: string
    | [<MessageKey("cli.usage.invalidValue")>] InvalidValue of flag: string * value: string
    | [<MessageKey("cli.usage.invalidRange")>] InvalidRange of
        flag: string *
        value: string *
        minimum: string *
        maximum: string
    | [<MessageKey("cli.usage.invalidChoice")>] InvalidChoice of
        flag: string *
        value: string *
        allowed: string
    | [<MessageKey("cli.usage.notApplicable")>] NotApplicable of flag: string * because: string
    | [<MessageKey("cli.usage.duplicateOption")>] DuplicateOption of flag: string
    | [<MessageKey("cli.usage.missingValue")>] MissingValue of flag: string
    | [<MessageKey("cli.text.runCommand")>] RunCommand of command: string
    | [<MessageKey("cli.usage.fileMissing")>] UsageFileMissing
    | [<MessageKey("cli.usage.fileNotRegular")>] UsageFileNotRegular
    | [<MessageKey("cli.usage.fileUnreadable")>] UsageFileUnreadable
    | [<MessageKey("cli.usage.fileChanged")>] UsageFileChanged
    | [<MessageKey("cli.usage.synopsis")>] Synopsis of synopsis: string
    | [<MessageKey("cli.usage.helpTopic")>] UnknownHelpTopic of topic: string
    | [<MessageKey("cli.usage.helpOptions")>] InvalidHelpOptions
    | [<MessageKey("cli.usage.schemaSelector")>] InvalidSchemaSelector
    | [<MessageKey("cli.usage.schemaOptions")>] InvalidSchemaOptions
    | [<MessageKey("cli.usage.versionOptions")>] InvalidVersionOptions
    | [<MessageKey("cli.usage.invocation")>] InvalidInvocation of command: string
    | [<MessageKey("cli.usage.requestTooLarge")>] RequestTooLarge of maximumBytes: string
    | [<MessageKey("cli.delivery.unresolved")>] UnresolvedDelivery of
        retryCommand: string *
        statusCommand: string
    | [<MessageKey("cli.configuration.missing")>] ConfigurationMissing of setting: string
    | [<MessageKey("cli.configuration.httpsRequired")>] ConfigurationHttpsRequired of
        setting: string
    | [<MessageKey("cli.configuration.urlComponentsRefused")>] ConfigurationUrlComponentsRefused of
        setting: string
    | [<MessageKey("cli.configuration.originRequired")>] ConfigurationOriginRequired of
        setting: string
    | [<MessageKey("cli.configuration.issuerExactMatch")>] ConfigurationIssuerExactMatch of
        setting: string
    | [<MessageKey("cli.configuration.clientIdBlank")>] ConfigurationClientIdBlank of
        setting: string
    | [<MessageKey("cli.configuration.clientIdPadded")>] ConfigurationClientIdPadded of
        setting: string
    | [<MessageKey("cli.configuration.clientIdTooLong")>] ConfigurationClientIdTooLong of
        setting: string *
        limit: string
    | [<MessageKey("cli.configuration.authModeUnknown")>] ConfigurationAuthModeUnknown of
        setting: string *
        allowed: string
    | [<MessageKey("cli.configuration.absolutePathRequired")>] ConfigurationAbsolutePathRequired of
        setting: string
    | [<MessageKey("cli.configuration.privateInputRefused")>] ConfigurationPrivateInputRefused of
        setting: string
    | [<MessageKey("cli.configuration.trustRootUnreadable")>] ConfigurationTrustRootUnreadable of
        setting: string
    | [<MessageKey("cli.configuration.trustRootChangeable")>] ConfigurationTrustRootChangeable of
        setting: string
    | [<MessageKey("cli.configuration.trustRootInvalid")>] ConfigurationTrustRootInvalid of
        setting: string
    | [<MessageKey("cli.configuration.trustRootRequiresLocalEndpoint")>] ConfigurationTrustRootRequiresLocalEndpoint of
        setting: string
    | [<MessageKey("cli.configuration.languageUnknown")>] ConfigurationLanguageUnknown of
        setting: string *
        allowed: string
    | [<MessageKey("cli.configuration.displayLocaleUnknown")>] ConfigurationDisplayLocaleUnknown of
        setting: string *
        allowed: string
    | [<MessageKey("cli.configuration.profileInvalid")>] ConfigurationProfileInvalid of
        setting: string
    | [<MessageKey("cli.configuration.profileLocationInvalid")>] ConfigurationProfileLocationInvalid of
        setting: string
    | [<MessageKey("cli.configuration.copyDestinationNotAbsolute")>] ConfigurationCopyDestinationNotAbsolute of
        setting: string
    | [<MessageKey("cli.configuration.copyDestinationExists")>] ConfigurationCopyDestinationExists of
        setting: string
    | [<MessageKey("cli.configuration.copyDestinationRefused")>] ConfigurationCopyDestinationRefused of
        setting: string
    | [<MessageKey("cli.configuration.platformUnsupported")>] ConfigurationPlatformUnsupported of
        setting: string
    | [<MessageKey("cli.configuration.runConfigurationCommand")>] RunConfigurationCommand of
        command: string
    | [<MessageKey("cli.configuration.configureSettingRequired")>] ConfigureSettingRequired
    | [<MessageKey("label.characterWarning")>] CharacterWarning of characters: string
    | [<MessageKey("cli.help.call")>] HelpCall of documentation: string
    | [<MessageKey("cli.help.configuration")>] HelpConfiguration of
        profile: string *
        documentation: string
    | [<MessageKey("cli.help.profileUnavailable")>] ProfileUnavailable
    | [<MessageKey("cli.help.delivery")>] HelpDelivery of window: string
    | [<MessageKey("label.action")>] ActionLabel
    | [<MessageKey("label.availableActs")>] AvailableActsLabel
    | [<MessageKey("label.enabled")>] EnabledLabel
    | [<MessageKey("label.reviewTitle")>] ReviewTitle
    | [<MessageKey("label.revisionLabel")>] RevisionLabel

    | [<MessageKey("cli.text.editorCleanupUnavailable")>] EditorCleanupUnavailable
    | [<MessageKey("notice.recoveryCleanupUnavailable")>] RecoveryCleanupUnavailable
    | [<MessageKey("cli.text.recoveryEmpty")>] RecoveryEmpty
    | [<MessageKey("cli.text.rateLimitedNotSent")>] RateLimitedNotSent
    | [<MessageKey("cli.text.recoveryAttempt")>] RecoveryAttempt of
        attemptId: string *
        subject: string *
        act: string *
        operationId: string
    | [<MessageKey("cli.text.state")>] StateLabel
    | [<MessageKey("cli.text.workBusinessDate")>] WorkBusinessDateLabel
    | [<MessageKey("cli.text.workTimeZone")>] WorkTimeZoneLabel
    | [<MessageKey("cli.text.next")>] NextLabel
    | [<MessageKey("cli.text.pageMore")>] PageMore of cursor: string
    | [<MessageKey("cli.text.pageMoreAll")>] PageMoreAll of cursor: string
    | [<MessageKey("empty.accessHistory")>] PeopleHistoryEmpty
    | [<MessageKey("cli.text.accessSources")>] AccessSources of
        direct: string *
        inherited: string *
        effective: string
    | [<MessageKey("cli.text.grants")>] GrantsLabel
    | [<MessageKey("cli.text.code")>] CodeLabel
    | [<MessageKey("cli.text.uncertain")>] UncertainDelivery
    | [<MessageKey("cli.family.version")>] VersionFamily
    | [<MessageKey("cli.family.case")>] CaseFamily
    | [<MessageKey("cli.family.party")>] PartyCommands
    | [<MessageKey("cli.family.people")>] PeopleFamily
    | [<MessageKey("cli.family.disclosure")>] DisclosureFamily
    | [<MessageKey("cli.family.operation")>] OperationFamily
    | [<MessageKey("cli.family.context")>] ContextFamily
    | [<MessageKey("cli.family.call")>] CallFamily
    | [<MessageKey("cli.family.batch")>] BatchFamily
    | [<MessageKey("cli.family.schema")>] SchemaFamily
    | [<MessageKey("cli.family.help")>] HelpFamily
    | [<MessageKey("cli.help.examples")>] HelpExamples
    | [<MessageKey("cli.help.help")>] HelpHelp
    | [<MessageKey("cli.help.schema")>] HelpSchema
    | [<MessageKey("cli.help.version")>] HelpVersion
    | [<MessageKey("cli.browserOpenManually")>] BrowserOpenManually of url: string
    | [<MessageKey("cli.approvalSignIn")>] ApprovalSignIn of request: string
    | [<MessageKey("cli.readApprovalSignIn")>] ReadApprovalSignIn of request: string
    | [<MessageKey("cli.approvalOutsideBatch")>] ApprovalOutsideBatch of command: string
    | [<MessageKey("cli.callbackAccepted")>] CallbackAccepted
    | [<MessageKey("cli.callbackRefused")>] CallbackRefused
    | [<MessageKey("cli.beforeDispatchFailure")>] BeforeDispatchFailure
    | [<MessageKey("cli.text.cursorReached")>] CursorReached of cursor: string
    | [<MessageKey("cli.review.yesWords")>] ConfirmationYesWords
    | [<MessageKey("cli.review.noWords")>] ConfirmationNoWords
    | [<MessageKey("cli.review.confirm")>] ReviewConfirmation
    | [<MessageKey("cli.review.typeTarget")>] TypeConfirmationTarget of target: string
    | [<MessageKey("cli.family.recovery")>] RecoveryFamily
    | [<MessageKey("cli.family.shell")>] ShellFamily
    | [<MessageKey("cli.family.configure")>] ConfigureFamily
    | [<MessageKey("cli.help.recovery")>] HelpRecovery
    | [<MessageKey("cli.help.shell")>] HelpShell of documentation: string
    | [<MessageKey("cli.help.configure")>] HelpConfigure of documentation: string
    | [<MessageKey("cli.shell.exitCode")>] ShellExitCode of code: string
    | [<MessageKey("cli.shell.invalidLine")>] InvalidShellLine
    | [<MessageKey("cli.usage.shellInteractiveRequired")>] ShellInteractiveRequired
    | [<MessageKey("cli.contractIdentities")>] ContractIdentities of local: string * host: string
    | [<MessageKey("cli.usage.configureShowFromShell")>] ConfigureShowFromShell of command: string
    | [<MessageKey("cli.usage.configureOptions")>] InvalidConfigureOptions
    | [<MessageKey("cli.attachment.unresolved")>] AttachmentUnresolved of statusCommand: string
    | [<MessageKey("cli.attachment.saved")>] AttachmentSaved
    | [<MessageKey("cli.attachment.outputFailed")>] AttachmentOutputFailed
    | [<MessageKey("cli.attachment.destinationOccupied")>] AttachmentDestinationOccupied
    | [<MessageKey("cli.attachment.destinationInvalid")>] AttachmentDestinationInvalid
    | [<MessageKey("cli.attachment.possiblePartialFile")>] AttachmentPossiblePartialFile
    | Failure of CliFailure

/// Rendering and publication inspect the same closed producers; no separate argument-name list exists.
module CliMessages =
    let private definition (case: UnionCaseInfo) =
        let keys = case.GetCustomAttributes(typeof<MessageKeyAttribute>)

        if keys.Length <> 1 then
            invalidOp "Each CLI message requires one identity."

        let key = (keys[0] :?> MessageKeyAttribute).Key
        let fields = case.GetFields()

        if fields |> Array.exists (fun field -> field.PropertyType <> typeof<string>) then
            invalidOp "CLI message arguments must be text."

        key, fields |> Array.map _.Name

    let private failureKey failure =
        "cli.failure." + CliFailure.code failure

    let private failureDefinitions =
        [
            yield! CliFailure.simple |> List.map fst
            CliFailure.InvalidFrame InvalidFrameReason.Schema
        ]
        |> List.map (fun failure -> failure, failureKey failure)

    let pageCountKey = "cli.text.pageCount"

    let contracts =
        let definitions =
            (FSharpType.GetUnionCases typeof<CliMessage>
             |> Array.filter (fun case -> case.Name <> "Failure")
             |> Array.map definition)
            |> Array.append (
                failureDefinitions |> List.map (fun (_, key) -> key, [||]) |> List.toArray
            )
            |> Array.append (
                PluralCategory.messageIds pageCountKey
                |> List.map (fun key -> key, [| "count" |])
                |> List.toArray
            )

        let result =
            definitions
            |> Array.map (fun (key, fields) -> key, Set.ofArray fields)
            |> Map.ofArray

        if result.Count <> definitions.Length then
            invalidOp "CLI message identities must be unique."

        result

    let configurationIssue setting =
        function
        | ConfigurationIssue.Missing -> CliMessage.ConfigurationMissing(setting)
        | ConfigurationIssue.HttpsRequired -> CliMessage.ConfigurationHttpsRequired(setting)
        | ConfigurationIssue.UrlComponentsRefused ->
            CliMessage.ConfigurationUrlComponentsRefused(setting)
        | ConfigurationIssue.OriginRequired -> CliMessage.ConfigurationOriginRequired(setting)
        | ConfigurationIssue.IssuerExactMatch -> CliMessage.ConfigurationIssuerExactMatch(setting)
        | ConfigurationIssue.ClientIdBlank -> CliMessage.ConfigurationClientIdBlank(setting)
        | ConfigurationIssue.ClientIdPadded -> CliMessage.ConfigurationClientIdPadded(setting)
        | ConfigurationIssue.ClientIdTooLong ->
            CliMessage.ConfigurationClientIdTooLong(
                setting,
                string CliConfigurationLimits.MaximumClientIdCodeUnits
            )
        | ConfigurationIssue.AuthModeUnknown ->
            CliMessage.ConfigurationAuthModeUnknown(
                setting,
                String.concat ", " CliConfigurationLimits.authModes
            )
        | ConfigurationIssue.AbsolutePathRequired ->
            CliMessage.ConfigurationAbsolutePathRequired(setting)
        | ConfigurationIssue.PrivateInputRefused ->
            CliMessage.ConfigurationPrivateInputRefused(setting)
        | ConfigurationIssue.TrustRootUnreadable ->
            CliMessage.ConfigurationTrustRootUnreadable(setting)
        | ConfigurationIssue.TrustRootChangeable ->
            CliMessage.ConfigurationTrustRootChangeable(setting)
        | ConfigurationIssue.TrustRootInvalid -> CliMessage.ConfigurationTrustRootInvalid(setting)
        | ConfigurationIssue.TrustRootRequiresLocalEndpoint ->
            CliMessage.ConfigurationTrustRootRequiresLocalEndpoint(setting)
        | ConfigurationIssue.LanguageUnknown ->
            CliMessage.ConfigurationLanguageUnknown(
                setting,
                String.concat ", " LocalizationPolicy.languages
            )
        | ConfigurationIssue.DisplayLocaleUnknown ->
            CliMessage.ConfigurationDisplayLocaleUnknown(
                setting,
                String.concat ", " LocalizationPolicy.displayLocales
            )
        | ConfigurationIssue.ProfileInvalid -> CliMessage.ConfigurationProfileInvalid(setting)
        | ConfigurationIssue.ProfileLocationInvalid ->
            CliMessage.ConfigurationProfileLocationInvalid(setting)
        | ConfigurationIssue.CopyDestinationNotAbsolute ->
            CliMessage.ConfigurationCopyDestinationNotAbsolute setting
        | ConfigurationIssue.CopyDestinationExists ->
            CliMessage.ConfigurationCopyDestinationExists setting
        | ConfigurationIssue.CopyDestinationRefused ->
            CliMessage.ConfigurationCopyDestinationRefused setting
        | ConfigurationIssue.PlatformUnsupported ->
            CliMessage.ConfigurationPlatformUnsupported(setting)

    let rec produce message =
        match message with
        | CliMessage.Failure(CliFailure.RecoveryRootNotAbsolute setting) ->
            produce (CliMessage.RecoveryRootNotAbsolute(RecoveryRootSetting.token setting))
        | CliMessage.Failure(CliFailure.ConfigurationIssue(setting, issue)) ->
            configurationIssue (InputDiagnostics.settingName setting) issue |> produce
        | CliMessage.Failure failure ->
            {
                Key = failureKey failure
                Arguments = Map.empty
            }
        | _ ->
            let case, values = FSharpValue.GetUnionFields(message, typeof<CliMessage>)
            let key, fields = definition case

            {
                Key = key
                Arguments =
                    Array.zip fields values
                    |> Array.map (fun (name, value) -> name, unbox<string> value)
                    |> Map.ofArray
            }

    let key message = (produce message).Key
