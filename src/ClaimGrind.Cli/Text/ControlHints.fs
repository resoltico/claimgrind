namespace ClaimGrind.Cli

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.Json

/// Command spelling and quoting belong to the terminal; selection and availability are supplied.
module internal ControlHints =
    let private flag input =
        "--" + CommandGrammar.kebab (CommandGrammar.inputName input)

    let private target input = TaskInputId.Target input
    let private reference = target (InputTarget.Field BusinessField.CaseReference)

    let private argument value =
        // An unsafe terminal scalar is represented by an explicit acquisition placeholder.
        (if TerminalText.data value = value then value else "<value>")
        |> CommandGrammar.quoteArgument

    let private atom =
        function
        | InputValue.Text value -> value
        | InputValue.Integer value -> string value
        | InputValue.Boolean value -> if value then "true" else "false"
        | InputValue.Null -> "<clear>"
        | InputValue.GrantScope GrantTarget.Installation -> "INSTALLATION"
        | InputValue.RelatedCase selected
        | InputValue.GrantScope(GrantTarget.Case selected) ->
            match selected with
            | ValidatedCaseSelector.Id id -> CaseId.format id
            | ValidatedCaseSelector.Reference reference -> CaseReference.format reference

    let private selection =
        function
        | CaseSelector.Id id -> [ TaskInputId.CaseId, CaseId.format id ]
        | CaseSelector.Reference value -> [ reference, value ]

    let private version input value = target input, Revision.format value

    let private binding =
        function
        | Binding.CaseNew _ -> []
        | Binding.Case(value, revision) ->
            selection value @ [ version InputTarget.ExpectedRevision revision ]
        | Binding.PaymentNew value -> selection value
        | Binding.CasePayment(value, payment) ->
            selection value @ [ target InputTarget.PaymentId, OperationId.format payment ]
        | Binding.CaseErase(value, revision, ErasureReview.Token _) ->
            selection value @ [ version InputTarget.ExpectedRevision revision ]
        | Binding.CaseErase(_, _, ErasureReview.Accepted _) -> []
        | Binding.Work(value, revision) ->
            selection value @ [ version InputTarget.ExpectedWorkRevision revision ]
        | Binding.PartyNew value
        | Binding.AttachmentNew value
        | Binding.NoteNew value
        | Binding.LinkNew value
        | Binding.ReminderNew value -> selection value
        | Binding.Attachment(value, id) ->
            selection value @ [ target InputTarget.AttachmentId, AttachmentId.format id ]
        | Binding.Note(value, id) ->
            selection value @ [ target InputTarget.NoteId, NoteId.format id ]
        | Binding.Party(value, id, revision) ->
            selection value
            @ [
                target InputTarget.PartyId, PartyId.format id
                version InputTarget.ExpectedPartyRevision revision
            ]
        | Binding.Link(value, id) ->
            selection value @ [ target InputTarget.LinkId, LinkId.format id ]
        | Binding.Reminder(value, id, revision) ->
            selection value
            @ [
                target InputTarget.ReminderId, ReminderId.format id
                version InputTarget.ExpectedReminderRevision revision
            ]
        | Binding.PeopleNew _ -> []
        | Binding.People(id, revision) ->
            [
                TaskInputId.ActorId, ActorId.format id
                version InputTarget.ExpectedRevision revision
            ]

    let private command task values suffix =
        let values =
            values
            |> List.groupBy fst
            |> List.map (fun (key, values) -> key, List.map snd values)
            |> Map.ofList

        let inputs = CommandGrammar.inputs task

        let values =
            inputs
            |> List.fold
                (fun values input ->
                    if
                        input.Required
                        && input.Name <> target InputTarget.ErasureReviewToken
                        && not (Map.containsKey input.Name values)
                        && not (
                            input.Name = reference && Map.containsKey TaskInputId.CaseId values
                        )
                    then
                        Map.add
                            input.Name
                            [
                                "<"
                                + CommandGrammar.kebab (CommandGrammar.inputName input.Name)
                                + ">"
                            ]
                            values
                    else
                        values)
                values

        let acquire (input: CommandInput) =
            Map.tryFind input.Name values |> Option.defaultValue []

        let operands =
            inputs
            |> List.filter (fun input -> input.Argument = CommandArgument.Operand)
            |> List.collect acquire

        let named =
            inputs
            |> List.filter (fun input -> input.Argument = CommandArgument.Named)
            |> List.collect (fun input ->
                acquire input |> List.map (fun value -> flag input.Name + "=" + argument value))

        let rows =
            CommandGrammar.collections task
            |> List.collect (fun collection ->
                Map.tryFind collection.Name values
                |> Option.defaultValue []
                |> List.map (fun row ->
                    CommandGrammar.collectionFlag collection + "=" + argument row))

        let operands =
            (if
                 operands
                 |> List.exists (fun value ->
                     value.StartsWith("-", System.StringComparison.Ordinal))
             then
                 [ "--" ]
             else
                 [])
            @ (operands |> List.map argument)

        let scope =
            if
                Map.tryFind TaskInputId.Scope values =
                    Some [ SubmissionDeclarations.installationScope ]
            then
                [ "--installation" ]
            else
                []

        String.concat
            " "
            (CommandGrammar.commandText task :: named @ rows @ scope @ suffix @ operands)

    let private adviceText (rendering: RenderingContext) (advice: HumanAdvice) =
        advice.Message.Arguments
        |> Map.map (fun _ -> TextDescriptorValue.argument rendering)
        |> MessageCatalogs.render rendering.Language advice.Message.MessageId

    let private actionText labelCommands (rendering: RenderingContext) (value: Affordance) =
        let task = TaskId.token value.Task
        let label = ReplyTextFormat.label rendering value.LabelId

        match value.Blocked with
        | Some _ when not labelCommands -> []
        | Some advice -> [ label + ": " + adviceText rendering advice ]
        | None ->
            let values, suffix =
                match value.Control with
                | ActionControl.Operation bound ->
                    let fixedValues =
                        value.Seeds
                        |> SubmissionAssembly.fixedInputs
                            (TaskRouting.operationDeclaration value.Task)
                            value.Editable
                        |> Map.toList
                        |> List.map (fun (key, value) ->
                            let declared =
                                (TaskDeclarations.describe task).Inputs
                                |> List.tryFind (fun input -> input.Input = key)

                            let privateText =
                                declared
                                |> Option.exists (fun input ->
                                    input.Retention = InputRetention.Erasable
                                    && (match key with
                                        | TaskInputId.Target(InputTarget.Field field) ->
                                            match FieldPresentation.descriptor field with
                                            | ScalarRule.Text _
                                            | ScalarRule.PlainText _ -> true
                                            | _ -> false
                                        | _ -> input.Atom = TaskAtom.Text))

                            key,
                            if privateText then
                                "<" + CommandGrammar.inputName key + ">"
                            else
                                atom value)

                    let editable =
                        value.Editable
                        |> List.choose (fun input ->
                            (TaskDeclarations.describe task).Inputs
                            |> List.tryFind (fun item ->
                                item.Input = input
                                && (item.Mode = TaskInputMode.Required
                                    || item.Mode = TaskInputMode.Update
                                    || item.Input = target InputTarget.PartyName
                                    || item.Input = target InputTarget.LinkTarget))
                            |> Option.map (fun _ ->
                                if input = target InputTarget.LinkTarget then
                                    target InputTarget.LinkTargetReference,
                                    "<related-case-reference>"
                                else
                                    input, "<" + CommandGrammar.inputName input + ">"))

                    let rows =
                        CommandGrammar.collections task
                        |> List.filter (fun collection ->
                            List.contains collection.Name value.Editable)
                        |> List.collect (fun collection ->
                            List.replicate
                                collection.MinimumItems
                                (collection.Name,
                                 "<" + CommandGrammar.collectionPlaceholder collection + ">"))

                    let suffix =
                        [
                            "--preview"
                            if CommandGrammar.uploadsFile task then
                                "--file PATH"
                        ]

                    binding bound @ fixedValues @ editable @ rows, suffix
                | ActionControl.Command(CommandRequest.DismissAccessRequest principal) ->
                    let principal = PrincipalKey.toInput principal

                    [
                        target InputTarget.PrincipalKind,
                        Vocabulary.token PrincipalKind.vocabulary principal.Kind
                        target InputTarget.PrincipalIssuer, principal.Issuer
                        target InputTarget.PrincipalSubject, principal.Subject
                    ],
                    [ "--dry-run" ]

                | ActionControl.Command CommandRequest.RequestAccess -> [], [ "--dry-run" ]
                | ActionControl.Command CommandRequest.TerminateOwnSessions ->
                    [ target InputTarget.OperationId, "<UUIDv7>" ],
                    [ "--installation-id='<installation-id>'"; "--dry-run" ]
                | ActionControl.Command(CommandRequest.TerminatePersonSessions actor) ->
                    [
                        TaskInputId.ActorId, ActorId.format actor
                        target InputTarget.OperationId, "<UUIDv7>"
                    ],
                    [ "--installation-id='<installation-id>'"; "--dry-run" ]

            let text = command task values suffix
            [ if labelCommands then label + ": " + text else text ]

    let action rendering value = actionText true rendering value
    let commandLines rendering value = actionText false rendering value

    /// A document leaves out an action that the core does not offer, and may say why elsewhere.
    let notOffered rendering task binding refusal =
        let reason =
            match refusal, binding with
            | Some advice, _ -> adviceText rendering advice
            | None, OperationBinding.CaseNew _
            | None, OperationBinding.People _ ->
                ReplyTextFormat.label rendering "label.actionNotCurrentlyOffered"
            | None, _ -> ReplyTextFormat.label rendering "label.actionNotOffered"

        ReplyTextFormat.label rendering ("task." + TaskId.token task + ".label")
        + ": "
        + reason

    let private query task input suffix =
        match input with
        | JsonValue.Object members ->
            let declaration = EndpointDeclarations.find task |> Option.get

            let values =
                members
                |> List.collect (fun (name, value) ->
                    if name = "target" then
                        match RequestCodecs.caseSelector.Read "$" value with
                        | Ok value -> selection value
                        | Error _ -> []
                    else
                        declaration.Inputs
                        |> List.tryFind (fun input ->
                            EndpointInputs.memberName declaration input.Input = name)
                        |> Option.map (fun input ->
                            let scalar =
                                function
                                | JsonValue.String value -> value
                                | JsonValue.Integer value -> string value
                                | JsonValue.Boolean value -> (if value then "true" else "false")
                                | _ -> "<value>"

                            match value with
                            | JsonValue.Array values ->
                                values |> List.map (fun value -> input.Input, scalar value)
                            | _ -> [ input.Input, scalar value ])
                        |> Option.defaultValue [])

            command task values suffix
        | _ -> command task [] suffix

    let link (value: Link) =
        let task = QueryTaskId.key (Link.endpoint value)
        let encoded = LinkCodecs.link.Write value
        query task (JsonValue.tryMember "input" encoded |> Option.defaultValue JsonValue.Null) []

    let nextPage invocation cursor =
        Frames.withCursor (Some cursor) invocation
        |> Result.toOption
        |> Option.map (fun continuation ->
            query (Frames.endpoint continuation).Token (Frames.input continuation) [])
