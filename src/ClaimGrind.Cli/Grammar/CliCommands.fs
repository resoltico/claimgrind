namespace ClaimGrind.Cli

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

[<RequireQualifiedAccess>]
type CliCommand =
    | Help
    | Version
    | Schema
    | Call
    | Batch
    | Shell
    | Recovery
    | Configure

[<RequireQualifiedAccess>]
type HelpTopic =
    | Overview
    | Help
    | Version
    | Schema
    | Choices
    | Call
    | Batch
    | Shell
    | Recovery
    | Configure
    | Configuration
    | Delivery
    | Examples
    | Verbs
    | ExitCodes

[<RequireQualifiedAccess>]
type CliTopic =
    | Help of HelpTopic
    | Diagnostic of CliGuidance

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module CliCommand =
    let vocabulary = Vocabulary.ofUnion<CliCommand> "command" TokenCasing.CamelCase None
    let all = Vocabulary.all vocabulary
    let token = Vocabulary.token vocabulary

    let parse value =
        if value = "--version" then
            Some CliCommand.Version
        else
            Vocabulary.tryParse vocabulary value

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module HelpTopic =
    let vocabulary =
        Vocabulary.ofUnion<HelpTopic> "topic" TokenCasing.CamelCase None
        |> Vocabulary.entries
        |> List.map (fun (topic, token) ->
            topic, if topic = HelpTopic.ExitCodes then "exit-codes" else token)
        |> Vocabulary.ofEntries "topic"

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module CliTopic =
    let vocabulary =
        [
            yield!
                Vocabulary.entries HelpTopic.vocabulary
                |> List.map (fun (topic, token) -> CliTopic.Help topic, token)
            yield!
                Vocabulary.entries CliGuidance.vocabulary
                |> List.map (fun (topic, token) -> CliTopic.Diagnostic topic, token)
        ]
        |> Vocabulary.ofEntries "topic"

    let all = Vocabulary.all vocabulary
    let token = Vocabulary.token vocabulary
    let parse = Vocabulary.tryParse vocabulary

module CliCommands =
    let internal copyWithSystemTrust = InputDiagnostics.copyDestinationFlag
    let internal trustEndpoint = "--trust-endpoint"

    let aliases = [ "--help"; "-h" ]

    let commandTopic =
        function
        | CliCommand.Help -> CliTopic.Help HelpTopic.Help
        | CliCommand.Version -> CliTopic.Help HelpTopic.Version
        | CliCommand.Schema -> CliTopic.Help HelpTopic.Schema
        | CliCommand.Call -> CliTopic.Help HelpTopic.Call
        | CliCommand.Batch -> CliTopic.Help HelpTopic.Batch
        | CliCommand.Shell -> CliTopic.Help HelpTopic.Shell
        | CliCommand.Recovery -> CliTopic.Help HelpTopic.Recovery
        | CliCommand.Configure -> CliTopic.Help HelpTopic.Configure

    let private displayChoices = String.concat "|" LocalizationPolicy.displayLocales
    let private languageChoices = String.concat "|" LocalizationPolicy.languages

    /// Bootstrap syntax is host-owned; business operation syntax comes from semantic task declarations.
    let synopses =
        function
        | CliCommand.Schema -> [ "schema name"; "schema endpoint request|response" ]
        | CliCommand.Version -> [ "version [--json]"; "--version [--json]" ]
        | CliCommand.Help ->
            [
                "help [topic | family [verb...]] [--format text|json] [--language "
                + languageChoices
                + "] [--display-locale "
                + displayChoices
                + "]"
            ]
        | CliCommand.Call -> [ "call" ]
        | CliCommand.Batch -> [ "batch" ]
        | CliCommand.Shell -> [ "shell" ]
        | CliCommand.Recovery ->
            [
                "recovery list [--format text|json] [--language "
                + languageChoices
                + "] [--display-locale "
                + displayChoices
                + "]"
                "recovery check ATTEMPT_ID [--format text|json] [--language "
                + languageChoices
                + "] [--display-locale "
                + displayChoices
                + "]"
            ]
        | CliCommand.Configure ->
            [
                "configure --show [--format text|json]"
                "configure "
                + copyWithSystemTrust
                + " ABSOLUTE_DIRECTORY ["
                + trustEndpoint
                + " service|oidc]"
                "configure --language " + languageChoices + " [--format text|json]"
                "configure --display-locale " + displayChoices + " [--format text|json]"
                "configure --service-url URL --issuer URL --client-id ID --auth-mode interactive|automation [--approval-client-id ID] [--service-trust-root-file PATH] [--oidc-trust-root-file PATH] [--language "
                + languageChoices
                + "] [--display-locale "
                + displayChoices
                + "] [--format text|json]"
            ]

    let private protocolSynopses =
        [ "schema invocation"; "schema response"; "help call"; "help batch" ]

    // Every closed HelpTopic has one syntax value; an added topic must remain a compile-time omission.
    let private helpSynopses =
        function
        | HelpTopic.Schema -> synopses CliCommand.Schema
        | HelpTopic.Choices -> [ "help choices" ]
        | HelpTopic.Version -> synopses CliCommand.Version
        | HelpTopic.Help -> synopses CliCommand.Help
        | HelpTopic.Call -> synopses CliCommand.Call @ protocolSynopses
        | HelpTopic.Batch -> synopses CliCommand.Batch @ protocolSynopses
        | HelpTopic.Shell -> synopses CliCommand.Shell
        | HelpTopic.Recovery -> synopses CliCommand.Recovery
        | HelpTopic.Configure -> synopses CliCommand.Configure
        | HelpTopic.Examples ->
            [ "help case open"; "case get REF"; "schema operation.execute request" ]
        | HelpTopic.ExitCodes -> [ "help exit-codes [--format text|json]" ]
        | HelpTopic.Overview
        | HelpTopic.Configuration
        | HelpTopic.Delivery
        | HelpTopic.Verbs -> []

    let topicSynopses =
        function
        | CliTopic.Help topic -> helpSynopses topic
        | CliTopic.Diagnostic CliGuidance.ProtocolGuidance -> protocolSynopses
        | CliTopic.Diagnostic CliGuidance.ConfigurationIssue -> []
