namespace ClaimGrind.Cli

open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open System
open System.Text.RegularExpressions

[<RequireQualifiedAccess>]
type CommandArgument =
    | Named
    | Operand
    | Implicit

[<RequireQualifiedAccess>]
type CommandAtom =
    | Text
    | Integer
    | Boolean
    | Choice of string list
    | Choices of string list

type CommandInput =
    {
        Name: TaskInputId
        Atom: CommandAtom
        Argument: CommandArgument
        Declaration: TaskInputDeclaration
        Required: bool
        LabelId: string
    }

type CommandCollection =
    {
        Collection: TaskCollectionId
        Name: TaskInputId
        LabelId: string
        MinimumItems: int
        MaximumItems: int
        Members: TaskInputDeclaration list
        RowConstraints: TaskRowConstraint list
    }

type CommandOptionGrammar =
    {
        Known: string list
        Available: string list
        Switches: string list
        Repeated: string list
    }

module CommandGrammar =
    let private operationHas property operation =
        TaskRouting.act operation
        |> Option.exists (TaskRouting.operationDeclaration >> property)

    let internal attachmentTransfer =
        operationHas (fun declaration -> declaration.Target = ActSubject.Attachment)

    let internal uploadsFile =
        operationHas (fun declaration -> declaration.Execution = TaskExecution.AttachmentUpload)

    let private binaryOperations =
        [ (EndpointDeclarations.attachmentRead AttachmentRead.Download).Id ]

    let operations =
        TaskDeclarations.all
        |> List.filter (fun declaration -> declaration.Kind <> ClientTaskKind.Binary)
        |> List.map _.Id

    let verbs = operations @ binaryOperations

    let kebab (value: string) =
        Regex.Replace(value, "([a-z0-9])([A-Z])", "$1-$2").Replace('_', '-').ToLowerInvariant()

    // This flat input-name table has no nested decisions; canonical flag names have one owner.
    let inputName =
        function
        | TaskInputId.Target InputTarget.NoteText -> "text"
        | TaskInputId.Target InputTarget.DirectorySearch -> "text"
        | TaskInputId.Target InputTarget.PrincipalKind -> "principalKind"
        | TaskInputId.Target InputTarget.PrincipalIssuer -> "issuer"
        | TaskInputId.Target InputTarget.PrincipalSubject -> "subject"
        | TaskInputId.Target InputTarget.ProfileDisplayName -> "name"
        | TaskInputId.Target InputTarget.ProfileContact -> "contact"
        | TaskInputId.Target InputTarget.ProfileDigestEmail -> "digestEmail"
        | TaskInputId.CaseView
        | TaskInputId.ReminderView -> "view"
        | TaskInputId.ResponsibleActorFilter -> "responsibleActor"
        | TaskInputId.RoleFilter -> "role"
        | TaskInputId.DisclosureCaseId -> "caseId"
        | TaskInputId.DisclosureCaseReference -> "caseReference"
        | TaskInputId.DisclosureFromDate -> "fromDate"
        | TaskInputId.DisclosureThroughDate -> "throughDate"
        | TaskInputId.DisclosureKind -> "kind"
        | TaskInputId.DisclosureFrom -> "from"
        | TaskInputId.DisclosureUntil -> "until"
        | TaskInputId.ReminderDue -> "due"
        | TaskInputId.DeadlineOutcomeFilter -> "deadline-outcome"
        | TaskInputId.ReminderKindFilter
        | TaskInputId.Target InputTarget.ReminderPlanKind -> "kind"
        | TaskInputId.Target InputTarget.ReminderDoneOn -> "done-on"
        | TaskInputId.ReminderState -> "state"
        | TaskInputId.Target InputTarget.ReminderAction -> "action"
        | TaskInputId.Target InputTarget.ReminderDueDate -> "due"
        | TaskInputId.TimelineFilter -> "filter"
        | input -> TaskInputId.key input

    /// The one display name of an operand, in usage lines, help and usage errors (X6).
    let operandName =
        function
        | TaskInputId.ActorId -> "ACCOUNT-ID"
        | input -> (kebab (inputName input)).ToUpperInvariant()

    let caseReferenceOperand =
        operandName (TaskInputId.Target(InputTarget.Field BusinessField.CaseReference))

    let words (entry: string) =
        match entry with
        | "reminder.create" -> [ "reminder"; "add" ]
        | _ -> entry.Split('.') |> Array.map kebab |> List.ofArray

    let formats operation =
        if EndpointDeclarations.find operation |> Option.exists _.Csv then
            [ "text"; "json"; "csv" ]
        else
            [ "text"; "json" ]

    let private globals operation =
        [
            "--format", false, formats operation
            "--language", true, LocalizationPolicy.languages
            "--display-locale", true, LocalizationPolicy.displayLocales
            "--dry-run", false, []
            "--details", false, []
            "--actions", false, []
        ]

    let renderingOptions =
        globals ""
        |> List.choose (fun (flag, forBinary, choices) ->
            if forBinary then Some(flag, choices) else None)

    let globalOptions operation =
        let binary = List.contains operation binaryOperations

        globals operation
        |> List.choose (fun (flag, forBinary, choices) ->
            if binary && not forBinary then
                None
            else
                Some(flag, String.concat "|" choices))

    let internal normalizeGlobalPrefix arguments =
        let declarations = globals ""
        let names = declarations |> List.map (fun (flag, _, _) -> flag)

        let switches =
            declarations
            |> List.choose (fun (flag, _, choices) -> if choices.IsEmpty then Some flag else None)

        let rec take prefix =
            function
            | token :: rest as arguments ->
                match VerbOptions.classify switches (token :: List.truncate 1 rest) with
                | VerbOptions.Argument.Option(name, value) :: _ when List.contains name names ->
                    match value, rest with
                    | VerbOptions.OptionValue.Supplied _, supplied :: tail ->
                        take (supplied :: token :: prefix) tail
                    | _ -> take (token :: prefix) rest
                | _ -> VerbOptions.insertOptions (List.rev prefix) arguments
            | [] -> List.rev prefix

        take [] arguments

    let tryBinaryRead arguments =
        let arguments = normalizeGlobalPrefix arguments

        binaryOperations
        |> List.tryFind (fun operation ->
            let path = words operation
            List.truncate path.Length arguments = path)

    /// Prefer the complete command when one command is also a prefix of another.
    let tryOperation arguments =
        let arguments = normalizeGlobalPrefix arguments

        operations
        |> List.sortByDescending (words >> List.length)
        |> List.tryFind (fun operation ->
            let path = words operation
            List.truncate path.Length arguments = path)

    /// One argument spelling works in the interactive shell and the documented POSIX examples.
    let quoteArgument (value: string) =
        if Regex.IsMatch(value, "^[A-Za-z0-9._-]+$") then
            value
        else
            "'" + value.Replace("'", "'\\''") + "'"

    let commandText operation =
        CliIdentity.programName + " " + String.concat " " (words operation)

    let needsValue (input: TaskInputDeclaration) =
        input.Mode = TaskInputMode.Required && input.DefaultText.IsNone

    let terminatesSessions operation =
        Api.tryFind operation |> Option.exists Api.terminatesSessions

    let private declaredInputs operation =
        (TaskDeclarations.describe operation).Inputs
        |> List.collect (fun declaration ->
            match declaration.Input with
            | TaskInputId.Target InputTarget.LinkTarget ->
                [ InputTarget.LinkTargetReference; InputTarget.LinkTargetId ]
                |> List.map (
                    TaskInputId.Target >> TaskInputDeclaration.create TaskInputMode.Optional
                )
            | _ -> [ declaration ])
        |> List.map (fun declaration ->
            let name = declaration.Input

            let fixedRevision =
                declaration.Source = InputSource.ExpectedRevision
                && TaskRouting.creates operation

            let required =
                needsValue declaration
                && not (
                    declaration.Source = InputSource.OperationIdentity
                    && (TaskRouting.act operation).IsSome
                )
                && not (
                    name = TaskInputId.Target InputTarget.OperationId
                    && terminatesSessions operation
                )
                && not fixedRevision
                && (match name with
                    | TaskInputId.Target(InputTarget.Group _) -> false
                    | _ -> true)

            let argument =
                match name with
                | _ when fixedRevision -> CommandArgument.Implicit
                | TaskInputId.Scope -> CommandArgument.Implicit
                | TaskInputId.Target(InputTarget.Field BusinessField.CaseReference) when required ->
                    CommandArgument.Operand
                | TaskInputId.Target InputTarget.OperationId when
                    declaration.Source = InputSource.Authored
                    ->
                    CommandArgument.Operand
                | TaskInputId.ActorId
                | TaskInputId.Target InputTarget.AttachmentId when required ->
                    CommandArgument.Operand
                | TaskInputId.Target(InputTarget.AttachmentName | InputTarget.AttachmentLength | InputTarget.AttachmentDigest) ->
                    CommandArgument.Implicit
                | _ -> CommandArgument.Named

            let atom =
                match TaskChoiceId.ofInput name with
                | Some choice ->
                    if declaration.Multiple then
                        CommandAtom.Choices(TaskChoiceId.tokens choice)
                    else
                        CommandAtom.Choice(TaskChoiceId.tokens choice)
                | None when
                    declaration.Source = InputSource.ExpectedRevision
                    || name = TaskInputId.Target InputTarget.Limit
                    ->
                    CommandAtom.Integer
                | None when declaration.Atom = TaskAtom.Boolean -> CommandAtom.Boolean
                | None -> CommandAtom.Text

            {
                Name = name
                Atom = atom
                Argument = argument
                Declaration = declaration
                Required = required
                LabelId = TaskInputPresentation.messageKey name "label"
            })

    /// ID selection is an argv alternative to an existing-case reference, never a new case reference.
    let selectsExistingCase operation =
        let declaration = TaskDeclarations.describe operation

        declaration.Inputs
        |> List.exists (fun input ->
            input.Input = TaskInputId.Target(InputTarget.Field BusinessField.CaseReference)
            && (input.Source = InputSource.Binding
                || declaration.Kind = ClientTaskKind.Query
                || declaration.Kind = ClientTaskKind.Binary))

    let inputs operation =
        let inputs = declaredInputs operation

        if
            selectsExistingCase operation
            && not (inputs |> List.exists (fun input -> input.Name = TaskInputId.CaseId))
        then
            let declaration =
                TaskInputDeclaration.create TaskInputMode.Optional TaskInputId.CaseId

            inputs
            @ [
                {
                    Name = TaskInputId.CaseId
                    Atom = CommandAtom.Text
                    Argument = CommandArgument.Named
                    Declaration =
                        { declaration with
                            Source = InputSource.Binding
                        }
                    Required = false
                    LabelId = TaskInputPresentation.messageKey TaskInputId.CaseId "label"
                }
            ]
        else
            inputs

    let collections operation =
        (TaskDeclarations.describe operation).Collections
        |> List.map (fun item ->
            let input = TaskCollectionId.input item.Collection

            {
                Collection = item.Collection
                Name = input
                LabelId = TaskInputPresentation.messageKey input "label"
                MinimumItems = item.MinimumRows
                MaximumItems = TaskCollectionId.maximumRows item.Collection
                Members = item.Inputs
                RowConstraints = item.RowConstraints
            })

    let collectionFlag (definition: CommandCollection) =
        match definition.Collection with
        | TaskCollectionId.Parties -> "--party"
        | TaskCollectionId.PeopleGrants -> "--grant"

    let collectionPlaceholder (_: CommandCollection) = "JSON"

    let collectionMemberName (collection: CommandCollection) input =
        let key = TaskInputId.key input

        if
            collection.Collection = TaskCollectionId.Parties
            && key.Length > "party".Length
            && key.StartsWith("party", System.StringComparison.Ordinal)
        then
            let memberName = key.Substring("party".Length)
            memberName[..0].ToLowerInvariant() + memberName[1..]
        elif input = SubmissionDeclarations.caseReferenceInput then
            "case"
        else
            key

    let families = operations |> List.map (words >> List.head) |> List.distinct

    let supportsAll operation =
        EndpointDeclarations.find operation |> Option.exists _.Paged

    let commandOptions operation =
        let binary = List.contains operation binaryOperations

        [
            if binary then
                "--output", "PATH", CliMessage.OutputOption
            else
                if terminatesSessions operation then
                    "--installation-id", "UUID", CliMessage.InstallationIdOption

                if TaskRouting.requiresExactConfirmation operation then
                    let value =
                        if operationHas _.RequiresErasureReview operation then
                            caseReferenceOperand
                        else
                            "TARGET"

                    "--confirm", value, CliMessage.ConfirmOption

                if operationHas _.RequiresErasureReview operation then
                    "--erasure-review-token-file", "PATH", CliMessage.ErasureTokenFileOption

                if attachmentTransfer operation then
                    "--confirm", "yes", CliMessage.ConfirmOption

                if uploadsFile operation then
                    "--file", "PATH", CliMessage.FileOption

                if (TaskRouting.act operation).IsSome then
                    "--preview", "", CliMessage.PreviewOption

                if supportsAll operation then
                    "--all", "", CliMessage.AllOption
        ]

    let private availableSpecialOptions operation =
        globalOptions operation
        @ (commandOptions operation |> List.map (fun (flag, value, _) -> flag, value))

    let specialFlags =
        verbs |> List.collect (availableSpecialOptions >> List.map fst) |> List.distinct

    let specialSwitches =
        verbs
        |> List.collect (
            availableSpecialOptions
            >> List.choose (fun (flag, value) -> if value = "" then Some flag else None)
        )
        |> List.distinct

    let plainTextInputs operation =
        inputs operation
        |> List.choose (fun input ->
            match TaskInputPresentation.scalar input.Name with
            | Some(ScalarRule.PlainText constraints) -> Some(input, constraints)
            | _ -> None)

    let canClear (_operation: string) (input: CommandInput) = input.Declaration.Clearable

    /// Source acquisition and option lexing share the same interface-owned arity.
    let textSourceSuffixes = [ "-file"; "-stdin"; "-editor" ]
    let sourceHasOperand suffix = suffix = "-file"

    /// The outer executable sees source switches before text acquisition expands them.
    let textSourceSwitches operation =
        plainTextInputs operation
        |> List.collect (fun (input, _) ->
            textSourceSuffixes
            |> List.filter (sourceHasOperand >> not)
            |> List.map (fun suffix -> "--" + kebab (inputName input.Name) + suffix))

    let selectsGrantScope operation =
        inputs operation |> List.exists (fun input -> input.Name = TaskInputId.Scope)

    let optionGrammar operation =
        let flag input = "--" + kebab (inputName input)

        let named =
            inputs operation
            |> List.filter (fun input -> input.Argument = CommandArgument.Named)

        let clears =
            named
            |> List.choose (fun input ->
                if canClear operation input then
                    Some("--clear-" + kebab (inputName input.Name))
                else
                    None)

        let rows = collections operation |> List.map collectionFlag

        let scopeSwitch =
            if selectsGrantScope operation then
                [ "--installation" ]
            else
                []

        let flags =
            (named |> List.map (fun input -> flag input.Name)) @ clears @ rows @ scopeSwitch

        {
            Known = specialFlags @ flags
            Available = (availableSpecialOptions operation |> List.map fst) @ flags
            Switches = specialSwitches @ clears @ scopeSwitch
            Repeated =
                (named
                 |> List.choose (fun input ->
                     match input.Atom with
                     | CommandAtom.Choices _ -> Some(flag input.Name)
                     | _ -> None))
                @ rows
        }

    type private SynopsisMode =
        | Execute
        | DryRun
        | Preview
        | Interactive

    let private synopsisFor mode (operation: string) =
        let erasure = operationHas _.RequiresErasureReview operation
        let tokenInput = TaskInputId.Target InputTarget.ErasureReviewToken

        let placeholder =
            function
            | CommandAtom.Text -> "VALUE"
            | CommandAtom.Integer -> "N"
            | CommandAtom.Boolean -> "true|false"
            | CommandAtom.Choice choices -> choices |> List.map kebab |> String.concat "|"
            | CommandAtom.Choices choices -> choices |> List.map kebab |> String.concat "|"

        let declarations = inputs operation

        let positional =
            declarations
            |> List.filter (fun input -> input.Argument = CommandArgument.Operand)

        let positionalCaseAlternative =
            match positional with
            | input :: _ ->
                input.Name = TaskInputId.Target(InputTarget.Field BusinessField.CaseReference)
                && selectsExistingCase operation
            | _ -> false

        let relatedFlags =
            declarations
            |> List.filter (fun input ->
                match input.Name with
                | TaskInputId.Target(InputTarget.LinkTargetReference | InputTarget.LinkTargetId) ->
                    true
                | _ -> false)

        let named =
            declarations
            |> List.filter (fun input ->
                input.Argument = CommandArgument.Named
                && not (erasure && input.Name = tokenInput)
                && not (input.Name = TaskInputId.CaseId && positionalCaseAlternative)
                && not (List.contains input relatedFlags)
                && not (
                    selectsGrantScope operation
                    && List.contains
                        input.Name
                        [ TaskInputId.CaseId; SubmissionDeclarations.caseReferenceInput ]
                ))

        let namedIds = named |> List.map _.Name |> Set.ofList

        // A pair points to its second member. Grouping by that member preserves declaration order.
        let groups =
            named
            |> List.groupBy (fun input ->
                input.Declaration.PairedWith
                |> Option.filter (fun peer -> Set.contains peer namedIds)
                |> Option.defaultValue input.Name)
            |> List.map snd

        let required input =
            input.Required
            && not (mode <> Execute && input.Declaration.Source = InputSource.ExpectedRevision)

        let clearFlag (input: CommandInput) =
            "--clear-" + kebab (inputName input.Name)

        let clearTogether group =
            List.length group > 1
            && not (List.exists required group)
            && List.forall (canClear operation) group

        let pairedClears =
            groups
            |> List.filter clearTogether
            |> List.collect (List.map _.Name)
            |> Set.ofList

        let arguments =
            groups
            |> List.map (fun group ->
                let values =
                    group
                    |> List.map (fun input ->
                        let suffix = placeholder input.Atom

                        "--"
                        + kebab (inputName input.Name)
                        + (if suffix = "" then "" else " " + suffix))
                    |> String.concat " "

                let syntax =
                    if List.exists required group then
                        values
                    elif clearTogether group then
                        "["
                        + values
                        + " | "
                        + (group |> List.map clearFlag |> String.concat " ")
                        + "]"
                    else
                        "[" + values + "]"

                match group with
                | [ { Atom = CommandAtom.Choices _ } ] -> syntax + "..."
                | _ -> syntax)


        let textSources =
            plainTextInputs operation
            |> List.map (fun (input, _) ->
                let flag = "--" + kebab (inputName input.Name)

                textSourceSuffixes
                |> List.map (fun suffix ->
                    flag + suffix + (if sourceHasOperand suffix then " PATH" else ""))
                |> String.concat " | "
                |> fun choices -> "[" + choices + "]")

        let clears =
            declarations
            |> List.choose (fun input ->
                if canClear operation input && not (Set.contains input.Name pairedClears) then
                    Some("[" + clearFlag input + "]")
                else
                    None)

        let options =
            commandOptions operation
            |> List.filter (fun (flag, _, _) ->
                not (
                    erasure
                    && (flag = "--preview"
                        || flag = "--erasure-review-token-file"
                        || (flag = "--confirm" && mode <> Execute))
                ))
            |> List.map (fun (flag, value, _) ->
                let text = flag + (if value = "" then "" else " " + value)

                if
                    flag = "--file"
                    || flag = "--output"
                    || (flag = "--confirm" && mode = Execute && not (attachmentTransfer operation))
                then
                    text
                else
                    "[" + text + "]")

        let repeated =
            collections operation
            |> List.map (fun definition ->
                let syntax = collectionFlag definition + " " + collectionPlaceholder definition

                (if definition.MinimumItems > 0 then
                     syntax
                 else
                     "[" + syntax + "]")
                + "...")

        let operands = positional |> List.map (fun input -> operandName input.Name)

        let operands =
            match operands with
            | [] -> []
            | _ :: rest when positionalCaseAlternative ->
                $"(--case-id UUID | [--] {caseReferenceOperand})" :: rest
            | values -> "[--]" :: values

        let modes =
            match mode with
            | Execute when erasure ->
                [ "(--erasure-review-token VALUE | --erasure-review-token-file PATH)" ]
            | Preview -> [ "--preview" ]
            | Interactive -> [ "--format text" ]
            | _ -> []

        String.concat
            " "
            (words operation
             @ (if selectsGrantScope operation then
                    [
                        $"(--installation | --case-id UUID | --case-reference {caseReferenceOperand})"
                    ]
                else
                    [])
             @ (if relatedFlags.IsEmpty then
                    []
                else
                    [
                        $"(--related-case-reference {caseReferenceOperand} | --related-case-id UUID)"
                    ])
             @ arguments
             @ repeated
             @ textSources
             @ clears
             @ modes
             @ options
             @ operands)

    let synopsisForDraft draft operation =
        synopsisFor (if draft then DryRun else Execute) operation

    let synopsis operation = synopsisFor Execute operation

    let reviewSynopses operation =
        if operationHas _.RequiresErasureReview operation then
            Some(synopsisFor Preview operation, synopsisFor Interactive operation)
        else
            None
