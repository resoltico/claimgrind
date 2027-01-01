namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json

open System

[<RequireQualifiedAccess>]
type DeliveryState =
    | NotSent
    | Delivered
    | Uncertain

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module DeliveryState =
    let vocabulary =
        Vocabulary.ofUnion<DeliveryState> "delivery" TokenCasing.ScreamingSnake None

[<RequireQualifiedAccess>]
type PreparationStep =
    | Authentication
    | Context
    | InstallationBinding
    | Confirmation
    | Recovery
    | AttachmentPreview
    | ConfirmationPreview
    | Approval

[<RequireQualifiedAccess>]
type PreparationCause =
    | Requester of RequesterKind
    | CoreRefusal of code: string * action: RecommendedAction
    | CoreFault of CoreFault
    | HostFailure of HostFailure
    | LocalFailure of CliFailure

type PreparationFailure =
    {
        Step: PreparationStep
        Cause: PreparationCause
    }

[<RequireQualifiedAccess; NoEquality; NoComparison>]
type FrameResult =
    | Reply of ServiceReply
    | PreparationFailure of PreparationFailure
    | HostFailure of HostFailure
    | LocalFailure of CliFailure

[<NoEquality; NoComparison>]
type FrameReply =
    {
        Endpoint: EndpointId option
        OperationId: Guid option
        Delivery: DeliveryState
        Result: FrameResult
    }

[<NoEquality; NoComparison>]
type Invocation =
    private
        {
            AttemptId: Guid
            Representation: Representation
            Provisional: bool
            MintedIdentity: bool
            ReportIdentity: bool
            InstallationId: Guid option
            Typed: IEndpointInput
            Target: ClaimGrind.Wire.Route
            Input: JsonValue
            Bytes: byte array
            Upload: byte array option
            Approval: ApprovalToken option
            /// The approval of a read names itself, because no operation does.
            ApprovalId: Guid option
            ApprovalProof: string option
        }

