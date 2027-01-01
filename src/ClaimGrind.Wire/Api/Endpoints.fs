namespace ClaimGrind.Wire

open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

open ClaimGrind.Json

open System.Net.Http

[<RequireQualifiedAccess>]
type EndpointEffect =
    | Read
    | OperationalWrite
    | LedgerExecution

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module EndpointEffect =
    let vocabulary =
        Vocabulary.ofUnion<EndpointEffect> "effect" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

[<RequireQualifiedAccess>]
type HostEndpoint =
    | Session
    | Logout
    | StartApproval

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module HostEndpoint =
    let vocabulary =
        Vocabulary.define
            "endpoint"
            [ HostEndpoint.Session; HostEndpoint.Logout; HostEndpoint.StartApproval ]
            (function
             | HostEndpoint.Session -> "session"
             | HostEndpoint.Logout -> "session.logout"
             | HostEndpoint.StartApproval -> "approval.start")

    let all = Vocabulary.all vocabulary

[<RequireQualifiedAccess>]
type EndpointId =
    | Host of HostEndpoint
    | Actor of ActorEndpoint

module EndpointIds =
    let token =
        function
        | EndpointId.Host value -> Vocabulary.token HostEndpoint.vocabulary value
        | EndpointId.Actor value -> Vocabulary.token ActorEndpoint.vocabulary value

[<NoEquality; NoComparison>]
type OperationEcho<'Input, 'Output> =
    {
        Request: 'Input -> System.Guid
        Reply: 'Output -> System.Guid
    }

[<NoEquality; NoComparison>]
type Endpoint<'In, 'Out> =
    {
        Id: EndpointId
        Method: HttpMethod
        Effect: EndpointEffect
        Input: Codec<'In>
        Output: Codec<'Out>
        Classify: 'Out -> ReplyKind
        Fault: 'Out -> CoreFault option
        ReadReply: 'Out -> RepresentationReply<HumanReadReply, Outcome<unit>> option
        Correlation: OperationEcho<'In, 'Out> option
        Unavailable: 'In -> 'Out
    }

    member this.Token = EndpointIds.token this.Id

/// Dynamic transport boundaries retain typed values behind the registry's endpoint witness.
type IEndpointInputVisitor<'result> =
    abstract Visit<'input, 'output> : Endpoint<'input, 'output> * 'input -> 'result

type IEndpointInput =
    abstract Accept<'result> : IEndpointInputVisitor<'result> -> 'result

type IEndpointOutputVisitor<'result> =
    abstract Visit<'input, 'output> : Endpoint<'input, 'output> * 'output -> 'result

type IEndpointOutput =
    abstract Class: ReplyKind
    abstract Fault: CoreFault option
    abstract Accept<'result> : IEndpointOutputVisitor<'result> -> 'result

