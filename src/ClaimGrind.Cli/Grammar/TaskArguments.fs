namespace ClaimGrind.Cli

open System
open System.Collections.Generic
open ClaimGrind.CommandLine
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Json

/// Argv acquires declared tokens; Core assembles and validates their meaning.
module internal TaskArguments =
    let private flag input =
        "--" + CommandGrammar.kebab (CommandGrammar.inputName input)

    let private target input = TaskInputId.Target input

    let mutation
        incomplete
        allocate
        kind
        (source: AttachmentSource option)
        (options: Dictionary<string, string option list>)
        operands
        (problems: ResizeArray<UsageError>)
        =
        let task = TaskId.token kind
        let declarations = CommandGrammar.inputs task
        let mutable remaining = operands

        let raw input =
            match source, input with
            | Some source, TaskInputId.Target InputTarget.AttachmentName -> Some source.Name
            | Some source, TaskInputId.Target InputTarget.AttachmentLength ->
                Some(source.Bytes.Length.ToString(Globalization.CultureInfo.InvariantCulture))
            | Some source, TaskInputId.Target InputTarget.AttachmentDigest ->
                Some(AttachmentDigest.value source.Digest)
            | _ ->
                match options.TryGetValue(flag input) with
                | true, values -> values |> List.tryHead |> Option.flatten
                | _ -> None

        let acquire input =
            match input.Argument, remaining with
            | CommandArgument.Operand, _ when
                input.Name = target (InputTarget.Field BusinessField.CaseReference)
                && CommandGrammar.selectsExistingCase task
                && options.ContainsKey(flag TaskInputId.CaseId)
                ->
                None
            | CommandArgument.Operand, value :: rest ->
                remaining <- rest
                Some value
            | CommandArgument.Operand, [] ->
                problems.Add(UsageError.MissingOperand(CommandGrammar.operandName input.Name))

                None
            | _ -> raw input.Name

        let normalize (input: CommandInput) value =
            match input.Atom with
            | CommandAtom.Choice choices ->
                choices
                |> List.tryFind (fun token -> value = token || value = CommandGrammar.kebab token)
                |> Option.defaultWith (fun () ->
                    problems.Add(
                        UsageError.InvalidChoice(
                            flag input.Name,
                            value,
                            choices |> List.map CommandGrammar.kebab
                        )
                    )

                    value)
            | _ -> value

        let values =
            declarations
            |> List.choose (fun input ->
                let acquired = acquire input

                let clear =
                    options.ContainsKey(
                        "--clear-" + CommandGrammar.kebab (CommandGrammar.inputName input.Name)
                    )

                if clear && acquired.IsSome then
                    problems.Add(UsageError.DuplicateOption(flag input.Name))

                if
                    acquired.IsNone
                    && input.Required
                    && input.Argument = CommandArgument.Named
                    && not clear
                    && not (input.Declaration.PairedWith |> Option.exists (raw >> Option.isSome))
                    && not (
                        incomplete
                        && (input.Declaration.Source = InputSource.ExpectedRevision
                            || input.Name = target InputTarget.ErasureReviewToken)
                    )
                then
                    problems.Add(UsageError.MissingOption(flag input.Name))

                if clear then
                    Some(input.Name, SubmissionValue.Clear)
                else
                    acquired
                    |> Option.map (fun raw ->
                        let value = normalize input raw

                        let scalar =
                            match input.Declaration.Atom with
                            | TaskAtom.Integer ->
                                let minimum, maximum =
                                    SubmissionDeclarations.integerBounds
                                        (TaskRouting.operationDeclaration kind)
                                        input.Name

                                match
                                    VerbOptions.integer (flag input.Name) minimum maximum value
                                with
                                | Ok number -> SubmissionValue.Integer number
                                | Error problem ->
                                    problems.Add problem
                                    SubmissionValue.Integer 0L
                            | TaskAtom.Boolean ->
                                match Boolean.TryParse value with
                                | true, value -> SubmissionValue.Boolean value
                                | _ ->
                                    problems.Add(
                                        UsageError.InvalidBoolean(flag input.Name, value)
                                    )

                                    SubmissionValue.Boolean false
                            | TaskAtom.Text -> SubmissionValue.Text value

                        input.Name, scalar))
            |> Map.ofList

        remaining |> List.iter (UsageError.ExtraOperand >> problems.Add)

        let text input =
            match Map.tryFind input values with
            | Some(SubmissionValue.Text value) -> Some value
            | _ -> None

        let uuid input =
            text input
            |> Option.bind (fun value ->
                match VerbOptions.uuid (flag input) value with
                | Ok id -> Some id
                | Error problem ->
                    problems.Add problem
                    None)

        let revision input =
            match Map.tryFind (target input) values with
            | Some(SubmissionValue.Integer value) -> Some value
            | _ -> None

        let selection () =
            uuid TaskInputId.CaseId |> ignore

            SubmissionAssembly.caseSelection values
            |> Result.defaultWith (fun _ ->
                if (text TaskInputId.CaseId).IsNone then
                    problems.Add(UsageError.InvalidValue(flag TaskInputId.CaseId, ""))

                CaseSelector.Reference "")

        let binding =
            SubmissionAssembly.draftBinding
                (TaskRouting.operationDeclaration kind)
                (selection ())
                revision
                (fun input -> uuid input)
                text

        let authored =
            declarations
            |> List.filter (fun input -> input.Declaration.Source = InputSource.Authored)
            |> List.choose (fun input ->
                Map.tryFind input.Name values |> Option.map (fun value -> input.Name, value))
            |> Map.ofList

        let authored =
            if CommandGrammar.selectsGrantScope task && options.ContainsKey "--installation" then
                Map.add
                    TaskInputId.Scope
                    (SubmissionValue.Text SubmissionDeclarations.installationScope)
                    authored
            else
                authored

        let authored =
            SubmissionAssembly.withDefaults (TaskRouting.operationDeclaration kind) authored

        let authored =
            CommandGrammar.collections task
            |> List.fold
                (fun values collection ->
                    let name = CommandGrammar.collectionFlag collection

                    let roles =
                        match options.TryGetValue name with
                        | true, values -> values |> List.rev |> List.choose id
                        | _ -> []

                    if roles.Length < collection.MinimumItems then
                        problems.Add(UsageError.MissingOption name)

                    let parseRow (value: string) =
                        let grantRow =
                            collection.Members
                            |> List.exists (fun input -> input.Input = TaskInputId.Scope)

                        let fields =
                            collection.Members
                            |> List.map (fun input ->
                                CommandGrammar.collectionMemberName collection input.Input, input)
                            |> Map.ofList

                        let denied reason =
                            problems.Add(UsageError.InvalidCollection(name, reason))
                            Map.empty

                        match
                            StrictJson.readClassified
                                8192
                                (System.Text.Encoding.UTF8.GetBytes value)
                        with
                        | Error failure ->
                            match failure.Kind with
                            | JsonFailureReason.NotJson
                            | JsonFailureReason.Bom
                            | JsonFailureReason.Encoding
                            | JsonFailureReason.Depth -> denied CollectionProblem.MalformedJson
                            | JsonFailureReason.DuplicateKey ->
                                denied CollectionProblem.DuplicateMember
                            | JsonFailureReason.TooLarge -> denied CollectionProblem.TooLarge
                            | JsonFailureReason.Number
                            | JsonFailureReason.Unicode
                            | JsonFailureReason.Schema -> denied CollectionProblem.InvalidMember
                        | Ok(JsonValue.Object values) ->
                            if values |> List.exists (fst >> fields.ContainsKey >> not) then
                                denied CollectionProblem.UnknownMember
                            else
                                let grant target =
                                    Some(TaskInputId.Scope, SubmissionValue.GrantScope target)

                                let admit (key, atom) =
                                    let field = fields[key]

                                    match field.Input, atom, field.Atom, field.Clearable with
                                    | TaskInputId.Scope, JsonValue.String "installation", _, _ ->
                                        grant AuthoredGrantScope.Installation
                                    | TaskInputId.Scope, _, _, _ -> None
                                    | input, JsonValue.String text, _, _ when
                                        input = SubmissionDeclarations.caseReferenceInput
                                        && grantRow
                                        ->
                                        grant (
                                            AuthoredGrantScope.Case(CaseSelector.Reference text)
                                        )
                                    | TaskInputId.CaseId, JsonValue.String text, _, _ when grantRow ->
                                        match Guid.TryParseExact(text, "D") with
                                        | true, id ->
                                            CaseId.create id
                                            |> Option.bind (
                                                CaseSelector.Id >> AuthoredGrantScope.Case >> grant
                                            )
                                        | _ -> None
                                    | _, JsonValue.String text, TaskAtom.Text, _ ->
                                        let choices =
                                            TaskChoiceId.ofInput field.Input
                                            |> Option.map TaskChoiceId.tokens
                                            |> Option.defaultValue []

                                        if choices.IsEmpty then
                                            Some(field.Input, SubmissionValue.Text text)
                                        else
                                            choices
                                            |> List.tryFind (fun choice ->
                                                CommandGrammar.kebab choice = text)
                                            |> Option.map (fun choice ->
                                                field.Input, SubmissionValue.Text choice)
                                    | _, JsonValue.Boolean flag, TaskAtom.Boolean, _ ->
                                        Some(field.Input, SubmissionValue.Boolean flag)
                                    | _, JsonValue.Integer number, TaskAtom.Integer, _ ->
                                        Some(field.Input, SubmissionValue.Integer number)
                                    | _, JsonValue.Null, _, true ->
                                        Some(field.Input, SubmissionValue.Clear)
                                    | _ -> None

                                let members = values |> List.choose admit
                                let mapped = Map.ofList members

                                if mapped.Count = values.Length then
                                    mapped
                                else
                                    denied CollectionProblem.InvalidMember
                        | Ok _ -> denied CollectionProblem.ExpectedObject

                    if roles.Length > collection.MaximumItems then
                        problems.Add(
                            UsageError.InvalidCollectionCount(
                                name,
                                collection.MinimumItems,
                                collection.MaximumItems
                            )
                        )

                    if
                        roles.Length > collection.MaximumItems
                        || (roles.IsEmpty && collection.MinimumItems = 0)
                    then
                        values
                    else
                        values
                        |> Map.add collection.Name (SubmissionValue.Rows(List.map parseRow roles)))
                authored

        let operation =
            match uuid (target InputTarget.OperationId) with
            | Some id -> Some id
            | None when incomplete -> None
            | None ->
                match Guid.TryParseExact(allocate (), "D") with
                | true, id -> Some id
                | _ -> invalidOp "Operation allocation must return a UUID."

        {
            SubmissionEnvelope.OperationId = operation
            Task = kind
            Binding = binding
            Inputs = authored
        }

    /// Offline encodings omit metadata that has not been acquired.
    let write (draft: SubmissionEnvelope<int64 option, Guid option>) =
        let selected target =
            "target", RequestCodecs.caseSelector.Write target

        let version revision =
            revision
            |> Option.map (fun value -> "expectedRevision", JsonValue.Integer value)
            |> Option.toList

        let id name value =
            value
            |> Option.map (fun (value: Guid) -> name, JsonValue.String(value.ToString("D")))
            |> Option.toList

        let binding =
            match draft.Binding with
            | OperationBinding.CaseNew revision -> version revision
            | OperationBinding.Case(target, revision, family) ->
                selected target
                :: (version revision
                    @ (family
                       |> Option.map (fun value -> "erasureReviewToken", JsonValue.String value)
                       |> Option.toList))
            | OperationBinding.Payment(target, payment) -> selected target :: id "paymentId" payment
            | OperationBinding.Work(target, revision) -> selected target :: version revision
            | OperationBinding.Note(target, note) -> selected target :: id "noteId" note
            | OperationBinding.Attachment(target, attachment) ->
                selected target :: id "attachmentId" attachment
            | OperationBinding.Party(target, current) ->
                selected target
                :: (current
                    |> Option.map (fun (party, revision) ->
                        id "partyId" (Some party) @ version revision)
                    |> Option.defaultValue [])
            | OperationBinding.Link(target, link) -> selected target :: id "linkId" link
            | OperationBinding.Reminder(target, current) ->
                selected target
                :: (current
                    |> Option.map (fun (reminder, revision) ->
                        id "reminderId" (Some reminder) @ version revision)
                    |> Option.defaultValue [])
            | OperationBinding.People(actor, revision) -> id "actorId" actor @ version revision

        JsonValue.Object(
            id "operationId" draft.OperationId
            @ [
                "task", JsonValue.String(TaskId.token draft.Task)
                "binding",
                JsonValue.Object(
                    ("kind",
                     JsonValue.String(
                         OperationSubmissionCodecs.bindingKind (
                             TaskRouting.operationDeclaration draft.Task
                         )
                     ))
                    :: binding
                )
                "inputs", OperationSubmissionCodecs.writeInputs draft.Task draft.Inputs
            ]
        )
