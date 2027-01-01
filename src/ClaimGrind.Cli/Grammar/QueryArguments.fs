namespace ClaimGrind.Cli

open System
open System.Collections.Generic
open System.Text
open ClaimGrind.CommandLine
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Json

/// Query and command arguments follow their declarations; the endpoint codec admits the typed request.
module internal QueryArguments =
    let referenceIssue flag value =
        let reason =
            if CaseReference.hasWrongCheckDigits value then
                "notice.caseReferenceCheckDigits"
            else
                "diagnostic.REFERENCE_FORMAT"

        UsageError.InvalidValueWithReason(flag, value, reason)

    let build
        entry
        allocate
        (options: Dictionary<string, string option list>)
        operands
        (problems: ResizeArray<UsageError>)
        =
        let declaration =
            EndpointDeclarations.find entry
            |> Option.defaultWith (fun () ->
                invalidArg (nameof entry) "An endpoint declaration is required.")

        let used = HashSet<string>()
        let mutable consumed = 0
        let supplied = ResizeArray<TaskInputId * string>()

        let flag input =
            "--" + CommandGrammar.kebab (CommandGrammar.inputName input)

        let acquire (input: CommandInput) =
            match input.Argument with
            | CommandArgument.Operand ->
                let value = List.tryItem consumed operands
                consumed <- consumed + 1

                if
                    value.IsNone
                    && input.Required
                    && not (
                        input.Name =
                            TaskInputId.Target(InputTarget.Field BusinessField.CaseReference)
                        && options.ContainsKey "--case-id"
                    )
                then
                    problems.Add(UsageError.MissingOperand(CommandGrammar.operandName input.Name))

                value |> Option.toList
            | CommandArgument.Named ->
                let name = flag input.Name
                used.Add name |> ignore

                let values =
                    match options.TryGetValue name with
                    | true, values -> values |> List.rev |> List.choose id
                    | _ -> []

                if values.IsEmpty && input.Required then
                    problems.Add(UsageError.MissingOption name)

                values
            | CommandArgument.Implicit -> []

        let choice name choices value =
            choices
            |> List.tryFind (fun token -> value = token || value = CommandGrammar.kebab token)
            |> Option.orElseWith (fun () ->
                problems.Add(
                    UsageError.InvalidChoice(
                        flag name,
                        value,
                        choices |> List.map CommandGrammar.kebab
                    )
                )

                None)

        let uuid name value =
            match VerbOptions.uuid (flag name) value with
            | Ok id -> Some id
            | Error problem ->
                problems.Add problem
                None

        let scalar (input: CommandInput) value =
            let name = input.Name

            match input.Atom with
            | CommandAtom.Choice choices -> choice name choices value |> Option.map JsonValue.String
            | CommandAtom.Boolean ->
                match value with
                | "true" -> Some(JsonValue.Boolean true)
                | "false" -> Some(JsonValue.Boolean false)
                | _ ->
                    problems.Add(UsageError.InvalidBoolean(flag name, value))
                    None
            | CommandAtom.Integer ->
                let maximum =
                    declaration.Page
                    |> Option.map _.MaximumLimit
                    |> Option.defaultValue Paging.MaximumPageSize

                match VerbOptions.integer (flag name) 1L (int64 maximum) value with
                | Ok number -> Some(JsonValue.Integer number)
                | Error problem ->
                    problems.Add problem
                    None
            | CommandAtom.Text ->
                match name with
                | TaskInputId.CaseId ->
                    uuid name value
                    |> Option.map (fun id ->
                        RequestCodecs.caseSelector.Write(
                            CaseSelector.Id(CaseId.create id |> Option.get)
                        ))
                | TaskInputId.Target(InputTarget.Field BusinessField.CaseReference) ->
                    match CaseReference.parse value with
                    | Ok _ -> Some(RequestCodecs.caseSelector.Write(CaseSelector.Reference value))
                    | Error _ ->
                        let label =
                            if input.Argument = CommandArgument.Operand then
                                CommandGrammar.operandName name
                            else
                                flag name

                        problems.Add(referenceIssue label value)

                        None
                | TaskInputId.ActorId
                | TaskInputId.ResponsibleActorFilter
                | TaskInputId.DisclosureCaseId
                | TaskInputId.Target(InputTarget.OperationId | InputTarget.ReminderId) ->
                    uuid name value |> Option.map Codec.uuid.Write
                | TaskInputId.CountCases
                | TaskInputId.CountReminders ->
                    match
                        StrictJson.read Limits.MaximumRequestBytes (Encoding.UTF8.GetBytes value)
                    with
                    | Ok(JsonValue.Object _ as selection) -> Some selection
                    | _ ->
                        problems.Add(UsageError.InvalidValue(flag name, value))
                        None
                | TaskInputId.Target InputTarget.Cursor ->
                    let maximum =
                        declaration.Page
                        |> Option.map _.MaximumCursorCharacters
                        |> Option.defaultValue Paging.MaximumActorCursorCharacters

                    match (Codec.boundedText 1 maximum).Read "$" (JsonValue.String value) with
                    | Ok value -> Some(JsonValue.String value)
                    | Error _ ->
                        problems.Add(UsageError.InvalidValue(flag name, value))
                        None
                | TaskInputId.Target InputTarget.DirectorySearch ->
                    match
                        (Codec.boundedText 1 DirectorySearchText.MaximumCharacters).Read
                            "$"
                            (JsonValue.String value)
                    with
                    | Ok value -> Some(JsonValue.String value)
                    | Error _ ->
                        problems.Add(UsageError.InvalidValue(flag name, value))
                        None
                | _ -> Some(JsonValue.String value)
            | CommandAtom.Choices _ -> invalidOp "Multiple choices are acquired together."

        let members =
            CommandGrammar.inputs entry
            |> List.choose (fun input ->
                let values = acquire input
                values |> List.iter (fun value -> supplied.Add(input.Name, value))

                let value =
                    match input.Atom with
                    | CommandAtom.Choices choices when not values.IsEmpty ->
                        values
                        |> List.choose (choice input.Name choices)
                        |> List.distinct
                        |> List.map JsonValue.String
                        |> JsonValue.Array
                        |> Some
                    | _ -> values |> List.tryHead |> Option.bind (scalar input)

                value
                |> Option.map (fun value ->
                    (if input.Name = TaskInputId.CaseId then
                         "target"
                     else
                         EndpointInputs.memberName declaration input.Name),
                    value))

        if (members |> List.filter (fun (name, _) -> name = "target") |> List.length) > 1 then
            problems.Add(UsageError.DuplicateOption "--case-id")

        let members =
            if CommandGrammar.terminatesSessions entry then
                let operation = TaskInputId.Target InputTarget.OperationId
                let authored = supplied |> Seq.exists (fun (input, _) -> input = operation)
                let settlement = EndpointInputs.memberName declaration TaskInputId.SettleOnly
                let settling = List.contains (settlement, JsonValue.Boolean true) members

                if settling && not authored then
                    problems.Add(UsageError.MissingOperand "OPERATION-ID")

                if
                    (authored || settling || options.ContainsKey "--dry-run")
                    && not (options.ContainsKey "--installation-id")
                then
                    problems.Add(UsageError.MissingOption "--installation-id")

                if authored || problems.Count > 0 then
                    members
                else
                    members
                    @ [
                        EndpointInputs.memberName declaration operation,
                        JsonValue.String(allocate ())
                    ]
            else
                members

        let members =
            match declaration.Page with
            | Some page when
                not (members |> List.exists (fun (name, _) -> name = WireMembers.Limit))
                ->
                members @ [ WireMembers.Limit, JsonValue.Integer(int64 page.DefaultLimit) ]
            | _ -> members

        operands
        |> List.skip (min consumed operands.Length)
        |> List.iter (UsageError.ExtraOperand >> problems.Add)

        for name in options.Keys do
            if not (used.Contains name || List.contains name CommandGrammar.specialFlags) then
                problems.Add(UsageError.NotApplicable(name, declaration.Id))

        if problems.Count > 0 then
            None
        else
            let route =
                Api.tryFind declaration.Id
                |> Option.defaultWith (fun () -> invalidOp "The declared endpoint is unavailable.")

            match route.ReadInput(JsonValue.Object members) with
            | Ok input -> Some input
            | Error problem ->
                let argument =
                    supplied
                    |> Seq.tryFind (fun (input, _) ->
                        problem.Path.StartsWith(
                            "$." + EndpointInputs.memberName declaration input,
                            StringComparison.Ordinal
                        ))

                match argument with
                | Some((TaskInputId.CaseDate _ | TaskInputId.DisclosureFromDate | TaskInputId.DisclosureThroughDate) as input,
                       value) ->
                    problems.Add(
                        UsageError.InvalidValueWithReason(
                            flag input,
                            value,
                            "diagnostic.CALENDAR_DATE_REQUIRED"
                        )
                    )
                | Some(input, value) -> problems.Add(UsageError.InvalidValue(flag input, value))
                | None ->
                    problems.Add(
                        UsageError.InvalidValue("command", ProblemReason.text problem.Reason)
                    )

                None
