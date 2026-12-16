namespace ClaimGrind.Application.Contracts

open System
open ClaimGrind.Domain

[<RequireQualifiedAccess>]
type SubmissionValue =
    | Text of string
    | Integer of int64
    | Boolean of bool
    | Clear
    | RelatedCase of CaseSelector
    | GrantScope of AuthoredGrantScope
    | InvalidSelection of Violation
    | Rows of Map<TaskInputId, SubmissionValue> list

[<RequireQualifiedAccess>]
type OperationBinding<'revision> =
    | CaseNew of expectedRevision: 'revision
    | Case of
        target: CaseSelector *
        expectedRevision: 'revision *
        paymentId: Guid option *
        erasureReviewToken: string option
    | Work of target: CaseSelector * expectedRevision: 'revision
    | Note of target: CaseSelector * noteId: Guid option
    | Attachment of target: CaseSelector * attachmentId: Guid option
    | Party of target: CaseSelector * current: (Guid * 'revision) option
    | Link of target: CaseSelector * linkId: Guid option
    | Reminder of target: CaseSelector * current: (Guid * 'revision) option
    | People of actorId: Guid option * expectedRevision: 'revision

type SubmissionEnvelope<'revision, 'operation> =
    {
        OperationId: 'operation
        Task: TaskId
        Binding: OperationBinding<'revision>
        Inputs: Map<TaskInputId, SubmissionValue>
    }

type SubmittedOperation = { Binding: Binding; Inputs: InputMap }

[<RequireQualifiedAccess>]
type SubmissionProblem =
    | Shape
    | Rejected of Refusal

/// Authored atoms and reviewed binding survive admission without a per-subject command layer.
type OperationSubmission =
    private
        {
            EnvelopeValue: SubmissionEnvelope<int64, Guid>
            OperationValue: Result<SubmittedOperation, Refusal>
        }

    member this.OperationId = this.EnvelopeValue.OperationId
    member this.Task = this.EnvelopeValue.Task
    member this.Envelope = this.EnvelopeValue
    member this.Operation = this.OperationValue

module OperationSubmission =
    let rawBinding =
        function
        | Binding.CaseNew revision -> OperationBinding.CaseNew(Revision.value revision)
        | Binding.Case(target, revision) ->
            OperationBinding.Case(target, Revision.value revision, None, None)
        | Binding.CasePayment(target, revision, id) ->
            OperationBinding.Case(target, Revision.value revision, Some(OperationId.value id), None)
        | Binding.CaseErase(target, revision, ErasureReview.Token token) ->
            OperationBinding.Case(target, Revision.value revision, None, Some token)
        | Binding.CaseErase(_, _, ErasureReview.Accepted _) ->
            invalidArg "binding" "A submitted erasure requires a review token."
        | Binding.Work(target, revision) -> OperationBinding.Work(target, Revision.value revision)
        | Binding.ReminderNew target -> OperationBinding.Reminder(target, None)
        | Binding.Reminder(target, id, revision) ->
            OperationBinding.Reminder(target, Some(ReminderId.value id, Revision.value revision))
        | Binding.PartyNew target -> OperationBinding.Party(target, None)
        | Binding.Party(target, id, revision) ->
            OperationBinding.Party(target, Some(PartyId.value id, Revision.value revision))
        | Binding.NoteNew target -> OperationBinding.Note(target, None)
        | Binding.Note(target, id) -> OperationBinding.Note(target, Some(NoteId.value id))
        | Binding.AttachmentNew target -> OperationBinding.Attachment(target, None)
        | Binding.Attachment(target, id) ->
            OperationBinding.Attachment(target, Some(AttachmentId.value id))
        | Binding.LinkNew target -> OperationBinding.Link(target, None)
        | Binding.Link(target, id) -> OperationBinding.Link(target, Some(LinkId.value id))
        | Binding.PeopleNew revision -> OperationBinding.People(None, Revision.value revision)
        | Binding.People(id, revision) ->
            OperationBinding.People(Some(ActorId.value id), Revision.value revision)

    let private target input = TaskInputId.Target input
    let private field input = target (InputTarget.Field input)

    let requiresPrincipalConfirmation task = task = ClientCompositions.admission

    let principalIdentity (submission: OperationSubmission) =
        submission.Operation
        |> Result.toOption
        |> Option.bind (fun operation ->
            let text field =
                match Map.tryFind (target field) operation.Inputs.Values with
                | Some(InputValue.Text value) -> Some value
                | _ -> None

            match
                text InputTarget.PrincipalKind
                |> Option.bind (Vocabulary.tryParse PrincipalKind.vocabulary),
                text InputTarget.PrincipalIssuer,
                text InputTarget.PrincipalSubject
            with
            | Some kind, Some issuer, Some subject ->
                PrincipalKey.ofKind kind issuer subject |> Result.toOption
            | _ -> None)

    let principalConfirmation (submission: OperationSubmission) =
        if requiresPrincipalConfirmation submission.Task then
            principalIdentity submission
        else
            None

    let private issue input violation =
        let target =
            match input with
            | TaskInputId.Target value -> value
            | TaskInputId.Scope -> InputTarget.Scope
            | TaskInputId.CaseId -> InputTarget.CaseId
            | _ -> InputTarget.Text

        SubmissionProblem.Rejected(Refusal.invalidInput (target, violation))

    let private text values input =
        match Map.tryFind input values with
        | Some(SubmissionValue.Text value) -> Ok value
        | Some SubmissionValue.Clear
        | None -> Error(issue input Violation.TextRequired)
        | _ -> Error SubmissionProblem.Shape

    let private optional values input =
        match Map.tryFind input values with
        | None
        | Some SubmissionValue.Clear -> Ok None
        | Some(SubmissionValue.Text value) -> Ok(Some value)
        | _ -> Error SubmissionProblem.Shape

    let private structure result =
        result |> Result.mapError (fun _ -> SubmissionProblem.Shape)

    let private bind next value = Result.bind next value

    let private map2 create left right =
        left |> bind (fun left -> right |> Result.map (create left))

    let private rowProblem collection ordinal =
        function
        | SubmissionProblem.Rejected(Refusal.InvalidInput issues) ->
            let annotated =
                InputIssues.toList issues
                |> List.map (fun issue ->
                    { issue with
                        Row = TaskRowTarget.create collection ordinal
                    })

            SubmissionProblem.Rejected(
                Refusal.InvalidInput(InputIssues.ofList annotated |> Option.get)
            )
        | error -> error

    let private collect results =
        let errors =
            results
            |> List.choose (function
                | Error error -> Some error
                | Ok() -> None)

        if errors |> List.contains SubmissionProblem.Shape then
            Error SubmissionProblem.Shape
        else
            let issues =
                errors
                |> List.collect (function
                    | SubmissionProblem.Rejected(Refusal.InvalidInput issues) ->
                        InputIssues.toList issues
                    | _ -> [])

            match InputIssues.ofList issues with
            | Some issues -> Error(SubmissionProblem.Rejected(Refusal.InvalidInput issues))
            | None -> errors |> List.tryHead |> Option.map Error |> Option.defaultValue (Ok())

    let private selectionIssue input selector =
        CaseSelector.admit selector
        |> Result.map ignore
        |> Result.mapError (issue input)

    let private missingInput input =
        match input with
        | TaskInputId.Target InputTarget.LinkTarget -> Violation.RelatedCaseRequired
        | _ -> Violation.TextRequired

    let private requiredInTask =
        function
        | TaskInputId.Target(InputTarget.Field field) ->
            let descriptor = BusinessField.describe field
            descriptor.Group.IsSome && not descriptor.AllowsAbsence
        | _ -> false

    let rec private validate
        (inputs: TaskInputDeclaration list)
        (declaredCollections: TaskCollectionDeclaration list)
        values
        =
        let allowed =
            inputs |> List.filter (fun input -> input.Source = InputSource.Authored)

        let collections =
            declaredCollections
            |> List.map (fun collection -> TaskCollectionId.input collection.Collection, collection)

        let keys =
            Set.ofList ((allowed |> List.map _.Input) @ (collections |> List.map fst))

        if values |> Map.exists (fun input _ -> not (Set.contains input keys)) then
            Error SubmissionProblem.Shape
        else
            let scalars =
                allowed
                |> List.map (fun input ->
                    match Map.tryFind input.Input values with
                    | None when
                        input.Mode = TaskInputMode.Required && not (requiredInTask input.Input)
                        ->
                        Error(issue input.Input (missingInput input.Input))
                    | Some SubmissionValue.Clear when
                        not input.Clearable || input.Mode = TaskInputMode.Required
                        ->
                        Error(issue input.Input Violation.TextRequired)
                    | Some(SubmissionValue.InvalidSelection violation) ->
                        let target =
                            match input.Input, violation with
                            | TaskInputId.Scope, Violation.CaseSelectionInvalid ->
                                field BusinessField.CaseReference
                            | TaskInputId.Scope, Violation.CaseIdRequired -> TaskInputId.CaseId
                            | _ -> input.Input

                        Error(issue target violation)
                    | Some(SubmissionValue.RelatedCase selector) when
                        input.Input = target InputTarget.LinkTarget
                        ->
                        selectionIssue input.Input selector
                    | Some(SubmissionValue.GrantScope scope) when input.Input = TaskInputId.Scope ->
                        match scope with
                        | AuthoredGrantScope.Installation -> Ok()
                        | AuthoredGrantScope.Case selector ->
                            selectionIssue (field BusinessField.CaseReference) selector
                    | Some(SubmissionValue.RelatedCase _ | SubmissionValue.GrantScope _) ->
                        Error SubmissionProblem.Shape
                    | Some(SubmissionValue.Rows _) -> Error SubmissionProblem.Shape
                    | Some(SubmissionValue.Text _) when input.Atom <> TaskAtom.Text ->
                        Error SubmissionProblem.Shape
                    | Some(SubmissionValue.Integer _) when input.Atom <> TaskAtom.Integer ->
                        Error SubmissionProblem.Shape
                    | Some(SubmissionValue.Boolean _) when input.Atom <> TaskAtom.Boolean ->
                        Error SubmissionProblem.Shape
                    | _ -> Ok())

            let rows =
                collections
                |> List.map (fun (input, collection) ->
                    match Map.tryFind input values with
                    | Some(SubmissionValue.Rows rows) ->
                        if
                            rows.Length < collection.MinimumRows
                            || rows.Length > TaskCollectionId.maximumRows collection.Collection
                        then
                            Error(
                                issue
                                    input
                                    (match collection.Collection with
                                     | TaskCollectionId.PeopleGrants ->
                                         Violation.GrantCountRange PeopleAdmission.MaximumGrants
                                     | TaskCollectionId.Parties -> Violation.PartyCountRange)
                            )
                        else
                            rows
                            |> List.mapi (fun ordinal row ->
                                validateRow collection row
                                |> Result.mapError (rowProblem collection.Collection ordinal))
                            |> collect
                    | None when collection.MinimumRows = 0 -> Ok()
                    | _ -> Error(issue input Violation.TextRequired))

            collect (scalars @ rows)

    and private validateRow (collection: TaskCollectionDeclaration) row =
        validate collection.Inputs [] row

    let private mapInputs
        (declaredCollections: TaskCollectionDeclaration list)
        (values: Map<TaskInputId, SubmissionValue>)
        =
        let atom =
            function
            | SubmissionValue.Text text -> Some(InputValue.Text text)
            | SubmissionValue.Integer value -> Some(InputValue.Integer value)
            | SubmissionValue.Boolean value -> Some(InputValue.Boolean value)
            | SubmissionValue.Clear -> Some InputValue.Null
            | SubmissionValue.RelatedCase selector ->
                CaseSelector.admit selector
                |> Result.toOption
                |> Option.map InputValue.RelatedCase
            | SubmissionValue.GrantScope AuthoredGrantScope.Installation ->
                Some(InputValue.GrantScope GrantTarget.Installation)
            | SubmissionValue.GrantScope(AuthoredGrantScope.Case selector) ->
                CaseSelector.admit selector
                |> Result.toOption
                |> Option.map (GrantTarget.Case >> InputValue.GrantScope)
            | SubmissionValue.InvalidSelection _
            | SubmissionValue.Rows _ -> None

        let scalars =
            values
            |> Map.toList
            |> List.choose (fun (key, value) -> atom value |> Option.map (fun value -> key, value))
            |> Map.ofList

        let collections =
            values
            |> Map.toList
            |> List.choose (fun (key, value) ->
                match value with
                | SubmissionValue.Rows rows ->
                    declaredCollections
                    |> List.map _.Collection
                    |> List.tryFind (fun collection -> TaskCollectionId.input collection = key)
                    |> Option.map (fun collection ->
                        collection,
                        rows
                        |> List.map (
                            Map.toList
                            >> List.choose (fun (key, value) ->
                                atom value |> Option.map (fun value -> key, value))
                            >> Map.ofList
                        ))
                | _ -> None)
            |> Map.ofList

        InputMap.create scalars collections
        |> (function
        | Some value -> Ok value
        | None -> Error SubmissionProblem.Shape)

    let private version minimum input raw =
        Revision.create raw
        |> Option.filter (fun value -> Revision.value value >= minimum)
        |> Option.map Ok
        |> Option.defaultValue (Error(issue (target input) Violation.ExpectedRevisionRange))

    let private creationVersion raw =
        if raw = SubmissionDeclarations.creationRevision then
            Ok Revision.zero
        else
            Error(issue (target InputTarget.ExpectedRevision) Violation.ExpectedRevisionRange)

    let private identity create input violation raw =
        create raw
        |> Option.map Ok
        |> Option.defaultValue (Error(issue (target input) violation))

    let private actorIdentity id =
        ActorId.create id
        |> Option.map Ok
        |> Option.defaultValue (
            Error(SubmissionProblem.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable))
        )

    let private selectorSyntax =
        function
        | OperationBinding.Case(CaseSelector.Reference value, _, _, _)
        | OperationBinding.Work(CaseSelector.Reference value, _)
        | OperationBinding.Note(CaseSelector.Reference value, _)
        | OperationBinding.Attachment(CaseSelector.Reference value, _)
        | OperationBinding.Party(CaseSelector.Reference value, _)
        | OperationBinding.Link(CaseSelector.Reference value, _)
        | OperationBinding.Reminder(CaseSelector.Reference value, _) ->
            CaseReference.parse value
            |> Result.map ignore
            |> Result.mapError (issue (field BusinessField.CaseReference))
        | _ -> Ok()

    let admitBinding (declaration: TaskDeclaration) raw =
        let binds input =
            declaration.Inputs
            |> List.exists (fun item ->
                item.Input = target input && item.Source = InputSource.Binding)

        match declaration.Target, raw with
        | ActSubject.Case, OperationBinding.CaseNew expected when declaration.Creates ->
            creationVersion expected |> Result.map Binding.CaseNew
        | ActSubject.Case, OperationBinding.Case(selection, expected, payment, family) when
            not declaration.Creates
            ->
            version SubmissionDeclarations.existingRevision InputTarget.ExpectedRevision expected
            |> bind (fun expected ->
                if binds InputTarget.PaymentId then
                    match payment, family with
                    | Some id, None ->
                        identity
                            OperationId.create
                            InputTarget.PaymentId
                            Violation.PaymentIdRequired
                            id
                        |> Result.map (fun id -> Binding.CasePayment(selection, expected, id))
                    | _ -> Error SubmissionProblem.Shape
                elif declaration.RequiresErasureReview then
                    match payment, family with
                    | None, Some token when
                        token.Length >= 1 && token.Length <= ErasureReview.MaximumTokenCharacters
                        ->
                        Ok(Binding.CaseErase(selection, expected, ErasureReview.Token token))
                    | None, None ->
                        Error(
                            issue
                                (TaskInputId.Target InputTarget.ErasureReviewToken)
                                Violation.TextRequired
                        )
                    | _ -> Error SubmissionProblem.Shape
                elif payment.IsNone && family.IsNone then
                    Ok(Binding.Case(selection, expected))
                else
                    Error SubmissionProblem.Shape)
        | ActSubject.Work, OperationBinding.Work(selection, expected) ->
            version
                SubmissionDeclarations.creationRevision
                InputTarget.ExpectedWorkRevision
                expected
            |> Result.map (fun expected -> Binding.Work(selection, expected))
        | ActSubject.Note, OperationBinding.Note(selection, None) when declaration.Creates ->
            Ok(Binding.NoteNew selection)
        | ActSubject.Note, OperationBinding.Note(selection, Some id) when not declaration.Creates ->
            identity NoteId.create InputTarget.NoteId Violation.NoteIdRequired id
            |> Result.map (fun id -> Binding.Note(selection, id))
        | ActSubject.Attachment, OperationBinding.Attachment(selection, None) when
            declaration.Creates
            ->
            Ok(Binding.AttachmentNew selection)
        | ActSubject.Attachment, OperationBinding.Attachment(selection, Some id) when
            not declaration.Creates
            ->
            identity AttachmentId.create InputTarget.AttachmentId Violation.AttachmentIdRequired id
            |> Result.map (fun id -> Binding.Attachment(selection, id))
        | ActSubject.Party, OperationBinding.Party(selection, None) when declaration.Creates ->
            Ok(Binding.PartyNew selection)
        | ActSubject.Party, OperationBinding.Party(selection, Some(id, expected)) when
            not declaration.Creates
            ->
            map2
                (fun id expected -> Binding.Party(selection, id, expected))
                (identity PartyId.create InputTarget.PartyId Violation.PartyIdRequired id)
                (version
                    SubmissionDeclarations.existingRevision
                    InputTarget.ExpectedPartyRevision
                    expected)
        | ActSubject.Link, OperationBinding.Link(selection, None) when declaration.Creates ->
            Ok(Binding.LinkNew selection)
        | ActSubject.Link, OperationBinding.Link(selection, Some id) when not declaration.Creates ->
            identity LinkId.create InputTarget.LinkId Violation.LinkIdRequired id
            |> Result.map (fun id -> Binding.Link(selection, id))
        | ActSubject.Reminder, OperationBinding.Reminder(selection, None) when declaration.Creates ->
            Ok(Binding.ReminderNew selection)
        | ActSubject.Reminder, OperationBinding.Reminder(selection, Some(id, expected)) when
            not declaration.Creates
            ->
            map2
                (fun id expected -> Binding.Reminder(selection, id, expected))
                (identity ReminderId.create InputTarget.ReminderId Violation.ReminderIdRequired id)
                (version
                    SubmissionDeclarations.existingRevision
                    InputTarget.ExpectedReminderRevision
                    expected)
        | ActSubject.People, OperationBinding.People(None, expected) when declaration.Creates ->
            creationVersion expected |> Result.map Binding.PeopleNew
        | ActSubject.People, OperationBinding.People(Some id, expected) when not declaration.Creates ->
            map2
                (fun id expected -> Binding.People(id, expected))
                (actorIdentity id)
                (version
                    SubmissionDeclarations.existingRevision
                    InputTarget.ExpectedRevision
                    expected)
        | _ -> Error SubmissionProblem.Shape

    let private declared task =
        ClaimGrind.Domain.Tasks.Registry.findDeclaration task
        |> Option.filter (fun declaration -> declaration.Exposure = TaskExposure.Client)
        |> (function
        | Some value -> Ok value
        | None -> Error SubmissionProblem.Shape)

    let private withDeclaredDefaults (declaration: TaskDeclaration) values =
        (values, declaration.Inputs)
        ||> List.fold (fun values input ->
            match input.DefaultText with
            | Some text when not (Map.containsKey input.Input values) ->
                Map.add input.Input (SubmissionValue.Text text) values
            | _ -> values)

    let assemble (submission: SubmissionEnvelope<int64, Guid>) =
        declared submission.Task
        |> bind (fun declaration ->
            let values = withDeclaredDefaults declaration submission.Inputs

            validate declaration.Inputs declaration.Collections values
            |> bind (fun () ->
                map2
                    (fun binding inputs ->
                        {
                            SubmittedOperation.Binding = binding
                            Inputs = inputs
                        })
                    (selectorSyntax submission.Binding
                     |> bind (fun () -> admitBinding declaration submission.Binding))
                    (mapInputs declaration.Collections values)))

    let admit envelope =
        match assemble envelope with
        | Error SubmissionProblem.Shape -> Error()
        | Error(SubmissionProblem.Rejected refusal) ->
            Ok
                {
                    EnvelopeValue = envelope
                    OperationValue = Error refusal
                }
        | Ok operation ->
            Ok
                {
                    EnvelopeValue = envelope
                    OperationValue = Ok operation
                }

    let private domainIssues issues =
        let convert (issue: TaskInputIssue) =
            let input =
                match issue.Input with
                | TaskInputId.Target input -> input
                | TaskInputId.Scope -> InputTarget.Scope
                | TaskInputId.CaseId -> InputTarget.CaseId
                | _ -> invalidOp "A ledger task returned a query-only issue target."

            {
                InputIssue.Target = input
                Violation = issue.Violation
                Row = issue.Row
            }

        issues |> List.map convert |> InputIssues.ofList

    let refusal =
        function
        | ClaimGrind.Domain.Rejection.Refused refusal -> Some refusal
        | ClaimGrind.Domain.Rejection.Input issues ->
            TaskInputIssues.toList issues |> domainIssues |> Option.map Refusal.InvalidInput
        | ClaimGrind.Domain.Rejection.InvalidState _ -> None

    let private draftBinding declaration binding =
        let optional check =
            function
            | None -> Ok()
            | Some value -> check value |> Result.map ignore

        let revision minimum target = optional (version minimum target)

        let identifier create target violation =
            optional (identity create target violation)

        match TaskDeclaration.bindingShape declaration, binding with
        | BindingShape.CaseNew, OperationBinding.CaseNew expected ->
            optional creationVersion expected
        | BindingShape.Case, OperationBinding.Case(_, expected, None, None) ->
            revision SubmissionDeclarations.existingRevision InputTarget.ExpectedRevision expected
        | BindingShape.CasePayment, OperationBinding.Case(_, expected, payment, None) ->
            collect
                [
                    revision
                        SubmissionDeclarations.existingRevision
                        InputTarget.ExpectedRevision
                        expected
                    identifier
                        OperationId.create
                        InputTarget.PaymentId
                        Violation.PaymentIdRequired
                        payment
                ]
        | BindingShape.CaseErase, OperationBinding.Case(_, expected, None, sequence) ->
            collect
                [
                    revision
                        SubmissionDeclarations.existingRevision
                        InputTarget.ExpectedRevision
                        expected
                    optional
                        (fun (token: string) ->
                            if
                                token.Length >= 1
                                && token.Length <= ErasureReview.MaximumTokenCharacters
                            then
                                Ok()
                            else
                                Error SubmissionProblem.Shape)
                        sequence
                ]
        | BindingShape.Work, OperationBinding.Work(_, expected) ->
            revision
                SubmissionDeclarations.creationRevision
                InputTarget.ExpectedWorkRevision
                expected
        | BindingShape.PartyNew, OperationBinding.Party(_, None)
        | BindingShape.ReminderNew, OperationBinding.Reminder(_, None)
        | BindingShape.NoteNew, OperationBinding.Note(_, None)
        | BindingShape.AttachmentNew, OperationBinding.Attachment(_, None)
        | BindingShape.LinkNew, OperationBinding.Link(_, None) -> Ok()
        | BindingShape.Party, OperationBinding.Party(_, Some(id, expected)) ->
            collect
                [
                    identity PartyId.create InputTarget.PartyId Violation.PartyIdRequired id
                    |> Result.map ignore
                    revision
                        SubmissionDeclarations.existingRevision
                        InputTarget.ExpectedPartyRevision
                        expected
                ]
        | BindingShape.Reminder, OperationBinding.Reminder(_, Some(id, expected)) ->
            collect
                [
                    identity
                        ReminderId.create
                        InputTarget.ReminderId
                        Violation.ReminderIdRequired
                        id
                    |> Result.map ignore
                    revision
                        SubmissionDeclarations.existingRevision
                        InputTarget.ExpectedReminderRevision
                        expected
                ]
        | BindingShape.Note, OperationBinding.Note(_, note) ->
            identifier NoteId.create InputTarget.NoteId Violation.NoteIdRequired note
        | BindingShape.Attachment, OperationBinding.Attachment(_, attachment) ->
            identifier
                AttachmentId.create
                InputTarget.AttachmentId
                Violation.AttachmentIdRequired
                attachment
        | BindingShape.Link, OperationBinding.Link(_, link) ->
            identifier LinkId.create InputTarget.LinkId Violation.LinkIdRequired link
        | BindingShape.PeopleNew, OperationBinding.People(None, expected) ->
            optional creationVersion expected
        | BindingShape.People, OperationBinding.People(Some id, expected) ->
            collect
                [
                    actorIdentity id |> Result.map ignore
                    revision
                        SubmissionDeclarations.existingRevision
                        InputTarget.ExpectedRevision
                        expected
                ]
        | _ -> Error SubmissionProblem.Shape

    let private checkInputs (declaration: TaskDeclaration) inputs =
        let selected = ClaimGrind.Domain.Tasks.Registry.find declaration.Id |> Option.get

        let issues =
            match selected with
            | ClaimGrind.Domain.Tasks.Task.Opening selected -> selected.Check inputs
            | ClaimGrind.Domain.Tasks.Task.Family selected -> selected.Check inputs
            | ClaimGrind.Domain.Tasks.Task.Person selected -> selected.Check inputs

        match domainIssues issues with
        | None -> Ok()
        | Some issues -> Error(SubmissionProblem.Rejected(Refusal.InvalidInput issues))

    let private operationIdentity =
        function
        | None -> Ok()
        | Some id ->
            identity OperationId.create InputTarget.OperationId Violation.OperationIdRequired id
            |> Result.map ignore

    let private syntaxResult =
        function
        | Error(SubmissionProblem.Rejected(Refusal.InvalidInput issues)) -> Ok(Some issues)
        | Error problem -> Error problem
        | Ok() -> Ok None

    let private checkDraft check (draft: SubmissionEnvelope<int64 option, Guid option>) =
        declared draft.Task
        |> bind (fun declaration ->
            let authored =
                let values = withDeclaredDefaults declaration draft.Inputs

                validate declaration.Inputs declaration.Collections values
                |> bind (fun () -> mapInputs declaration.Collections values)
                |> bind (check declaration)

            collect
                [
                    operationIdentity draft.OperationId
                    selectorSyntax draft.Binding
                    draftBinding declaration draft.Binding
                    authored
                ]
            |> syntaxResult)

    let private framingOnly _ _ = Ok()

    let syntaxDraft draft = checkDraft checkInputs draft

    let draftFraming draft = checkDraft framingOnly draft

    let completeDraft (draft: SubmissionEnvelope<int64 option, Guid option>) =
        let binding =
            match draft.Binding with
            | OperationBinding.CaseNew(Some revision) -> Some(OperationBinding.CaseNew revision)
            | OperationBinding.Case(target, Some revision, payment, family) ->
                Some(OperationBinding.Case(target, revision, payment, family))
            | OperationBinding.Work(target, Some revision) ->
                Some(OperationBinding.Work(target, revision))
            | OperationBinding.Note(target, note) -> Some(OperationBinding.Note(target, note))
            | OperationBinding.Attachment(target, attachment) ->
                Some(OperationBinding.Attachment(target, attachment))
            | OperationBinding.Party(target, None) -> Some(OperationBinding.Party(target, None))
            | OperationBinding.Party(target, Some(id, Some revision)) ->
                Some(OperationBinding.Party(target, Some(id, revision)))
            | OperationBinding.Link(target, link) -> Some(OperationBinding.Link(target, link))
            | OperationBinding.Reminder(target, None) ->
                Some(OperationBinding.Reminder(target, None))
            | OperationBinding.Reminder(target, Some(id, Some revision)) ->
                Some(OperationBinding.Reminder(target, Some(id, revision)))
            | OperationBinding.People(actor, Some expected) ->
                Some(OperationBinding.People(actor, expected))
            | _ -> None

        match draft.OperationId, binding with
        | Some id, Some binding ->
            admit
                {
                    OperationId = id
                    Task = draft.Task
                    Binding = binding
                    Inputs = draft.Inputs
                }
            |> Result.toOption
        | _ -> None

    let private submissionSyntax check (submission: OperationSubmission) =
        let authored =
            match submission.Operation with
            | Error refusal -> Error(SubmissionProblem.Rejected refusal)
            | Ok operation ->
                declared submission.Task
                |> bind (fun declaration -> check declaration operation.Inputs)

        collect [ operationIdentity (Some submission.OperationId); authored ]
        |> syntaxResult
        |> Result.toOption
        |> Option.flatten

    let syntax = submissionSyntax checkInputs

    let framing = submissionSyntax framingOnly

    /// Transfer framing checks syntax; the authorized task decision checks the attachment type.
    let deliverySyntax =
        submissionSyntax (fun declaration inputs ->
            match declaration.Execution with
            | TaskExecution.Structured -> Ok()
            | TaskExecution.AttachmentUpload ->
                ClaimGrind.Domain.Inputs.AttachmentInputs.intent inputs
                |> Result.map ignore
                |> Result.mapError SubmissionProblem.Rejected)

/// Pure draft acquisition policy shared by native interfaces and generated browser assembly.
module SubmissionAssembly =
    let private target input = TaskInputId.Target input
    let private reference = SubmissionDeclarations.caseReferenceInput

    let private select referenceKey idKey invalid values =
        match Map.tryFind referenceKey values, Map.tryFind idKey values with
        | Some(SubmissionValue.Text raw), None -> Ok(CaseSelector.Reference raw)
        | None, Some(SubmissionValue.Text raw) ->
            match Guid.TryParseExact(raw, "D") with
            | true, id ->
                CaseId.create id
                |> Option.map (CaseSelector.Id >> Ok)
                |> Option.defaultValue (Error Violation.CaseIdRequired)
            | _ -> Error Violation.CaseIdRequired
        | _ -> Error invalid

    let acquireSelections (declaration: TaskDeclaration) values =
        let related = target InputTarget.LinkTarget

        let has input =
            declaration.Inputs |> List.exists (fun item -> item.Input = input)

        let assemble wrap result =
            match result with
            | Ok selection -> wrap selection
            | Error violation -> SubmissionValue.InvalidSelection violation

        if has related && not (Map.containsKey related values) then
            let reference = target InputTarget.LinkTargetReference
            let id = target InputTarget.LinkTargetId

            let value =
                select reference id Violation.RelatedCaseRequired values
                |> assemble SubmissionValue.RelatedCase

            values |> Map.remove reference |> Map.remove id |> Map.add related value
        elif has TaskInputId.Scope then
            let id = SubmissionDeclarations.caseIdInput
            let selected = Map.containsKey reference values || Map.containsKey id values

            let scope =
                match Map.tryFind TaskInputId.Scope values with
                | Some(SubmissionValue.GrantScope _) as existing -> existing
                | Some(SubmissionValue.Text "INSTALLATION") when not selected ->
                    Some(SubmissionValue.GrantScope AuthoredGrantScope.Installation)
                | Some(SubmissionValue.Text "INSTALLATION") ->
                    Some(SubmissionValue.InvalidSelection Violation.CaseSelectionInvalid)
                | _ when selected ->
                    select reference id Violation.CaseSelectionInvalid values
                    |> assemble (AuthoredGrantScope.Case >> SubmissionValue.GrantScope)
                    |> Some
                | existing -> existing

            let values = values |> Map.remove reference |> Map.remove id

            scope
            |> Option.map (fun value -> Map.add TaskInputId.Scope value values)
            |> Option.defaultValue values
        else
            values

    /// Missing selection is a draft placeholder; malformed or competing authored alternatives refuse.
    let caseSelection inputs =
        let invalid = Error SubmissionProblem.Shape

        match
            Map.tryFind SubmissionDeclarations.caseIdInput inputs, Map.tryFind reference inputs
        with
        | Some(SubmissionValue.Text value), None ->
            match Guid.TryParseExact(value, "D") with
            | true, value ->
                CaseId.create value
                |> Option.map (CaseSelector.Id >> Ok)
                |> Option.defaultValue invalid
            | _ -> invalid
        | None, Some(SubmissionValue.Text value) -> Ok(CaseSelector.Reference value)
        | None, None -> Ok(CaseSelector.Reference "")
        | _ -> invalid

    let defaults (declaration: TaskDeclaration) =
        declaration.Inputs
        |> List.choose (fun input ->
            match input.DefaultText, input.Input with
            | Some text, _ -> Some(input.Input, SubmissionValue.Text text)
            | _ -> None)
        |> Map.ofList

    let withDefaults (declaration: TaskDeclaration) inputs =
        let values =
            Map.fold
                (fun values key value ->
                    if Map.containsKey key values then
                        values
                    else
                        Map.add key value values)
                inputs
                (defaults declaration)

        acquireSelections declaration values

    /// UPDATE seeds are display hints even when a current control cannot edit them.
    /// Only declared non-UPDATE values outside Editable are immutable authored selections.
    let fixedInputs (declaration: TaskDeclaration) editable seeds =
        let editable = Set.ofList editable

        let declared =
            declaration.Inputs |> List.map (fun input -> input.Input, input) |> Map.ofList

        seeds
        |> Map.filter (fun key _ ->
            not (Set.contains key editable)
            && (Map.tryFind key declared
                |> Option.exists (fun input -> SubmissionDeclarations.fixedSeed input)))

    /// Fixed controls always win; editable UPDATE seeds never become authored values.
    let merge
        (editable: TaskInputId list)
        (fixedValues: Map<TaskInputId, SubmissionValue>)
        authored
        =
        let editable = Set.ofList editable

        Map.fold
            (fun values key value ->
                if Set.contains key editable then
                    values
                else
                    Map.add key value values)
            (Map.filter (fun key _ -> Set.contains key editable) authored)
            fixedValues

    let draftBinding (declaration: TaskDeclaration) selection revision identity text =
        let plan = SubmissionDeclarations.binding declaration

        let expected =
            plan.Revision
            |> Option.bind (fun basis -> revision basis.Input |> Option.orElse basis.Initial)

        let selectedIdentity = plan.Identity |> Option.bind identity
        let family = plan.ErasureReview |> Option.bind text

        match plan.Shape with
        | BindingShape.CaseNew -> OperationBinding.CaseNew expected
        | BindingShape.Case -> OperationBinding.Case(selection, expected, None, None)
        | BindingShape.CasePayment ->
            OperationBinding.Case(selection, expected, selectedIdentity, None)
        | BindingShape.CaseErase -> OperationBinding.Case(selection, expected, None, family)
        | BindingShape.Work -> OperationBinding.Work(selection, expected)
        | BindingShape.NoteNew -> OperationBinding.Note(selection, None)
        | BindingShape.Note -> OperationBinding.Note(selection, selectedIdentity)
        | BindingShape.AttachmentNew -> OperationBinding.Attachment(selection, None)
        | BindingShape.Attachment -> OperationBinding.Attachment(selection, selectedIdentity)
        | BindingShape.PartyNew -> OperationBinding.Party(selection, None)
        | BindingShape.Party ->
            OperationBinding.Party(
                selection,
                selectedIdentity |> Option.map (fun id -> id, expected)
            )
        | BindingShape.LinkNew -> OperationBinding.Link(selection, None)
        | BindingShape.Link -> OperationBinding.Link(selection, selectedIdentity)
        | BindingShape.ReminderNew -> OperationBinding.Reminder(selection, None)
        | BindingShape.Reminder ->
            OperationBinding.Reminder(
                selection,
                selectedIdentity |> Option.map (fun id -> id, expected)
            )
        | BindingShape.PeopleNew -> OperationBinding.People(None, expected)
        | BindingShape.People -> OperationBinding.People(selectedIdentity, expected)

    /// Build a supplied control from explicit observed identity and revisions.
    let offeredBinding (declaration: TaskDeclaration) selection revision identity family =
        let required name =
            Option.defaultWith (fun () -> invalidArg name "A declared binding fact is required.")

        let expected () = required "revision" revision
        let selected () = required "selection" selection

        let identified create =
            identity |> Option.bind create |> required "identity"

        match (SubmissionDeclarations.binding declaration).Shape with
        | BindingShape.CaseNew -> Binding.CaseNew Revision.zero
        | BindingShape.Case -> Binding.Case(selected (), expected ())
        | BindingShape.CasePayment ->
            Binding.CasePayment(selected (), expected (), identified OperationId.create)
        | BindingShape.CaseErase ->
            Binding.CaseErase(
                selected (),
                expected (),
                required "erasureReview" family |> ErasureReview.Token
            )
        | BindingShape.Work -> Binding.Work(selected (), expected ())
        | BindingShape.NoteNew -> Binding.NoteNew(selected ())
        | BindingShape.Note -> Binding.Note(selected (), identified NoteId.create)
        | BindingShape.AttachmentNew -> Binding.AttachmentNew(selected ())
        | BindingShape.Attachment -> Binding.Attachment(selected (), identified AttachmentId.create)
        | BindingShape.PartyNew -> Binding.PartyNew(selected ())
        | BindingShape.Party -> Binding.Party(selected (), identified PartyId.create, expected ())
        | BindingShape.LinkNew -> Binding.LinkNew(selected ())
        | BindingShape.Link -> Binding.Link(selected (), identified LinkId.create)
        | BindingShape.ReminderNew -> Binding.ReminderNew(selected ())
        | BindingShape.Reminder ->
            Binding.Reminder(selected (), identified ReminderId.create, expected ())
        | BindingShape.PeopleNew -> Binding.PeopleNew Revision.zero
        | BindingShape.People -> Binding.People(identified ActorId.create, expected ())

    /// Complete only missing draft basis; an explicitly reviewed version is never refreshed.
    let completeBinding draft offered =
        match draft, offered with
        | OperationBinding.CaseNew expected, OperationBinding.CaseNew revision ->
            OperationBinding.CaseNew(Option.defaultValue revision expected)
        | OperationBinding.Case(target, expected, payment, family),
          OperationBinding.Case(_, revision, _, offeredFamily) ->
            OperationBinding.Case(
                target,
                Option.defaultValue revision expected,
                payment,
                Option.orElse offeredFamily family
            )
        | OperationBinding.Work(target, expected), OperationBinding.Work(_, revision) ->
            OperationBinding.Work(target, Option.defaultValue revision expected)
        | OperationBinding.People(id, expected), OperationBinding.People(_, revision) ->
            OperationBinding.People(id, Option.defaultValue revision expected)
        | OperationBinding.Reminder(target, Some(id, expected)),
          OperationBinding.Reminder(_, Some(_, revision)) ->
            OperationBinding.Reminder(target, Some(id, Option.defaultValue revision expected))
        | OperationBinding.Party(target, Some(id, expected)),
          OperationBinding.Party(_, Some(_, revision)) ->
            OperationBinding.Party(target, Some(id, Option.defaultValue revision expected))
        | OperationBinding.Party(target, None), OperationBinding.Party(_, None) ->
            OperationBinding.Party(target, None)
        | OperationBinding.Note(target, id), OperationBinding.Note _ ->
            OperationBinding.Note(target, id)
        | OperationBinding.Attachment(target, id), OperationBinding.Attachment _ ->
            OperationBinding.Attachment(target, id)
        | OperationBinding.Link(target, id), OperationBinding.Link _ ->
            OperationBinding.Link(target, id)
        | OperationBinding.Reminder(target, None), OperationBinding.Reminder(_, None) ->
            OperationBinding.Reminder(target, None)
        | _ -> invalidArg "offered" "A draft requires the matching offered binding."
