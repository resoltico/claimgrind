namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open System
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

module UsageText =
    let private message language value =
        MessageCatalogs.renderCli language value

    let private choice language flag value allowed =
        if List.isEmpty allowed then
            message language (CliMessage.InvalidValue(flag, value))
        else
            message language (CliMessage.InvalidChoice(flag, value, String.concat "|" allowed))

    let private line language command =
        let suggest detail suggestion =
            detail
            + (suggestion
               |> Option.map (fun suggestion ->
                   " " + message language (CliMessage.Suggestion suggestion))
               |> Option.defaultValue "")

        function
        | UsageError.UnknownCommand(value, suggestions) ->
            suggest
                (message language (CliMessage.UnknownCommand value))
                (suggestions
                 |> List.tryHead
                 |> Option.map (fun value -> CliIdentity.programName + " " + value))
        | UsageError.UnknownOption(flag, suggestion) ->
            let issue =
                match command with
                | Some command -> CliMessage.UnknownOptionFor(flag, command)
                | None -> CliMessage.UnknownOption flag

            suggest (message language issue) suggestion
        | UsageError.SettingRequired -> message language CliMessage.ConfigureSettingRequired
        | UsageError.MissingOption flag -> message language (CliMessage.MissingOption flag)
        | UsageError.MissingOperand operand -> message language (CliMessage.MissingOperand operand)
        | UsageError.ExtraOperand operand -> message language (CliMessage.ExtraOperand operand)
        | UsageError.InvalidValue(flag, value) ->
            message language (CliMessage.InvalidValue(flag, value))
        | UsageError.InvalidValueWithReason(flag, value, reason) ->
            message language (CliMessage.InvalidValue(flag, value))
            + " "
            + MessageCatalogs.render language reason Map.empty
        | UsageError.InvalidInteger(flag, value) ->
            message language (CliMessage.InvalidInteger(flag, value))
        | UsageError.InvalidUuid(flag, value) ->
            message language (CliMessage.InvalidValue(flag, value))
            + " "
            + message language (CliMessage.InvalidUuid flag)
        | UsageError.InvalidBoolean(flag, value) ->
            message language (CliMessage.InvalidValue(flag, value))
            + " "
            + message language (CliMessage.InvalidBoolean flag)
        | UsageError.InvalidCollection(flag, problem) ->
            match problem with
            | CollectionProblem.MalformedJson -> CliMessage.InvalidCollectionJson flag
            | CollectionProblem.DuplicateMember -> CliMessage.CollectionDuplicateMember flag
            | CollectionProblem.ExpectedObject -> CliMessage.CollectionExpectedObject flag
            | CollectionProblem.UnknownMember -> CliMessage.CollectionUnknownMember flag
            | CollectionProblem.InvalidMember -> CliMessage.CollectionInvalidMember flag
            | CollectionProblem.TooLarge -> CliMessage.CollectionTooLarge flag
            |> message language
        | UsageError.InvalidCollectionCount(flag, minimum, maximum) ->
            message
                language
                (CliMessage.InvalidCollectionCount(flag, string minimum, string maximum))
        | UsageError.InvalidRange(flag, value, minimum, maximum) ->
            message language (CliMessage.InvalidRange(flag, value, string minimum, string maximum))
        | UsageError.InvalidChoice(flag, value, allowed) -> choice language flag value allowed
        | UsageError.NotApplicable(flag, because) ->
            message language (CliMessage.NotApplicable(flag, because))
        | UsageError.DuplicateOption flag -> message language (CliMessage.DuplicateOption flag)
        | UsageError.MissingValue flag -> message language (CliMessage.MissingValue flag)
        | UsageError.RequestTooLarge maximum ->
            message language (CliMessage.RequestTooLarge(string maximum))
        | UsageError.AttachmentFileTooLarge(maximum, actual) ->
            let number = ReplyTextFormat.number (RenderingContext.forLanguage language)

            MessageCatalogs.render
                language
                "label.attachmentFileTooLarge"
                (Map.ofList [ "maximumBytes", number (int64 maximum); "actualBytes", number actual ])

        | UsageError.UnknownTopic topic -> message language (CliMessage.UnknownHelpTopic topic)
        | UsageError.UnknownSchema schema -> message language (CliMessage.UnknownSchema schema)
        | UsageError.ConfirmationRequired value ->
            message language (CliMessage.ConfirmationRequired value)

    let render language arguments errors =
        let matched =
            CommandGrammar.tryOperation arguments
            |> Option.orElseWith (fun () -> CommandGrammar.tryBinaryRead arguments)

        let matchedWords = matched |> Option.map (CommandGrammar.words >> String.concat " ")

        let topic =
            match matchedWords, arguments with
            | Some words, _ -> Some words
            | None, "help" :: family :: _ when List.contains family CommandGrammar.families ->
                Some family
            | None, head :: _ when head <> "help" && (CliCommand.parse head).IsSome -> Some head
            | _ ->
                errors
                |> List.tryPick (function
                    | UsageError.UnknownCommand(_, suggestion :: _) -> Some suggestion
                    | _ -> None)

        let helpCommand =
            [ yield CliIdentity.programName; yield "help"; yield! Option.toList topic ]
            |> String.concat " "

        let help = message language (CliMessage.RunCommand helpCommand)
        let problems = errors |> List.map (line language topic >> TerminalText.data)
        String.concat "\n" (problems @ [ help ]) + "\n"

    let renderHost language arguments issue = render language arguments [ issue ]
