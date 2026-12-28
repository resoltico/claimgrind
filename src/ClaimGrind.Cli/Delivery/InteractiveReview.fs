namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open System
open System.Text
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

[<NoEquality; NoComparison>]
type internal InteractiveTransport =
    {
        Exchange: Invocation -> CancellationToken -> Task<CliReply>
        Deliver: Invocation -> CliReply -> unit
    }

/// A draft retains authored tokens and only metadata already supplied by the caller.
[<NoEquality; NoComparison>]
type internal InteractiveDraft =
    private
        {
            Input: SubmissionEnvelope<int64 option, Guid option>
            Rendering: RenderingContext
            Format: VerbFormat
            PreviewOnly: bool
            Details: bool
            Upload: byte array option
        }

    member this.Language = this.Rendering.Language
    member this.OutputFormat = this.Format

module internal InteractiveReview =
    let private hasOption = VerbOptions.hasOption

    let private requestedText arguments =
        match VerbOptions.requestedFormats arguments with
        | []
        | [ "text" ] -> true
        | _ -> false

    let private operation arguments =
        ((TaskDeclarations.all |> List.map _.Id)
         |> List.filter (TaskRouting.act >> Option.isSome))
        |> List.tryFind (fun entry ->
            let words = CommandGrammar.words entry

            words = List.truncate words.Length arguments)

    let prepare console arguments =
        match operation arguments with
        | None -> Ok None
        | Some _ when hasOption "--dry-run" arguments -> Ok None
        | Some task ->
            let interactive =
                console.IsInteractive
                && requestedText arguments
                && not (hasOption "--confirm" arguments)

            let erasure =
                (TaskRouting.operationDeclaration (TaskId.ofLiteral task)).RequiresErasureReview

            let acquireErasure = erasure && (interactive || hasOption "--preview" arguments)

            let explicitRevision =
                CommandGrammar.inputs task
                |> List.exists (fun input ->
                    input.Declaration.Source = InputSource.ExpectedRevision
                    && hasOption
                        ("--" + CommandGrammar.kebab (CommandGrammar.inputName input.Name))
                        arguments)

            if acquireErasure && hasOption "--erasure-review-token" arguments then
                Error
                    [
                        UsageError.NotApplicable(
                            "--erasure-review-token",
                            "erasure preview or interactive review"
                        )
                    ]
            elif acquireErasure || (interactive && not explicitRevision) then
                Grammar.draft arguments
                |> Result.map (fun (input, format, language, preview, upload) ->
                    Some
                        {
                            Input = input
                            Format = format
                            Rendering = language
                            PreviewOnly = preview
                            Details = hasOption "--details" arguments
                            Upload = upload
                        })
            else
                Ok None

    let private invocation (endpoint: Endpoint<'Input, 'Output>) input =
        Frames.create endpoint input
        |> Result.defaultWith (fun _ ->
            invalidOp "A typed review step must produce an admitted invocation.")

    let private unpack (endpoint: Endpoint<'Input, 'Output>) (reply: CliReply) =
        match reply.Frame.Result with
        | FrameResult.Reply value when value.Route.Id = endpoint.Id ->
            ServiceReply.value endpoint value
        | FrameResult.Reply _ -> invalidOp "A review response must retain its requested endpoint."
        | _ -> None

    let private review
        (console: InteractiveConsole)
        transport
        (draft: InteractiveDraft)
        (input: OperationSubmission)
        installation
        observedCase
        token
        =
        task {
            let representation =
                if draft.Format = VerbFormat.Json && draft.PreviewOnly then
                    Representation.Data
                else
                    Representation.Human

            let preview =
                invocation Api.operationPreview input
                |> Frames.withRepresentation representation
                |> Frames.bindInstallation installation
                |> Result.defaultWith (fun _ ->
                    invalidOp "Preview must retain the observed installation.")

            let! response = transport.Exchange preview token
            transport.Deliver preview response

            match unpack Api.operationPreview response with
            | Some(RepresentationReply.Human {
                                                 Outcome = HumanPreviewResult.Reviewed review
                                             }) when
                not (
                    OperationText.reviewComplete draft.Language review
                    && HumanReview.matchesSubmission input review
                    && HumanReview.corroboratesCase observedCase review
                )
                ->
                return ExitCode.value ExitCode.Failed
            | Some(RepresentationReply.Human {
                                                 Outcome = HumanPreviewResult.Reviewed {
                                                                                           Document = {
                                                                                                          Subject = DocumentSubject.Review(confirmation,
                                                                                                                                           _,
                                                                                                                                           _)
                                                                                                      }
                                                                                       }
                                             }) when not draft.PreviewOnly ->
                let consent =
                    if ConfirmationTarget.exactText confirmation |> Option.isSome then
                        CliConfirmation.exactConfirmation console draft.Language confirmation
                    else
                        MessageCatalogs.renderCli draft.Language CliMessage.ReviewConfirmation
                        |> Encoding.UTF8.GetBytes
                        |> console.Write

                        CliConfirmation.confirmed draft.Language (console.ReadLine())

                if consent then
                    let execute =
                        invocation Api.operationExecute input
                        |> Frames.withRepresentation Representation.Human
                        |> Frames.bindInstallation installation
                        |> Result.defaultWith (fun _ ->
                            invalidOp "Reviewed scope must bind the request.")

                    let execute = Frames.withUpload draft.Upload execute

                    let! accepted = transport.Exchange execute token
                    transport.Deliver execute accepted

                    if draft.Details then
                        do! WorkRefresh.run transport.Exchange transport.Deliver accepted token

                    return accepted.ExitCode
                else
                    MessageCatalogs.renderCli draft.Language CliMessage.NotRecorded
                    |> fun text -> Encoding.UTF8.GetBytes(text + "\n")
                    |> console.Write

                    return ExitCode.value ExitCode.Cancelled
            | _ -> return response.ExitCode
        }

    let private submittedSeed =
        function
        | InputValue.Text value -> SubmissionValue.Text value
        | InputValue.Integer value -> SubmissionValue.Integer value
        | InputValue.Boolean value -> SubmissionValue.Boolean value
        | InputValue.Null -> SubmissionValue.Clear
        | InputValue.RelatedCase selection ->
            SubmissionValue.RelatedCase(CaseSelector.authored selection)
        | InputValue.GrantScope scope ->
            match scope with
            | GrantTarget.Installation -> SubmissionValue.GrantScope AuthoredGrantScope.Installation
            | GrantTarget.Case selected ->
                SubmissionValue.GrantScope(AuthoredGrantScope.Case(CaseSelector.authored selected))

    let private allActions (document: HumanDocument) =
        document.Actions
        @ (document.Screen.Regions
           |> List.collect (fun region ->
               region.Actions
               @ (match region.Content with
                  | RegionContent.Table table -> table.Rows |> List.collect _.Actions
                  | RegionContent.Stages stages -> stages.Steps |> List.collect _.Actions
                  | RegionContent.Timeline entries -> entries |> List.collect _.Actions
                  | _ -> [])))

    let private selected (draft: InteractiveDraft) (action: Affordance) =
        let raw = action.Binding |> Option.map OperationSubmission.rawBinding

        let sameSelection =
            match draft.Input.Binding, raw with
            | OperationBinding.Payment(_, Some expected),
              Some(OperationBinding.Payment(_, Some actual)) -> expected = actual
            | OperationBinding.Attachment(_, Some expected),
              Some(OperationBinding.Attachment(_, Some actual))
            | OperationBinding.Note(_, Some expected), Some(OperationBinding.Note(_, Some actual))
            | OperationBinding.Link(_, Some expected), Some(OperationBinding.Link(_, Some actual)) ->
                expected = actual
            | OperationBinding.Party(_, Some(expected, _)),
              Some(OperationBinding.Party(_, Some(actual, _))) -> expected = actual
            | OperationBinding.Reminder(_, Some(expected, _)),
              Some(OperationBinding.Reminder(_, Some(actual, _))) -> expected = actual
            | OperationBinding.People(Some expected, _),
              Some(OperationBinding.People(Some actual, _)) -> expected = actual
            | _, Some _ -> true
            | _, None -> false

        let normalize input value =
            match input, value with
            | TaskInputId.Target(InputTarget.Field BusinessField.CaseReference),
              SubmissionValue.Text text ->
                CaseReference.parse text
                |> Result.map (CaseReference.format >> CaseReference.key >> SubmissionValue.Text)
                |> Result.defaultValue value
            | _ -> value

        let sameFixedInputs =
            let seeds = action.Seeds |> Map.map (fun _ value -> submittedSeed value)

            let fixedValues =
                if Map.containsKey TaskInputId.Scope seeds then
                    SubmissionAssembly.acquireSelections
                        (TaskRouting.operationDeclaration action.Task)
                        seeds
                else
                    seeds

            fixedValues
            |> Map.forall (fun input value ->
                List.contains input action.Editable
                || (draft.Input.Inputs
                    |> Map.tryFind input
                    |> Option.forall (fun supplied ->
                        normalize input supplied = normalize input value)))

        action.Task = draft.Input.Task && sameSelection && sameFixedInputs

    let private complete newId (draft: InteractiveDraft) (action: Affordance) =
        let binding =
            action.Binding
            |> Option.get
            |> OperationSubmission.rawBinding
            |> SubmissionAssembly.completeBinding draft.Input.Binding

        let fixedInputs =
            action.Seeds
            |> Map.map (fun _ value -> submittedSeed value)
            |> SubmissionAssembly.fixedInputs
                (TaskRouting.operationDeclaration action.Task)
                action.Editable

        let inputs =
            SubmissionAssembly.merge action.Editable fixedInputs draft.Input.Inputs
            |> SubmissionAssembly.acquireSelections (TaskRouting.operationDeclaration action.Task)

        OperationSubmission.admit
            {
                OperationId = draft.Input.OperationId |> Option.defaultWith newId
                Task = draft.Input.Task
                Binding = binding
                Inputs = inputs
            }
        |> Result.defaultWith (fun () ->
            invalidOp "A supplied affordance and acquired values form a declared submission.")

    let private unavailable console (draft: InteractiveDraft) refusal action =
        let reason =
            match action with
            | Some action -> ControlHints.action draft.Rendering action
            | None ->
                let input = draft.Input
                [ ControlHints.notOffered draft.Rendering input.Task input.Binding refusal ]

        for line in reason @ [ MessageCatalogs.renderCli draft.Language CliMessage.NotRecorded ] do
            console.Write(Encoding.UTF8.GetBytes(line + "\n"))

        ExitCode.value ExitCode.Rejected

    let private reviewDocument newId console transport draft installation document token =
        match allActions document |> List.tryFind (selected draft) with
        | Some action when action.Blocked.IsNone ->
            review
                console
                transport
                draft
                (complete newId draft action)
                installation
                (HumanReview.observedCase document)
                token
        | action ->
            let refusal =
                match draft.Input.Binding, document.Subject with
                | OperationBinding.CaseNew _, DocumentSubject.Requester requester ->
                    requester.CaseOpenRefusal
                | _ -> None

            Task.FromResult(unavailable console draft refusal action)

    let rec private readPages
        newId
        console
        transport
        draft
        installation
        endpoint
        input
        withCursor
        token
        =
        task {
            let frame =
                invocation endpoint input |> Frames.withRepresentation Representation.Human

            let! response = transport.Exchange frame token

            match unpack endpoint response with
            | Some(RepresentationReply.Human {
                                                 Outcome = HumanReadOutcome.Succeeded document
                                             }) ->
                if allActions document |> List.exists (selected draft) then
                    return! reviewDocument newId console transport draft installation document token
                else
                    match document.NextCursor with
                    | Some cursor ->
                        return!
                            readPages
                                newId
                                console
                                transport
                                draft
                                installation
                                endpoint
                                (withCursor input cursor)
                                withCursor
                                token
                    | None -> return unavailable console draft None None
            | _ ->
                transport.Deliver frame response
                return response.ExitCode
        }

    let private readTarget newId console transport (draft: InteractiveDraft) installation token =
        match draft.Input.Binding with
        | OperationBinding.People(Some actor, _) ->
            readPages
                newId
                console
                transport
                draft
                installation
                Api.peopleGrants
                {
                    ActorId = actor
                    AfterCursor = None
                    Limit = Paging.DefaultPageSize
                }
                (fun request cursor ->
                    { request with
                        GrantsRequest.AfterCursor = Some cursor
                    })
                token
        | OperationBinding.Payment(target, Some _) ->
            readPages
                newId
                console
                transport
                draft
                installation
                Api.casePayments
                {
                    Target = target
                    AfterCursor = None
                    Limit = Paging.DefaultPageSize
                }
                (fun request cursor ->
                    { request with
                        CasePaymentsRequest.AfterCursor = Some cursor
                    })
                token
        | OperationBinding.Note(target, Some _) ->
            readPages
                newId
                console
                transport
                draft
                installation
                Api.caseNotes
                {
                    Target = target
                    AfterCursor = None
                    Limit = Paging.DefaultPageSize
                }
                (fun request cursor ->
                    { request with
                        CaseNotesRequest.AfterCursor = Some cursor
                    })
                token
        | OperationBinding.Attachment _ ->
            // An attachment binding needs no mutable metadata from a list offer.
            // Preview also adjudicates the original operation when its row has since disappeared.
            let submission =
                { draft.Input with
                    OperationId = draft.Input.OperationId |> Option.orElseWith (newId >> Some)
                }
                |> OperationSubmission.completeDraft
                |> Option.defaultWith (fun () ->
                    invalidOp "An admitted attachment binding is complete.")

            review console transport draft submission installation None token
        | OperationBinding.Reminder(target, Some(id, _)) ->
            readPages
                newId
                console
                transport
                draft
                installation
                Api.reminder
                { Target = target; ReminderId = id }
                (fun request _ -> request)
                token
        | OperationBinding.Payment(target, None)
        | OperationBinding.Case(target, _, _)
        | OperationBinding.Work(target, _)
        | OperationBinding.Note(target, _)
        | OperationBinding.Party(target, _)
        | OperationBinding.Link(target, _)
        | OperationBinding.Reminder(target, _) ->
            readPages
                newId
                console
                transport
                draft
                installation
                Api.caseGet
                { Target = target }
                (fun request _ -> request)
                token
        | OperationBinding.CaseNew _
        | OperationBinding.People(None, _) -> Task.FromResult(unavailable console draft None None)

    let private runValidated newId console transport (draft: InteractiveDraft) token =
        task {
            let frame =
                invocation Api.context () |> Frames.withRepresentation Representation.Human

            let! response = transport.Exchange frame token

            match unpack Api.context response with
            | Some(RepresentationReply.Human {
                                                 Outcome = HumanReadOutcome.Succeeded document
                                             }) ->
                match document.Subject with
                | DocumentSubject.Requester {
                                                State = RequesterKind.Active
                                                InstallationId = Some installation
                                            } ->
                    match draft.Input.Binding with
                    | OperationBinding.People(None, _)
                    | OperationBinding.CaseNew _ ->
                        return!
                            reviewDocument newId console transport draft installation document token
                    | _ -> return! readTarget newId console transport draft installation token
                | _ ->
                    transport.Deliver frame response
                    return ExitCode.value ExitCode.Rejected
            | _ ->
                transport.Deliver frame response
                return response.ExitCode
        }

    let run newId console transport (draft: InteractiveDraft) token =
        let issues =
            match OperationSubmission.draftFraming draft.Input with
            | Ok issues -> issues
            | Error(SubmissionProblem.Rejected(Refusal.InvalidInput issues)) -> Some issues
            | Error _ -> invalidOp "Declared argv must assemble a valid submission shape."

        match issues with
        | None -> runValidated newId console transport draft token
        | Some issues ->
            DiagnosticText.refusalLines draft.Rendering (Refusal.InvalidInput issues)
            |> String.concat "\n"
            |> fun text -> Encoding.UTF8.GetBytes(text + "\n") |> console.Write

            Task.FromResult(ExitCode.value ExitCode.Rejected)