module Frames =
    let maximumDepth = StrictJson.MaximumDepth + 1

    let private replyDocument endpoint operation delivery result =
        JsonValue.Object
            [
                "endpoint", endpoint
                "operationId", operation
                "delivery", delivery
                "result", result
            ]

    let maximumReplyBytes =
        let endpoint =
            Api.all
            |> List.map _.Token
            |> List.maxBy (JsonValue.String >> WireWriter.bytes >> Array.length)

        let example =
            replyDocument
                (JsonValue.String endpoint)
                (JsonValue.String(Guid.Empty.ToString("D")))
                (JsonValue.String "UNCERTAIN")
                JsonValue.Null

        Limits.MaximumResponseBytes + (WireWriter.bytes example).Length - 4

    let private error path explanation =
        Error(Problem.rejected path explanation)

    let private field name (codec: Codec<'value>) document =
        match JsonValue.tryMember name document with
        | Some value -> codec.Read ("$." + name) value
        | None -> error ("$." + name) "missing member"

    let private members names =
        function
        | JsonValue.Object fields -> fields |> List.map fst |> Set.ofList = Set.ofList names
        | _ -> false

    let installationId (invocation: Invocation) = invocation.InstallationId
    let representation (invocation: Invocation) = invocation.Representation

    let withRepresentation representation (invocation: Invocation) =
        { invocation with
            Representation = representation
        }

    let value endpoint (invocation: Invocation) =
        EndpointValues.tryInput endpoint invocation.Typed

    /// The frame envelope can retain the optional installation scope used by a preview.
    let acceptsInstallationBinding (endpoint: ClaimGrind.Wire.Route) =
        Api.requiresInstallation endpoint
        || endpoint.Id = EndpointId.Actor(ActorEndpoint.Operation OperationEndpoint.Preview)
        || Api.readRequiresApproval endpoint

    let bindInstallation installation (invocation: Invocation) =
        if installation = Guid.Empty || not (acceptsInstallationBinding invocation.Target) then
            Error(CliFailure.InvalidFrame InvalidFrameReason.Schema)
        elif invocation.InstallationId |> Option.exists ((<>) installation) then
            Error CliFailure.InstallationMismatch
        else
            Ok
                { invocation with
                    InstallationId = Some installation
                }

    let attemptId (invocation: Invocation) = invocation.AttemptId
    let endpoint (invocation: Invocation) = invocation.Target
    let input (invocation: Invocation) = invocation.Input
    let typedInput (invocation: Invocation) = invocation.Typed

    let inputBytes (invocation: Invocation) =
        if invocation.Bytes.Length = 0 then
            invalidOp "A refused operation cannot be sent."

        Array.copy invocation.Bytes

    let internal upload (invocation: Invocation) = invocation.Upload

    let internal withUpload upload (invocation: Invocation) = { invocation with Upload = upload }

    let internal approval (invocation: Invocation) = invocation.Approval

    /// An approval belongs to one exact request: the frame it is added to is sent unchanged.
    let internal withApproval approval (invocation: Invocation) =
        { invocation with
            Approval = Some approval
        }

    /// What the provider signs when the person approves this request.
    let internal fingerprint (invocation: Invocation) person =
        match value Api.operationExecute invocation, invocation.InstallationId with
        | Some submission, Some installation ->
            ApprovalFingerprint.ofSubmission installation person submission
        | _ -> None

    /// The core declares which commands a person must approve.
    let internal requiresApproval (invocation: Invocation) =
        value Api.operationExecute invocation
        |> Option.exists (fun submission ->
            (TaskDeclarations.describe (TaskId.token submission.Task)).RequiresApproval)

    /// The core declares which reads a person must approve.
    let internal readRequiresApproval (invocation: Invocation) =
        Api.readRequiresApproval invocation.Target

    let internal approvalId (invocation: Invocation) = invocation.ApprovalId

    let internal withApprovalId id (invocation: Invocation) =
        { invocation with ApprovalId = Some id }

    let internal approvalProof (invocation: Invocation) = invocation.ApprovalProof

    /// What lets the person read the next page without another approval.
    let internal withApprovalProof proof (invocation: Invocation) =
        { invocation with
            ApprovalProof = proof
        }

    /// What the provider signs when the person approves this read.
    let internal readFingerprint (invocation: Invocation) person =
        match
            value Api.disclosureTrail invocation, invocation.InstallationId, invocation.ApprovalId
        with
        | Some request, Some installation, Some id ->
            Some(ApprovalFingerprint.ofTrail installation person id request)
        | _ -> None

    /// The filters that the approval covers, as they are sent.
    let private readIdentity (invocation: Invocation) =
        let filters =
            match invocation.Input with
            | JsonValue.Object fields ->
                [
                    for name, value in fields do
                        match value with
                        | JsonValue.String text when name <> WireMembers.Cursor -> $"{name}={text}"
                        | _ -> ()
                ]
            | _ -> []

        invocation.Target.Token :: filters |> String.concat " "

    /// The command and the IDs exactly as they are sent. Names come from the service; these do not.
    let internal requestIdentity (invocation: Invocation) =
        let case =
            function
            | CaseSelector.Reference reference -> reference
            | CaseSelector.Id id -> (CaseId.value id).ToString "D"

        let child selector (id: Guid option) =
            case selector :: (id |> Option.map _.ToString("D") |> Option.toList)

        let target =
            function
            | OperationBinding.CaseNew _ -> []
            | OperationBinding.Case(selector, _, _)
            | OperationBinding.Work(selector, _) -> [ case selector ]
            | OperationBinding.Payment(selector, id)
            | OperationBinding.Note(selector, id)
            | OperationBinding.Attachment(selector, id)
            | OperationBinding.Link(selector, id) -> child selector id
            | OperationBinding.Party(selector, current)
            | OperationBinding.Reminder(selector, current) ->
                child selector (Option.map fst current)
            | OperationBinding.People(id, _) -> id |> Option.map _.ToString("D") |> Option.toList

        match value Api.operationExecute invocation with
        | None when readRequiresApproval invocation -> readIdentity invocation
        | None -> invalidOp "Only an execution has a command to approve."
        | Some submission ->
            TaskId.token submission.Task
            :: (match submission.Operation with
                | Ok submitted -> target (OperationSubmission.rawBinding submitted.Binding)
                | Error _ -> [])
            |> String.concat " "

    let operationId invocation =
        EndpointValues.operationId invocation.Typed

    /// Typed in-process callers materialize once; only external frames require byte admission.
    let create (endpoint: Endpoint<'input, 'output>) input =
        try
            let typed = EndpointValues.input endpoint input

            let refusal =
                EndpointValues.tryInput Api.operationExecute typed
                |> Option.orElseWith (fun () -> EndpointValues.tryInput Api.operationPreview typed)
                |> Option.bind OperationSubmission.framing

            let value, bytes =
                match refusal with
                | Some _ -> JsonValue.Null, Array.empty
                | None ->
                    let value = endpoint.Input.Write input
                    value, WireWriter.bytes value

            if bytes.Length > Limits.MaximumRequestBytes then
                error "$.input" "request exceeds its byte limit"
            else
                Ok
                    {
                        AttemptId = Guid.NewGuid()
                        Representation = Representation.Data
                        Provisional = false
                        MintedIdentity = false
                        ReportIdentity = false
                        InstallationId = None
                        Typed = typed
                        Target = ClaimGrind.Wire.Route.describe endpoint
                        Input = value
                        Bytes = bytes
                        Upload = None
                        Approval = None
                        ApprovalId = None
                        ApprovalProof = None
                    }
        with :? ArgumentException ->
            error "$.input" "invalid request format"

    let fromInput (input: IEndpointInput) =
        input.Accept
            { new IEndpointInputVisitor<Result<Invocation, Problem>> with
                member _.Visit<'value, 'reply>(endpoint: Endpoint<'value, 'reply>, value: 'value) =
                    create endpoint value
            }

    /// Only a declared paged request can acquire a new continuation; the filters remain unchanged.
    let withCursor cursor (invocation: Invocation) =
        let declaration = EndpointDeclarations.find invocation.Target.Token

        if not (declaration |> Option.exists _.Paged) then
            invalidArg (nameof invocation) "A declared paged request is required."

        let input =
            match invocation.Input with
            | JsonValue.Object fields ->
                let value =
                    cursor |> Option.map JsonValue.String |> Option.defaultValue JsonValue.Null

                JsonValue.Object(
                    (fields |> List.filter (fun (name, _) -> name <> WireMembers.Cursor))
                    @ [ WireMembers.Cursor, value ]
                )
            | _ -> invalidOp "A declared paged request has object inputs."

        invocation.Target.ReadInput input
        |> Result.bind fromInput
        |> Result.map (fun next ->
            { next with
                Representation = invocation.Representation
                InstallationId = invocation.InstallationId
            })

    [<RequireQualifiedAccess>]
    type private FrameProblem =
        | UnknownEndpoint
        | Malformed of Problem

    let private frameTarget document =
        let malformed path explanation =
            Error(FrameProblem.Malformed(Problem.rejected path explanation))

        if
            not (
                members [ "endpoint"; "input" ] document
                || members [ "endpoint"; "input"; "installationId" ] document
            )
        then
            malformed "$" "expected a frame"
        else
            match
                field "endpoint" (Codec.boundedText 1 80) document,
                JsonValue.tryMember "input" document
            with
            | Error problem, _ -> Error(FrameProblem.Malformed problem)
            | _, None -> malformed "$.input" "missing input"
            | Ok name, Some input ->
                match Api.tryFind name with
                | Some endpoint -> Ok(endpoint, input)
                | None -> Error FrameProblem.UnknownEndpoint

    let private admitInput document (endpoint: Route, input) =
        let missingIdentity =
            endpoint.Id = EndpointId.Actor(ActorEndpoint.Operation OperationEndpoint.Execute)
            && JsonValue.tryMember "operationId" input |> Option.isNone

        let input =
            match input with
            | JsonValue.Object fields when missingIdentity ->
                JsonValue.Object(
                    fields @ [ "operationId", Codec.uuid.Write(Guid.CreateVersion7()) ]
                )
            | _ -> input

        endpoint.ReadInput input
        |> Result.bind (fun typed ->
            let validIdentity =
                if endpoint.Effect = EndpointEffect.LedgerExecution then
                    typed.Accept
                        { new IEndpointInputVisitor<bool> with
                            member _.Visit<'request, 'reply>
                                (binding: Endpoint<'request, 'reply>, value: 'request)
                                =
                                binding.Correlation
                                |> Option.map (fun echo -> echo.Request value)
                                |> Option.bind OperationId.create
                                |> Option.isSome
                        }
                else
                    true

            let prepared = WireWriter.bytes input

            if not validIdentity then
                error "$.input.operationId" "Use a UUIDv7 operation ID."
            elif prepared.Length > Limits.MaximumRequestBytes then
                error "$.input" "request exceeds its byte limit"
            else
                Ok
                    {
                        AttemptId = Guid.NewGuid()
                        Representation = Representation.Data
                        Provisional = missingIdentity
                        MintedIdentity = missingIdentity
                        ReportIdentity = missingIdentity
                        InstallationId = None
                        Typed = typed
                        Target = endpoint
                        Input = input
                        Bytes = prepared
                        Upload = None
                        Approval = None
                        ApprovalId = None
                        ApprovalProof = None
                    })
        |> Result.bind (fun invocation ->
            match JsonValue.tryMember "installationId" document with
            | None when Api.terminatesSessions invocation.Target ->
                error
                    "$.installationId"
                    "Session termination frames require their installation binding."
            | None -> Ok invocation
            | Some value ->
                Codec.uuid.Read "$.installationId" value
                |> Result.bind (fun installation ->
                    bindInstallation installation invocation
                    |> Result.mapError (fun _ ->
                        {
                            Path = "$.installationId"
                            Reason = ProblemReason.Rejected "Invalid installation binding."
                        })))

    let private admitDocument document =
        frameTarget document
        |> Result.bind (admitInput document >> Result.mapError FrameProblem.Malformed)

    let admit bytes =
        StrictJson.readWithDepth maximumDepth FrameReader.MaximumBytes bytes
        |> Result.bind (
            admitDocument
            >> Result.mapError (function
                | FrameProblem.Malformed problem -> problem
                | FrameProblem.UnknownEndpoint -> Problem.rejected "$.endpoint" "unknown endpoint")
        )

    let admitWithReason bytes =
        StrictJson.readClassifiedWithDepth maximumDepth FrameReader.MaximumBytes bytes
        |> Result.mapError (fun failure ->
            match failure.Kind with
            | JsonFailureReason.NotJson
            | JsonFailureReason.Bom
            | JsonFailureReason.Encoding
            | JsonFailureReason.Depth -> InvalidFrameReason.NotJson
            | JsonFailureReason.DuplicateKey -> InvalidFrameReason.DuplicateKey
            | JsonFailureReason.TooLarge -> InvalidFrameReason.TooLarge
            | JsonFailureReason.Number
            | JsonFailureReason.Unicode
            | JsonFailureReason.Schema -> InvalidFrameReason.Schema)
        |> Result.bind (fun document ->
            admitDocument document
            |> Result.mapError (function
                | FrameProblem.UnknownEndpoint -> InvalidFrameReason.UnknownEndpoint
                | FrameProblem.Malformed _ -> InvalidFrameReason.Schema))

    let freeze (invocation: Invocation) = { invocation with Provisional = false }

    let provisional (invocation: Invocation) =
        { invocation with
            Provisional = true
            MintedIdentity = true
        }

    /// Replaces an ID that the client assigned and that has never reached the journal or an execution.
    /// The ID of the result is final.
    let renewProvisional allocate (invocation: Invocation) =
        match operationId invocation with
        | Some _ when invocation.Provisional ->
            let input =
                match invocation.Input with
                | JsonValue.Object fields ->
                    JsonValue.Object(
                        fields
                        |> List.map (fun (key, value) ->
                            key,
                            if key = "operationId" then
                                Codec.uuid.Write(allocate ())
                            else
                                value)
                    )
                | _ -> invalidOp "A typed operation has an object input."

            match invocation.Target.ReadInput input with
            | Ok typed ->
                { invocation with
                    Input = input
                    Bytes = WireWriter.bytes input
                    Typed = typed
                    Provisional = false
                }
            | Error _ -> invalidOp "Replacing a typed operation ID must preserve admission."
        | _ -> { invocation with Provisional = false }

    /// Makes the ID final just before sending, and replaces an assigned one that has grown old.
    let refreshProvisional (clock: TimeProvider) allocate (invocation: Invocation) =
        let aged =
            operationId invocation
            |> Option.bind OperationId.create
            |> Option.exists (fun operation ->
                clock.GetUtcNow() - OperationId.issuedAt operation >= TimeSpan.FromMinutes 9.)

        if invocation.ReportIdentity || aged then
            renewProvisional allocate invocation
        else
            freeze invocation

    let reportsIdentity (invocation: Invocation) = invocation.ReportIdentity
    let isProvisional (invocation: Invocation) = invocation.Provisional
    let mintedIdentity (invocation: Invocation) = invocation.MintedIdentity

    let encodeInvocation invocation =
        let bytes =
            JsonValue.Object
                [
                    "endpoint", JsonValue.String(Api.id (endpoint invocation))
                    "input", input invocation
                    yield!
                        invocation.InstallationId
                        |> Option.map (fun id -> "installationId", Codec.uuid.Write id)
                        |> Option.toList
                ]
            |> WireWriter.bytes

        if bytes.Length > FrameReader.MaximumBytes then
            invalidArg (nameof invocation) "Invocation exceeds its byte limit."

        bytes

    /// The review of exactly the execution `invocation` would send.
    let internal review (invocation: Invocation) =
        value Api.operationExecute invocation
        |> Option.bind (create Api.operationPreview >> Result.toOption)
        |> Option.map (fun review ->
            { review with
                InstallationId = invocation.InstallationId
            })

    let internal terminationRecovery invocation =
        let settle endpoint request =
            create endpoint request
            |> Result.map (fun prepared ->
                { prepared with
                    InstallationId = invocation.InstallationId
                })
            |> Result.defaultWith (fun _ -> invalidOp "Invalid settlement request.")

        match
            value Api.terminateOwnSessions invocation, value Api.terminatePersonSessions invocation
        with
        | Some request, _ when request.ConfirmRetirement <> Some true ->
            settle Api.terminateOwnSessions { request with SettleOnly = Some true }
        | _, Some request when request.ConfirmRetirement <> Some true ->
            settle Api.terminatePersonSessions { request with SettleOnly = Some true }
        | _ -> invocation

    let private delivery =
        DeliveryState.vocabulary |> Vocabulary.entries |> Codec.enumeration

    let failureCodes = CliFailure.codes

    let failureCode failure = CliFailure.code failure

    let private simpleFailure =
        Codec.record id
        |> Codec.field "code" id (Codec.enumeration CliFailure.simple)
        |> Codec.build

    let private configurationFailure =
        Codec.record (fun setting issue -> setting, issue)
        |> Codec.fixedField
            "code"
            (CliFailure.code (
                CliFailure.ConfigurationIssue(CliSetting.Profile, ConfigurationIssue.ProfileInvalid)
            ))
        |> Codec.field "setting" fst (Codec.enumeration InputDiagnostics.configurationSettings)
        |> Codec.field "issue" snd (Codec.enumeration ConfigurationIssue.all)
        |> Codec.build

    let private recoveryRootFailure =
        Codec.record id
        |> Codec.fixedField
            "code"
            (CliFailure.code (CliFailure.RecoveryRootNotAbsolute RecoveryRootSetting.Home))
        |> Codec.field "setting" id (Codec.enumeration RecoveryRootSetting.tokens)
        |> Codec.build

    let private invalidFrameFailure =
        Codec.record id
        |> Codec.fixedField
            "code"
            (CliFailure.code (CliFailure.InvalidFrame InvalidFrameReason.Schema))
        |> Codec.field
            "reason"
            id
            (Codec.enumeration (Vocabulary.entries InvalidFrameReason.vocabulary))
        |> Codec.build

    let failureCodec =
        Codec.choice
            "CliFailure"
            [
                Codec.branch
                    id
                    (function
                    | CliFailure.ConfigurationIssue _
                    | CliFailure.RecoveryRootNotAbsolute _
                    | CliFailure.InvalidFrame _ -> None
                    | failure -> Some failure)
                    simpleFailure
                Codec.branch
                    (fun (setting, issue) -> CliFailure.ConfigurationIssue(setting, issue))
                    (function
                    | CliFailure.ConfigurationIssue(setting, issue) -> Some(setting, issue)
                    | _ -> None)
                    configurationFailure
                Codec.branch
                    CliFailure.RecoveryRootNotAbsolute
                    (function
                    | CliFailure.RecoveryRootNotAbsolute setting -> Some setting
                    | _ -> None)
                    recoveryRootFailure
                Codec.branch
                    CliFailure.InvalidFrame
                    (function
                    | CliFailure.InvalidFrame reason -> Some reason
                    | _ -> None)
                    invalidFrameFailure
            ]

    let private preparationCause =
        let branch tag construct select field codec =
            Codec.variant tag construct select (Codec.record id |> Codec.field field id codec)

        let requesterVariants =
            Vocabulary.entries RequesterKind.vocabulary
            |> List.map (fun (kind, tag) ->
                Codec.variant
                    tag
                    (fun () -> kind)
                    (fun candidate -> if candidate = kind then Some() else None)
                    (Codec.record ()
                     |> Codec.fixedField
                         "action"
                         (Vocabulary.token
                             RequesterAction.vocabulary
                             (RequesterAction.forState kind))))

        let refusal =
            Codec.record (fun code action -> code, action)
            |> Codec.field
                "code"
                fst
                (Codec.enumeration (DiagnosticCodecs.codes |> List.map (fun code -> code, code)))
            |> Codec.field "action" snd (Codec.enumeration RecommendedAction.all)
            |> Codec.build

        Codec.tagged
            "PreparationCause"
            [
                branch
                    "REQUESTER"
                    PreparationCause.Requester
                    (function
                    | PreparationCause.Requester kind -> Some kind
                    | _ -> None)
                    "requester"
                    (Codec.taggedOn "state" "PreparationRequester" requesterVariants)
                branch
                    "CORE_REFUSAL"
                    (fun (code, action) -> PreparationCause.CoreRefusal(code, action))
                    (function
                    | PreparationCause.CoreRefusal(code, action) -> Some(code, action)
                    | _ -> None)
                    "diagnostic"
                    refusal
                branch
                    "CORE_FAULT"
                    PreparationCause.CoreFault
                    (function
                    | PreparationCause.CoreFault fault -> Some fault
                    | _ -> None)
                    "fault"
                    DiagnosticCodecs.fault
                branch
                    "HOST_FAILURE"
                    PreparationCause.HostFailure
                    (function
                    | PreparationCause.HostFailure failure -> Some failure
                    | _ -> None)
                    "hostFailure"
                    HostFailureCodecs.failure
                branch
                    "LOCAL_FAILURE"
                    PreparationCause.LocalFailure
                    (function
                    | PreparationCause.LocalFailure failure -> Some failure
                    | _ -> None)
                    "localFailure"
                    failureCodec
            ]

    let preparationCodec =
        Codec.record (fun step cause -> { Step = step; Cause = cause })
        |> Codec.field
            "step"
            _.Step
            (Vocabulary.ofUnion<PreparationStep> "preparationStep" TokenCasing.ScreamingSnake None
             |> Vocabulary.entries
             |> Codec.enumeration)
        |> Codec.field "cause" _.Cause preparationCause
        |> Codec.build
        |> Codec.named "PreparationFailure"

    let private knownEndpoint =
        function
        | None -> Ok None
        | Some id ->
            match Api.tryFind id with
            | Some endpoint -> Ok(Some endpoint)
            | None -> error "$.endpoint" "unknown endpoint"

    let private readResult (target: Route option) value =
        match value with
        | JsonValue.Object [ "hostFailure", failure ] ->
            HostFailureCodecs.failure.Read "$.result.hostFailure" failure
            |> Result.map FrameResult.HostFailure
        | JsonValue.Object [ "localFailure", failure ] ->
            failureCodec.Read "$.result.localFailure" failure
            |> Result.map FrameResult.LocalFailure
        | JsonValue.Object [ "preparationFailure", failure ] when target.IsSome ->
            preparationCodec.Read "$.result.preparationFailure" failure
            |> Result.map FrameResult.PreparationFailure
        | reply ->
            match target with
            | Some endpoint -> ServiceReply.read endpoint reply |> Result.map FrameResult.Reply
            | None -> error "$.result" "a reply requires an endpoint"

    let private read document =
        if not (members [ "endpoint"; "operationId"; "delivery"; "result" ] document) then
            error "$" "expected a reply frame"
        else
            match
                field "endpoint" (Codec.nullable (Codec.boundedText 1 80)) document,
                field "operationId" (Codec.nullable Codec.uuid) document,
                field "delivery" delivery document
            with
            | Ok id, Ok operation, Ok delivered ->
                knownEndpoint id
                |> Result.bind (fun endpoint ->
                    match JsonValue.tryMember "result" document with
                    | None -> error "$.result" "missing result"
                    | Some result ->
                        readResult endpoint result
                        |> Result.bind (fun result ->
                            match result with
                            | FrameResult.PreparationFailure _ when
                                delivered <> DeliveryState.NotSent
                                ->
                                error "$.delivery" "preparation failures require NOT_SENT"
                            | FrameResult.Reply reply when
                                not (EndpointValues.echoesOperationId operation reply.Typed)
                                ->
                                error
                                    "$.operationId"
                                    "reply operation ID does not match the frame"
                            | _ ->
                                Ok
                                    {
                                        Endpoint = endpoint |> Option.map _.Id
                                        OperationId = operation
                                        Delivery = delivered
                                        Result = result
                                    }))
            | Error problem, _, _
            | _, Error problem, _
            | _, _, Error problem -> Error problem

    let decode bytes =
        StrictJson.readEnvelope
            maximumDepth
            maximumReplyBytes
            "result"
            Limits.MaximumResponseBytes
            bytes
        |> Result.bind read

    let private resultValue =
        function
        | FrameResult.Reply value -> ServiceReply.json value
        | FrameResult.PreparationFailure failure ->
            JsonValue.Object [ "preparationFailure", preparationCodec.Write failure ]
        | FrameResult.HostFailure failure ->
            JsonValue.Object [ "hostFailure", HostFailureCodecs.failure.Write failure ]
        | FrameResult.LocalFailure failure ->
            JsonValue.Object [ "localFailure", failureCodec.Write failure ]

    let encode frame =
        let value =
            replyDocument
                ((Codec.nullable (Codec.boundedText 1 80))
                    .Write(frame.Endpoint |> Option.map EndpointIds.token))
                ((Codec.nullable Codec.uuid).Write frame.OperationId)
                (delivery.Write frame.Delivery)
                (resultValue frame.Result)

        match frame.Result with
        | FrameResult.PreparationFailure _ when
            frame.Endpoint.IsNone || frame.Delivery <> DeliveryState.NotSent
            ->
            invalidArg "frame" "Preparation failures require a NOT_SENT attempt."
        | FrameResult.Reply reply when
            frame.Endpoint <> Some reply.Endpoint
            || not (EndpointValues.echoesOperationId frame.OperationId reply.Typed)
            ->
            invalidArg "frame" "Reply endpoint or operation does not match the frame."
        | _ -> ()

        let bytes = WireWriter.bytes value

        if bytes.Length > maximumReplyBytes then
            invalidArg "frame" "Reply frame exceeds its byte limit."

        bytes

    let outcome reply =
        JsonValue.tryMember "outcome" reply
        |> Option.bind (JsonValue.tryMember "kind")
        |> Option.bind (function
            | JsonValue.String tag -> Some tag
            | _ -> None)

    let changeConsequence frame =
        match frame.Result with
        | FrameResult.Reply value -> ChangeConsequence.reply value.Class |> fst
        | FrameResult.HostFailure failure -> ChangeConsequence.hostFailure failure.Phase
        | FrameResult.PreparationFailure _ -> ChangeConsequence.transportFailure (Some false)
        | FrameResult.LocalFailure _ ->
            match frame.Delivery with
            | DeliveryState.NotSent -> ChangeConsequence.transportFailure (Some false)
            | DeliveryState.Uncertain -> ChangeConsequence.transportFailure None
            | DeliveryState.Delivered -> invalidOp "A local failure cannot be delivered."

    let isLedgerExecution frame =
        frame.Endpoint
        |> Option.exists (fun id ->
            let endpoint =
                match id with
                | EndpointId.Host host -> Api.forHost host
                | EndpointId.Actor actor -> Api.forActor actor

            Api.effect endpoint = EndpointEffect.LedgerExecution)

    let mayChange frame =
        frame.Endpoint
        |> Option.exists (fun id ->
            let endpoint =
                match id with
                | EndpointId.Host host -> Api.forHost host
                | EndpointId.Actor actor -> Api.forActor actor

            match Api.effect endpoint with
            | EndpointEffect.Read -> false
            | EndpointEffect.OperationalWrite
            | EndpointEffect.LedgerExecution -> true)

    let verdict frame =
        if frame.Delivery = DeliveryState.Uncertain && mayChange frame then
            ExitCode.OutcomeUnknown
        else
            match frame.Result with
            | FrameResult.PreparationFailure failure ->
                match failure.Cause with
                | PreparationCause.Requester _
                | PreparationCause.CoreRefusal _ -> ExitCode.Rejected
                | PreparationCause.LocalFailure reason -> CliFailure.exitCode reason
                | PreparationCause.HostFailure _
                | PreparationCause.CoreFault _ -> ExitCode.Failed
            | FrameResult.LocalFailure reason -> CliFailure.exitCode reason
            | FrameResult.HostFailure _ -> ExitCode.Failed
            | FrameResult.Reply reply -> ServiceReply.exitCode reply

    let exitCode frame = verdict frame |> ExitCode.value
