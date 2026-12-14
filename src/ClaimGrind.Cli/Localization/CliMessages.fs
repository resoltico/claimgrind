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
    | [<MessageKey("cli.help.exitCodes")>] HelpExitCodes of
        success: string *
        rejected: string *
        failed: string *
        unknown: string *
        usage: string *
        internalError: string *
        cancelled: string
    | [<MessageKey("cli.help.globalOptions")>] GlobalOptions
    | [<MessageKey("cli.help.commandOptions")>] CommandOptions
    | [<MessageKey("cli.help.topics")>] Topics
    | [<MessageKey("cli.help.option.file")>] FileOption
    | [<MessageKey("cli.help.option.confirm")>] ConfirmOption
    | [<MessageKey("cli.help.option.output")>] OutputOption
    | [<MessageKey("cli.help.option.all")>] AllOption
    | [<MessageKey("cli.help.option.preview")>] PreviewOption
    | [<MessageKey("cli.help.option.dryRun")>] DryRunOption
    | [<MessageKey("cli.help.option.installationId")>] InstallationIdOption
    | [<MessageKey("cli.help.idFromCommand")>] IdFromCommand of command: string
    | [<MessageKey("cli.help.commands")>] HelpCommands of command: string
    | [<MessageKey("cli.help.dryRunUsage")>] DryRunUsage of usage: string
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
    | [<MessageKey("cli.next.correctInput")>] NextCorrectInput
    | [<MessageKey("cli.next.readCurrent")>] NextReadCurrent
    | [<MessageKey("cli.next.retrySafe")>] NextRetrySafe
    | [<MessageKey("cli.next.investigate")>] NextInvestigate
    | [<MessageKey("cli.next.askAccess")>] NextAskAccess
    | [<MessageKey("cli.next.askRoles")>] NextAskRoles of roles: string
    | [<MessageKey("cli.next.reviewLatest")>] NextReviewLatest
    | [<MessageKey("cli.next.reviewCommand")>] NextReviewCommand of command: string
    | [<MessageKey("cli.next.conflictMore")>] ConflictMore of command: string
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
    | [<MessageKey("cli.usage.runHelp")>] RunHelp of command: string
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
    | [<MessageKey("cli.configurationIssue")>] ConfigurationIssue of setting: string * issue: string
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
    | Failure of ClientFailure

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

    let private failureKey =
        function
        | ClientFailure.InstallationMismatch -> "cli.failure.INSTALLATION_MISMATCH"
        | ClientFailure.RecoveryUnavailable -> "cli.failure.RECOVERY_UNAVAILABLE"
        | ClientFailure.RecoveryRootNotAbsolute _ -> "cli.failure.RECOVERY_ROOT_NOT_ABSOLUTE"
        | ClientFailure.Configuration -> "cli.failure.CONFIGURATION_INVALID"
        | ClientFailure.ConfigurationIssue _ -> "cli.configurationIssue"
        | ClientFailure.AuthenticationTimeout -> "cli.failure.AUTHENTICATION_TIMEOUT"
        | ClientFailure.IdentityProviderUnavailable -> "cli.failure.IDENTITY_PROVIDER_UNAVAILABLE"
        | ClientFailure.Authentication -> "cli.failure.AUTHENTICATION_FAILED"
        | ClientFailure.Unavailable -> "cli.failure.SERVICE_UNAVAILABLE"
        | ClientFailure.Cancelled -> "cli.failure.CANCELLED"
        | ClientFailure.Unexpected -> "cli.failure.INTERNAL"
        | ClientFailure.InvalidFrame -> "cli.failure.INVALID_FRAME"
        | ClientFailure.InvalidResponse -> "cli.failure.INVALID_RESPONSE"
        | ClientFailure.ContractMismatch -> "cli.failure.CONTRACT_MISMATCH"

    let private failureDefinitions =
        FSharpType.GetUnionCases typeof<ClientFailure>
        |> Array.filter (fun case -> case.GetFields().Length = 0)
        |> Array.map (fun case ->
            let failure = (FSharpValue.MakeUnion(case, [||]) |> nonNull) :?> ClientFailure
            failure, failureKey failure)
        |> Array.toList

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

    let rec produce message =
        match message with
        | CliMessage.Failure(ClientFailure.RecoveryRootNotAbsolute setting) ->
            produce (CliMessage.RecoveryRootNotAbsolute(RecoveryRootSetting.token setting))
        | CliMessage.Failure(ClientFailure.ConfigurationIssue(setting, issue)) ->
            produce (
                CliMessage.ConfigurationIssue(
                    InputDiagnostics.settingName setting,
                    ConfigurationIssue.token issue
                )
            )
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