module EndpointValues =
    let operationId (input: IEndpointInput) =
        input.Accept
            { new IEndpointInputVisitor<System.Guid option> with
                member _.Visit<'input, 'output>(endpoint: Endpoint<'input, 'output>, value) =
                    endpoint.Correlation |> Option.map (fun echo -> echo.Request value)
            }

    let echoesOperationId expected (output: IEndpointOutput) =
        output.Accept
            { new IEndpointOutputVisitor<bool> with
                member _.Visit<'input, 'output>(endpoint: Endpoint<'input, 'output>, value) =
                    (endpoint.Correlation |> Option.map (fun echo -> echo.Reply value)) = expected
            }

    let input (endpoint: Endpoint<'input, 'output>) value =
        { new IEndpointInput with
            member _.Accept<'result>(visitor: IEndpointInputVisitor<'result>) =
                visitor.Visit(endpoint, value)
        }

    let output (endpoint: Endpoint<'input, 'output>) value =
        let classification = endpoint.Classify value
        let fault = endpoint.Fault value

        { new IEndpointOutput with
            member _.Class = classification
            member _.Fault = fault

            member _.Accept<'result>(visitor: IEndpointOutputVisitor<'result>) =
                visitor.Visit(endpoint, value)
        }

    let readReply (output: IEndpointOutput) =
        output.Accept
            { new IEndpointOutputVisitor<RepresentationReply<HumanReadReply, Outcome<unit>> option> with
                member _.Visit<'input, 'output>(endpoint: Endpoint<'input, 'output>, value) =
                    endpoint.ReadReply value
            }

    let humanRead output =
        readReply output
        |> Option.bind (function
            | RepresentationReply.Human reply -> Some reply
            | RepresentationReply.Data _ -> None)

    let tryInput (endpoint: Endpoint<'input, 'output>) (value: IEndpointInput) =
        value.Accept
            { new IEndpointInputVisitor<'input option> with
                member _.Visit<'actualInput, 'actualOutput>
                    (actual: Endpoint<'actualInput, 'actualOutput>, value: 'actualInput)
                    =
                    if actual.Id = endpoint.Id && typeof<'input> = typeof<'actualInput> then
                        Some(unbox<'input>(box value))
                    else
                        None
            }

    let tryOutput (endpoint: Endpoint<'input, 'output>) (value: IEndpointOutput) =
        value.Accept
            { new IEndpointOutputVisitor<'output option> with
                member _.Visit<'actualInput, 'actualOutput>
                    (actual: Endpoint<'actualInput, 'actualOutput>, value: 'actualOutput)
                    =
                    if actual.Id = endpoint.Id && typeof<'output> = typeof<'actualOutput> then
                        Some(unbox<'output>(box value))
                    else
                        None
            }

/// A definition preserves its input/output types when a consumer visits the endpoint registry.
type IEndpointVisitor<'Result> =
    abstract Visit<'Input, 'Output> : Endpoint<'Input, 'Output> -> 'Result

type IEndpointDefinition =
    abstract Id: EndpointId
    abstract Accept<'Result> : IEndpointVisitor<'Result> -> 'Result

module EndpointDefinition =
    let create (endpoint: Endpoint<'Input, 'Output>) =
        { new IEndpointDefinition with
            member _.Id = endpoint.Id
            member _.Accept<'Result>(visitor: IEndpointVisitor<'Result>) = visitor.Visit endpoint
        }

[<NoEquality; NoComparison>]
type Route =
    {
        Id: EndpointId
        Method: HttpMethod
        Effect: EndpointEffect
        InputSchema: Schema
        OutputSchema: Schema
        InputDefinitions: Map<string, Schema>
        OutputDefinitions: Map<string, Schema>
        ReadInput: JsonValue -> Result<IEndpointInput, Problem>
        ReadOutput: JsonValue -> Result<IEndpointOutput, Problem>
        ValidateInput: JsonValue -> Result<unit, Problem>
        ValidateOutput: JsonValue -> Result<unit, Problem>
        NormalizeInput: JsonValue -> Result<JsonValue, Problem>
        NormalizeOutput: JsonValue -> Result<JsonValue, Problem>
        ClassifyOutput: JsonValue -> Result<ReplyKind, Problem>
    }

    member this.Token = EndpointIds.token this.Id

module Route =
    let describe (endpoint: Endpoint<'Input, 'Output>) =
        let readInput value =
            endpoint.Input.Validate "$" value
            |> Result.bind (fun () -> endpoint.Input.Read "$" value)

        let readOutput value =
            endpoint.Output.Validate "$" value
            |> Result.bind (fun () -> endpoint.Output.Read "$" value)

        {
            Id = endpoint.Id
            Method = endpoint.Method
            Effect = endpoint.Effect
            InputSchema = endpoint.Input.Schema
            OutputSchema = endpoint.Output.Schema
            InputDefinitions = endpoint.Input.Definitions
            OutputDefinitions = endpoint.Output.Definitions
            ReadInput = fun value -> readInput value |> Result.map (EndpointValues.input endpoint)
            ReadOutput =
                fun value -> readOutput value |> Result.map (EndpointValues.output endpoint)
            ValidateInput = endpoint.Input.Validate "$"
            ValidateOutput = endpoint.Output.Validate "$"
            NormalizeInput = fun value -> readInput value |> Result.map endpoint.Input.Write
            ClassifyOutput = fun value -> readOutput value |> Result.map endpoint.Classify
            NormalizeOutput = fun value -> readOutput value |> Result.map endpoint.Output.Write
        }

    let ofDefinition (definition: IEndpointDefinition) =
        definition.Accept
            { new IEndpointVisitor<Route> with
                member _.Visit<'Input, 'Output>(endpoint: Endpoint<'Input, 'Output>) =
                    describe endpoint
            }

module Endpoint =
    let reply (endpoint: Endpoint<'Input, 'Output>) value : ClassifiedReply =
        {
            Wire = endpoint.Output.Write value
            Class = endpoint.Classify value
            Fault = endpoint.Fault value
        }

module Api =
    let private read id method input output =
        {
            Id = id
            Method = method
            Effect = EndpointEffect.Read
            Input = input
            Output = output
            Classify = OutcomePresentation.classify
            Fault = OutcomePresentation.fault
            ReadReply = fun _ -> None
            Correlation = None
            Unavailable = fun _ -> Outcome.Failed CoreFault.StoreUnavailable
        }

    let session =
        read
            (EndpointId.Host HostEndpoint.Session)
            HttpMethod.Get
            RequestCodecs.empty
            (ReplyCodecs.readReply "SessionReply" ResponseCodecs.session)

    let logout =
        { read
              (EndpointId.Host HostEndpoint.Logout)
              HttpMethod.Post
              RequestCodecs.empty
              (ReplyCodecs.readReply "LogoutReply" ResponseCodecs.logoutHandoff) with
            Effect = EndpointEffect.OperationalWrite
        }

    /// Answers a browser with the address where the person signs in to approve one request. The command
    /// line goes to the provider itself.
    let startApproval =
        read
            (EndpointId.Host HostEndpoint.StartApproval)
            HttpMethod.Post
            ApprovalCodecs.start
            (ReplyCodecs.readReply "ApprovalStartReply" ApprovalCodecs.handoff)

    let private actorEndpoint endpoint input name data =
        let task =
            match endpoint with
            | ActorEndpoint.Query query -> QueryTaskId.key query
            | ActorEndpoint.Command command -> CommandTaskId.key command
            | ActorEndpoint.Operation _ ->
                invalidArg (nameof endpoint) "Operations have their own replies."

        {
            Id = EndpointId.Actor endpoint
            Method = HttpMethod.Post
            Effect = EndpointEffect.Read
            Input = EndpointInputs.check task input
            Output =
                RepresentationCodecs.readReply
                    name
                    HumanDocumentCodecs.readReply
                    (ReplyCodecs.dataReadReply (name + ".DATA_RESULT") data)
            Classify =
                function
                | RepresentationReply.Human reply -> HumanReadReply.classify reply
                | RepresentationReply.Data reply -> OutcomePresentation.classify reply
            Fault = RepresentationReply.fold HumanReadReply.fault OutcomePresentation.fault
            ReadReply =
                function
                | RepresentationReply.Human reply -> Some(RepresentationReply.Human reply)
                | RepresentationReply.Data outcome ->
                    Outcome.fold
                        (fun _ -> Outcome.Succeeded())
                        Outcome.Rejected
                        Outcome.Failed
                        outcome
                    |> RepresentationReply.Data
                    |> Some
            Correlation = None
            Unavailable =
                fun _ -> RepresentationReply.Data(Outcome.Failed CoreFault.StoreUnavailable)
        }

    let private actorRead query input name data =
        actorEndpoint (ActorEndpoint.Query query) input name data

    let context =
        actorRead QueryTaskId.Context RequestCodecs.empty "ContextReply" ResponseCodecs.contextReply

    let workViews =
        actorRead
            QueryTaskId.WorkViews
            RequestCodecs.workViewsRequest
            "WorkViewsReply"
            ViewCountCodecs.work

    let caseGet =
        actorRead
            QueryTaskId.CaseGet
            RequestCodecs.caseGetRequest
            "CaseReadReply"
            ResponseCodecs.caseView

    let caseAssignees =
        actorRead
            QueryTaskId.CaseAssignees
            RequestCodecs.caseLookupRequest
            "AssigneePageReply"
            ResponseCodecs.assigneePage

    let caseParties =
        actorRead
            QueryTaskId.CaseParties
            RequestCodecs.caseLookupRequest
            "PartyChoicePageReply"
            ResponseCodecs.partyChoicePage

    let caseList =
        actorRead
            QueryTaskId.CaseList
            RequestCodecs.caseListRequest
            "CasePageReply"
            ResponseCodecs.casesPage

    let caseSummary =
        actorRead
            QueryTaskId.CaseSummary
            RequestCodecs.caseSummaryRequest
            "CaseSummaryReply"
            CaseTotalsCodecs.summary

    let caseTimeline =
        actorRead
            QueryTaskId.CaseTimeline
            RequestCodecs.timelineRequest
            "CaseTimelineReply"
            TimelineCodecs.page

    let casePayments =
        actorRead
            QueryTaskId.CasePayments
            RequestCodecs.casePaymentsRequest
            "CasePaymentsReply"
            PaymentPageCodecs.page

    let caseNotes =
        actorRead
            QueryTaskId.CaseNotes
            RequestCodecs.caseNotesRequest
            "CaseNotesReply"
            WorkReadCodecs.notes

    let caseAttachments =
        actorRead
            QueryTaskId.CaseAttachments
            RequestCodecs.caseGetRequest
            "CaseAttachmentsReply"
            AttachmentCodecs.page

    let reminders =
        actorRead
            QueryTaskId.ReminderList
            RequestCodecs.reminderListRequest
            "ReminderListReply"
            WorkReadCodecs.reminders

    let reminder =
        actorRead
            QueryTaskId.ReminderGet
            RequestCodecs.reminderGetRequest
            "ReminderReadReply"
            WorkReadCodecs.reminder

    let operationPreviewUnavailable (input: OperationSubmission) : PreviewReply =
        {
            OperationId = input.OperationId
            Outcome = Outcome.Failed CoreFault.StoreUnavailable
        }

    let operationExecuteUnavailable (input: OperationSubmission) : ExecuteReply =
        {
            OperationId = input.OperationId
            Outcome = ExecuteResult.Failed CoreFault.StoreUnavailable
        }

    let operationGetUnavailable (input: OperationLookup) : OperationReply<OperationLookupResult> =
        {
            OperationId = input.OperationId
            Outcome = Outcome.Failed CoreFault.StoreUnavailable
        }

    let operationPreview =
        {
            Id = EndpointId.Actor(ActorEndpoint.Operation OperationEndpoint.Preview)
            Method = HttpMethod.Post
            Effect = EndpointEffect.Read
            Input = OperationSubmissionCodecs.submission
            Output =
                RepresentationCodecs.reply
                    "PreviewReply"
                    HumanOperationCodecs.preview
                    ReplyCodecs.preview
            Classify =
                RepresentationReply.fold
                    HumanOperationReply.classifyPreview
                    OutcomePresentation.classifyPreview
            Fault =
                RepresentationReply.fold
                    HumanOperationReply.faultPreview
                    OutcomePresentation.faultPreview
            ReadReply = fun _ -> None
            Correlation =
                Some
                    {
                        Request = fun (input: OperationSubmission) -> input.OperationId
                        Reply = RepresentationReply.fold _.OperationId _.OperationId
                    }
            Unavailable = operationPreviewUnavailable >> RepresentationReply.Data
        }

    let operationExecute =
        {
            Id = EndpointId.Actor(ActorEndpoint.Operation OperationEndpoint.Execute)
            Method = HttpMethod.Post
            Effect = EndpointEffect.LedgerExecution
            Input = OperationSubmissionCodecs.submission
            Output =
                RepresentationCodecs.reply
                    "ExecuteReply"
                    HumanOperationCodecs.execute
                    ReplyCodecs.execute
            Classify =
                RepresentationReply.fold HumanOperationReply.classifyExecute (fun reply ->
                    OutcomePresentation.classifyExecute reply.Outcome)
            Fault =
                RepresentationReply.fold HumanOperationReply.faultExecute (fun reply ->
                    OutcomePresentation.faultExecute reply.Outcome)
            ReadReply = fun _ -> None
            Correlation =
                Some
                    {
                        Request = fun (input: OperationSubmission) -> input.OperationId
                        Reply = RepresentationReply.fold _.OperationId _.OperationId
                    }
            Unavailable = operationExecuteUnavailable >> RepresentationReply.Data
        }

    let operationGet =
        {
            Id = EndpointId.Actor(ActorEndpoint.Query QueryTaskId.OperationGet)
            Method = HttpMethod.Post
            Effect = EndpointEffect.Read
            Input = RequestCodecs.operationGetRequest
            Output =
                RepresentationCodecs.reply
                    "OperationGetReply"
                    HumanOperationCodecs.lookup
                    OperationLookupCodecs.reply
            Classify =
                RepresentationReply.fold HumanOperationReply.classifyLookup (fun reply ->
                    OutcomePresentation.classifyOperationGet reply.Outcome)
            Fault =
                RepresentationReply.fold HumanOperationReply.faultLookup (fun reply ->
                    OutcomePresentation.fault reply.Outcome)
            ReadReply = fun _ -> None
            Correlation =
                Some
                    {
                        Request = _.OperationId
                        Reply = RepresentationReply.fold _.OperationId _.OperationId
                    }
            Unavailable = operationGetUnavailable >> RepresentationReply.Data
        }

    let peopleList =
        actorRead
            QueryTaskId.PeopleList
            RequestCodecs.actorListRequest
            "ActorsReply"
            ResponseCodecs.actorsPage

    let peopleGrants =
        actorRead
            QueryTaskId.PeopleGrants
            RequestCodecs.grantsRequest
            "GrantsReply"
            ResponseCodecs.grantsPage

    let peopleHistory =
        actorRead
            QueryTaskId.PeopleHistory
            RequestCodecs.peopleHistoryRequest
            "PeopleHistoryReply"
            PeopleHistoryCodecs.page

    let peopleRequests =
        actorRead
            QueryTaskId.PeopleRequests
            RequestCodecs.accessRequestsRequest
            "AccessRequestsReply"
            ResponseCodecs.accessRequestsPage

    let disclosureTrail =
        actorRead
            QueryTaskId.DisclosureTrail
            RequestCodecs.disclosureTrailRequest
            "DisclosureTrailReply"
            ResponseCodecs.disclosureTrailPage

    let peopleRequestsSubmit =
        { actorEndpoint
              (ActorEndpoint.Command CommandTaskId.RequestAccess)
              RequestCodecs.empty
              "AccessRequestSubmitReply"
              Codec.nullValue with
            Effect = EndpointEffect.OperationalWrite
        }

    let peopleRequestsDismiss =
        { actorEndpoint
              (ActorEndpoint.Command CommandTaskId.DismissAccessRequest)
              RequestCodecs.accessRequestDismissRequest
              "AccessRequestDismissReply"
              Codec.nullValue with
            Effect = EndpointEffect.OperationalWrite
        }

    let private termination endpoint input name =
        {
            Id = EndpointId.Actor(ActorEndpoint.Command endpoint)
            Method = HttpMethod.Post
            Effect = EndpointEffect.OperationalWrite
            Input = EndpointInputs.check (CommandTaskId.key endpoint) input
            Output =
                RepresentationCodecs.reply
                    name
                    SessionTerminationCodecs.human
                    SessionTerminationCodecs.data
            Classify = SessionTerminationCodecs.classify
            Fault = SessionTerminationCodecs.fault
            ReadReply =
                function
                | RepresentationReply.Human(HumanSessionTerminationResult.Succeeded(_, document))
                | RepresentationReply.Human(HumanSessionTerminationResult.RetirementConfirmed document) ->
                    Some(
                        RepresentationReply.Human
                            {
                                Outcome = HumanReadOutcome.Succeeded document
                            }
                    )
                | RepresentationReply.Human(HumanSessionTerminationResult.Rejected rejection) ->
                    Some(
                        RepresentationReply.Human
                            {
                                Outcome = HumanReadOutcome.Rejected rejection
                            }
                    )
                | RepresentationReply.Human(HumanSessionTerminationResult.Failed fault) ->
                    Some(
                        RepresentationReply.Human
                            {
                                Outcome = HumanReadOutcome.Failed fault
                            }
                    )
                | RepresentationReply.Data(SessionTerminationResult.Succeeded _)
                | RepresentationReply.Data SessionTerminationResult.RetirementConfirmed ->
                    Some(RepresentationReply.Data(Outcome.Succeeded()))
                | RepresentationReply.Data(SessionTerminationResult.Rejected refusal) ->
                    Some(RepresentationReply.Data(Outcome.Rejected refusal))
                | RepresentationReply.Data(SessionTerminationResult.Failed fault) ->
                    Some(RepresentationReply.Data(Outcome.Failed fault))
                | RepresentationReply.Human(HumanSessionTerminationResult.OutcomeUnknown _)
                | RepresentationReply.Data SessionTerminationResult.OutcomeUnknown -> None
            Correlation = None
            Unavailable =
                fun _ ->
                    RepresentationReply.Data(
                        SessionTerminationResult.Failed CoreFault.StoreUnavailable
                    )
        }

    let terminateOwnSessions =
        termination
            CommandTaskId.TerminateOwnSessions
            RequestCodecs.terminateOwnSessionsRequest
            "OwnSessionTerminationReply"

    let terminatePersonSessions =
        termination
            CommandTaskId.TerminatePersonSessions
            RequestCodecs.terminatePersonSessionsRequest
            "PersonSessionTerminationReply"

    let private defineHost =
        function
        | HostEndpoint.Session -> EndpointDefinition.create session
        | HostEndpoint.Logout -> EndpointDefinition.create logout
        | HostEndpoint.StartApproval -> EndpointDefinition.create startApproval

    // This total endpoint-definition table preserves every typed registry witness; splitting it would hide missing endpoint coverage.
    let private defineActor =
        function
        | (ActorEndpoint.Query QueryTaskId.CasePayments) -> EndpointDefinition.create casePayments
        | (ActorEndpoint.Query QueryTaskId.CaseNotes) -> EndpointDefinition.create caseNotes
        | (ActorEndpoint.Query QueryTaskId.CaseAttachments) ->
            EndpointDefinition.create caseAttachments
        | (ActorEndpoint.Query QueryTaskId.ReminderList) -> EndpointDefinition.create reminders
        | (ActorEndpoint.Query QueryTaskId.ReminderGet) -> EndpointDefinition.create reminder
        | (ActorEndpoint.Query QueryTaskId.CaseTimeline) -> EndpointDefinition.create caseTimeline
        | (ActorEndpoint.Query QueryTaskId.Context) -> EndpointDefinition.create context
        | (ActorEndpoint.Query QueryTaskId.CaseGet) -> EndpointDefinition.create caseGet
        | (ActorEndpoint.Query QueryTaskId.CaseAssignees) -> EndpointDefinition.create caseAssignees
        | (ActorEndpoint.Query QueryTaskId.CaseParties) -> EndpointDefinition.create caseParties
        | (ActorEndpoint.Query QueryTaskId.CaseList) -> EndpointDefinition.create caseList
        | (ActorEndpoint.Query QueryTaskId.WorkViews) -> EndpointDefinition.create workViews
        | (ActorEndpoint.Query QueryTaskId.CaseSummary) -> EndpointDefinition.create caseSummary
        | (ActorEndpoint.Operation OperationEndpoint.Preview) ->
            EndpointDefinition.create operationPreview
        | (ActorEndpoint.Operation OperationEndpoint.Execute) ->
            EndpointDefinition.create operationExecute
        | (ActorEndpoint.Query QueryTaskId.OperationGet) -> EndpointDefinition.create operationGet
        | (ActorEndpoint.Query QueryTaskId.PeopleList) -> EndpointDefinition.create peopleList
        | (ActorEndpoint.Query QueryTaskId.PeopleGrants) -> EndpointDefinition.create peopleGrants
        | (ActorEndpoint.Query QueryTaskId.PeopleHistory) -> EndpointDefinition.create peopleHistory
        | (ActorEndpoint.Query QueryTaskId.PeopleRequests) ->
            EndpointDefinition.create peopleRequests
        | ActorEndpoint.Query QueryTaskId.DisclosureTrail ->
            EndpointDefinition.create disclosureTrail
        | ActorEndpoint.Command CommandTaskId.RequestAccess ->
            EndpointDefinition.create peopleRequestsSubmit
        | ActorEndpoint.Command CommandTaskId.DismissAccessRequest ->
            EndpointDefinition.create peopleRequestsDismiss
        | ActorEndpoint.Command CommandTaskId.TerminateOwnSessions ->
            EndpointDefinition.create terminateOwnSessions
        | ActorEndpoint.Command CommandTaskId.TerminatePersonSessions ->
            EndpointDefinition.create terminatePersonSessions

    let definitions =
        (HostEndpoint.all |> List.map defineHost)
        @ (ActorEndpoint.all |> List.map defineActor)

    let forHost host =
        definitions
        |> List.find (fun definition -> definition.Id = EndpointId.Host host)
        |> Route.ofDefinition

    let forActor actor =
        definitions
        |> List.find (fun definition -> definition.Id = EndpointId.Actor actor)
        |> Route.ofDefinition

    let all =
        (HostEndpoint.all |> List.map forHost)
        @ (ActorEndpoint.all |> List.map forActor)

    let identity (endpoint: Route) = endpoint.Id
    let id (endpoint: Route) = endpoint.Token
    let path endpoint = "/api/" + id endpoint
    let method (endpoint: Route) = endpoint.Method
    let effect (endpoint: Route) = endpoint.Effect

    let requiresRepresentation (endpoint: Route) =
        match endpoint.Id with
        | EndpointId.Actor _ -> true
        | EndpointId.Host _ -> false

    let terminatesSessions (endpoint: Route) =
        match endpoint.Id with
        | EndpointId.Actor(ActorEndpoint.Command(CommandTaskId.TerminateOwnSessions | CommandTaskId.TerminatePersonSessions)) ->
            true
        | _ -> false

    let requiresInstallation (endpoint: Route) =
        match endpoint.Id with
        | EndpointId.Actor(ActorEndpoint.Operation OperationEndpoint.Execute)
        | EndpointId.Actor(ActorEndpoint.Query QueryTaskId.OperationGet) -> true
        | _ -> terminatesSessions endpoint

    /// Whether a person must approve the read. A change says so itself, by its command.
    let readRequiresApproval (endpoint: Route) =
        match endpoint.Id with
        | EndpointId.Actor(ActorEndpoint.Query query) -> QueryTaskId.requiresApproval query
        | _ -> false

    let executesLedger endpoint =
        effect endpoint = EndpointEffect.LedgerExecution

    let tryFind name =
        all |> List.tryFind (fun endpoint -> id endpoint = name)

    let admitInput (endpoint: Route) value =
        endpoint.NormalizeInput value |> Result.map ignore

    let admitOutput (endpoint: Route) value =
        endpoint.NormalizeOutput value |> Result.map ignore
