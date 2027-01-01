namespace ClaimGrind.ContractGeneration

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

open System.Text
open System.Text.Json

/// The browser receives types and immutable core policy data for generic interpreters.
module TypeScript =
    let private quote (value: string) = JsonSerializer.Serialize value
    let private identifier (value: string) = value.Replace('.', '_')

    let private objectType encode properties optional =
        if List.isEmpty properties then
            "Readonly<Record<string, never>>"
        else
            properties
            |> List.map (fun (name, schema) ->
                "readonly "
                + quote name
                + (if List.contains name optional then "?" else "")
                + ": "
                + encode schema
                + ";")
            |> String.concat " "
            |> fun fields -> "{ " + fields + " }"

    let rec private value =
        function
        | Schema.JsonObject -> "Readonly<Record<string, unknown>>"
        | Schema.Object(properties, optional) -> objectType value properties optional
        | Schema.KeyedArray(shape, _, _) -> value shape
        | Schema.Array(_, _, 0) -> "readonly []"
        | Schema.Array(item, _, _) -> "ReadonlyArray<" + value item + ">"
        | Schema.String _ -> "string"
        | Schema.Integer(minimum, maximum) -> if minimum = maximum then string minimum else "number"
        | Schema.Boolean -> "boolean"
        | Schema.Null -> "null"
        | Schema.Const token -> quote token
        | Schema.OneOf(variants, _) -> variants |> List.map value |> String.concat " | "
        | Schema.Ref name -> identifier name
        | Schema.Vocabulary(_, schema) -> value schema
        | Schema.EnumPartition(schema, _, _, _, _) -> value schema

    let private endpointMap name response =
        Api.all
        |> List.map (fun endpoint ->
            let schema =
                (if response then
                     endpoint.OutputSchema
                 else
                     endpoint.InputSchema)

            "  readonly " + quote (Api.id endpoint) + ": " + value schema + ";")
        |> String.concat "\n"
        |> fun members -> "export type " + name + " = {\n" + members + "\n};\n"

    let private endpoints () =
        Api.all
        |> List.map (fun endpoint ->
            {|
                id = Api.id endpoint
                method = (Api.method endpoint).Method
                path = Api.path endpoint
                effect = EndpointEffect.token (Api.effect endpoint)
                requiresInstallation = Api.requiresInstallation endpoint
                requiresRepresentation = Api.requiresRepresentation endpoint
            |})
        |> JsonSerializer.Serialize

    let private correlationMap () =
        Api.definitions
        |> List.map (fun definition ->
            let enabled =
                definition.Accept
                    { new IEndpointVisitor<bool> with
                        member _.Visit<'input, 'output>(endpoint: Endpoint<'input, 'output>) =
                            endpoint.Correlation.IsSome
                    }

            quote (EndpointIds.token definition.Id)
            + ": "
            + (if enabled then "true" else "false"))
        |> String.concat ", "
        |> fun members -> "{ " + members + " }"

    let private metadataTypes () =
        let codec = CatalogCodecs.codec

        let definitions =
            codec.Definitions
            |> Map.toList
            |> List.map (fun (name, schema) ->
                "export type " + identifier name + " = " + value schema + ";")

        String.concat "\n" definitions
        + "\nexport type CatalogDocument = "
        + value codec.Schema
        + ";\n"
        + "export type ProductMetadata = { readonly catalog: CatalogDocument; readonly productVersion: string; readonly contractIdentity: string };"

    let private presentationConstants () =
        [
            "export const presentationLanguageOptions = "
            + JsonSerializer.Serialize(ClaimGrind.Presentation.LocalizationPolicy.languageOptions)
            + " as const;"
            "export const presentationDisplayOptions = "
            + JsonSerializer.Serialize(ClaimGrind.Presentation.LocalizationPolicy.displayOptions)
            + " as const;"
            "export const presentationLanguageAliases = "
            + JsonSerializer.Serialize(LocalizationPolicy.languageAliases |> Map.toSeq |> dict)
            + " as const;"
            "export const presentationPseudolanguage = "
            + quote ClaimGrind.Presentation.LocalizationPolicy.pseudolanguage
            + ";"
            "export const presentationLanguages = "
            + JsonSerializer.Serialize(
                ClaimGrind.Presentation.LocalizationPolicy.languages
                @ [ ClaimGrind.Presentation.LocalizationPolicy.pseudolanguage ]
            )
            + " as const;"
            "export const presentationDisplayLocales = "
            + JsonSerializer.Serialize(ClaimGrind.Presentation.LocalizationPolicy.displayLocales)
            + " as const;"
            "export const presentationAccents = "
            + JsonSerializer.Serialize(ClaimGrind.Presentation.LocalizationPolicy.accents)
            + " as const;"
            "export const presentationModes = "
            + JsonSerializer.Serialize(ClaimGrind.Presentation.LocalizationPolicy.modes)
            + " as const;"
            "export const presentationDefaults = { language: "
            + quote ClaimGrind.Presentation.LocalizationPolicy.defaultLanguage
            + ", displayLocale: "
            + quote ClaimGrind.Presentation.LocalizationPolicy.defaultDisplayLocale
            + " } as const;"
        ]

    let private changeConsequence (effect: ChangeConsequence) =
        {|
            settlement = OperationSettlement.token effect.Settlement
            settlesRecovery = ChangeConsequence.settlesRecovery effect
            mayHaveRecorded = effect.MayHaveRecorded
            canResendExact = effect.CanResendExact
            keepFreshRecovery = ChangeConsequence.keepRecovery false effect
            keepPriorRecovery = ChangeConsequence.keepRecovery true effect
        |}

    let source identity =
        let definitions =
            ClaimGrind.Wire.OpenApi.definitions
            |> Map.toList
            |> List.map (fun (name, schema) ->
                "export type " + identifier name + " = " + value schema + ";")

        [
            "/* Generated from ClaimGrind task declarations and Wire codecs. Do not edit. */"
            yield! definitions
            "export type OperationBinding = OperationSubmission['binding'];"
            metadataTypes ()
            TaskMetadata.source ()
            "export const listCountMessages = "
            + JsonSerializer.Serialize(ListCounts.messages)
            + " as const;"
            "export const sectionCountMessages = "
            + JsonSerializer.Serialize(ListCounts.sectionMessages)
            + " as const;"
            "export const codeTones = "
            + JsonSerializer.Serialize(Tones.codeTones)
            + " as const;"
            "export const isInterchangeText = (value:string):boolean => Array.from(value).every(character => { const scalar=character.codePointAt(0)!; return !(scalar>=0xd800&&scalar<=0xdfff) && !(scalar>=0xfdd0&&scalar<=0xfdef) && (scalar&0xffff)<0xfffe; });"
            "export const isRepresentable = (value:string):boolean => !value.includes(String.fromCharCode(0)) && isInterchangeText(value);"
            "export const replyKinds = "
            + (Vocabulary.all ReplyKind.vocabulary
               |> List.map (fun kind -> let token = ReplyKind.token kind in token, token)
               |> Map.ofList
               |> JsonSerializer.Serialize)
            + " as const;"
            "export const replyConsequences = "
            + (Vocabulary.all ReplyKind.vocabulary
               |> List.map (fun kind ->
                   ReplyKind.token kind, ChangeConsequence.reply kind |> fst |> changeConsequence)
               |> Map.ofList
               |> JsonSerializer.Serialize)
            + " as const;"
            "export const hostFailureConsequences = "
            + ((None, "unknown")
               :: (Vocabulary.all ExecutionPhase.vocabulary
                   |> List.map (fun phase -> Some phase, ExecutionPhase.phase phase))
               |> List.map (fun (phase, key) ->
                   key, ChangeConsequence.hostFailure phase |> changeConsequence)
               |> Map.ofList
               |> JsonSerializer.Serialize)
            + " as const;"
            "export const transportFailureConsequences = "
            + ([ Some false, "notDispatched"; Some true, "dispatched"; None, "unknown" ]
               |> List.map (fun (dispatched, key) ->
                   key, ChangeConsequence.transportFailure dispatched |> changeConsequence)
               |> Map.ofList
               |> JsonSerializer.Serialize)
            + " as const;"
            "export const recommendedActions = "
            + (RecommendedAction.all
               |> List.map (fun (action, token) ->
                   let properties = RecommendedAction.properties action

                   token,
                   {|
                       offersReread = properties.OffersReread
                       preconditionMoved = properties.PreconditionMoved
                       correctsInput = properties.CorrectsInput
                       requestsAccess = properties.RequestsAccess
                       requestsApproval = properties.RequestsApproval
                       guidanceKey = RecommendedAction.guidanceKey action
                   |})
               |> Map.ofList
               |> JsonSerializer.Serialize)
            + " as const;"
            "const temporaryApplicationFault = "
            + quote ApplicationReplyHttp.temporaryFault
            + ";"
            "const failedApplicationReply = " + quote ApplicationReplyHttp.failed + ";"
            "const temporaryApplicationStatus = "
            + string ApplicationReplyHttp.temporaryStatus
            + ";"
            "const unwitnessedApplicationReply = "
            + quote ApplicationReplyHttp.unwitnessed
            + ";"
            "const unwitnessedApplicationStatus = "
            + string ApplicationReplyHttp.unwitnessedStatus
            + ";"
            "export const unwitnessedRetryAfterSeconds = "
            + string ApplicationReplyHttp.unwitnessedRetryAfterSeconds
            + ";"
            """export const matchesApplicationReplyStatus = (value:unknown,status:number):boolean => { const object = (part:unknown):part is { readonly outcome?: unknown; readonly kind?: unknown; readonly fault?: unknown; readonly code?: unknown } => typeof part==="object"&&part!==null&&!Array.isArray(part); const result = object(value)&&"outcome" in value ? value.outcome : value; const temporary = object(result)&&result.kind===failedApplicationReply&&object(result.fault)&&result.fault.code===temporaryApplicationFault; if (object(result)&&result.kind===unwitnessedApplicationReply) { return status===unwitnessedApplicationStatus; } return status===(temporary?temporaryApplicationStatus:200); };"""
            "const hostFailures = "
            + (HostFailureReason.all
               |> List.map (fun reason ->
                   {|
                       status = HostFailureReason.status reason
                       code = HostFailureReason.code reason
                       phase = HostFailureReason.phase reason |> Option.map ExecutionPhase.phase
                   |})
               |> JsonSerializer.Serialize)
            + " as const;"
            endpointMap "RequestByEndpoint" false
            endpointMap "ResponseByEndpoint" true
            "export type ResponseFor<E extends EndpointId,R extends Representation> = Exclude<ResponseByEndpoint[E],{readonly representation:Exclude<Representation,R>}>;"
            "export type HumanResponseByEndpoint = {readonly [E in EndpointId]:ResponseFor<E,\"HUMAN\">};"
            "export type DataResponseByEndpoint = {readonly [E in EndpointId]:ResponseFor<E,\"DATA\">};"
            "export type OutcomeByEndpoint = { readonly [E in keyof ResponseByEndpoint]: ResponseByEndpoint[E][\"outcome\"] };"
            "export const representationHeader = " + quote Representation.HeaderName + ";"
            "export const contractHeader = " + quote HttpNames.ContractHeader + ";"
            "export const installationHeader = " + quote HttpNames.InstallationHeader + ";"
            "export const antiforgeryHeader = " + quote HttpNames.AntiforgeryHeader + ";"
            "export const approvalIdHeader = " + quote Approval.IdHeaderName + ";"
            "export const approvalProofHeader = " + quote Approval.ProofHeaderName + ";"
            "export const sessionActivityHeader = " + quote SessionActivity.HeaderName + ";"
            "export const sessionEndHeader = " + quote SessionActivity.EndHeaderName + ";"
            "export const maximumActivityAgeMs = "
            + string (int64 SessionActivity.maximumAge.TotalMilliseconds)
            + ";"
            "export type SessionLimit = "
            + (Vocabulary.all SessionActivity.limits
               |> List.map (Vocabulary.token SessionActivity.limits >> quote)
               |> String.concat " | ")
            + ";"
            "export type Representation = "
            + (Vocabulary.all Representation.vocabulary
               |> List.map (Representation.token >> quote)
               |> String.concat " | ")
            + ";"
            "export const endpoints = " + endpoints () + " as const;"
            "export const correlationOf = " + correlationMap () + " as const;"
            "export type EndpointId = (typeof endpoints)[number][\"id\"];"
            yield! presentationConstants ()
            "export const consumerContractIdentity = " + quote identity + ";"
            "export const strictByteProfile = "
            + (HttpJson.profile |> WireWriter.bytes |> System.Text.Encoding.UTF8.GetString)
            + " as const;"
            "export const csvExportTransport = "
            + JsonSerializer.Serialize(
                {|
                    path = ExportTransport.path
                    method = ExportTransport.method.Method
                    mediaType = ExportTransport.successMediaType
                    filenames = ExportTransport.filenamesByQuery
                    requesterHeader = ExportTransport.requesterHeader
                    completeHeader = ExportTransport.completeHeader
                    completeValue = ExportTransport.completeValue
                    nextHeader = ExportTransport.nextHeader
                    maximumResponseBytes = ExportTransport.MaximumObjectBytes
                |}
            )
            + " as const;"
            "export const attachmentReadDeclarations = "
            + (AttachmentRead.all
               |> List.map (fun read ->
                   {|
                       kind = Vocabulary.token AttachmentRead.vocabulary read
                       labelId = (EndpointDeclarations.attachmentRead read).LabelId
                       required = List.contains read (AttachmentRead.offered false)
                   |})
               |> JsonSerializer.Serialize)
            + " as const;"
            "export const attachmentTransport = "
            + JsonSerializer.Serialize(
                {|
                    method = AttachmentTransport.method.Method
                    uploadPath = AttachmentTransport.uploadPath
                    downloadPath = AttachmentTransport.downloadPath
                    previewPath = AttachmentTransport.previewPath
                    manifestPartName = AttachmentTransport.manifestPartName
                    manifestFileName = AttachmentTransport.manifestFileName
                    manifestMediaType = AttachmentTransport.manifestMediaType
                    filePartName = AttachmentTransport.filePartName
                    fileName = AttachmentTransport.fileName
                    downloadMediaType = AttachmentTransport.downloadMediaType
                    pngMediaType = AttachmentTransport.pngMediaType
                    jpegMediaType = AttachmentTransport.jpegMediaType
                    pdfMediaType = AttachmentTransport.pdfMediaType
                    viewerPath = AttachmentTransport.viewerPath
                    dispositionPrefix = AttachmentTransport.dispositionPrefix
                    maximumPreviewPixels = AttachmentPreviewProfile.MaximumPixels
                    digestHeader = AttachmentTransport.digestHeader
                    caseHeader = AttachmentTransport.caseHeader
                    attachmentHeader = AttachmentTransport.attachmentHeader
                    requesterHeader = AttachmentTransport.requesterHeader
                    maximumFileBytes = AttachmentLimits.FileBytes
                    deadlineMilliseconds =
                        int AttachmentTransport.transferDeadline.TotalMilliseconds
                |}
            )
            + " as const;"
            ResponseDecoders.source ()
            "export const limits = { maximumPageSize: "
            + string Paging.MaximumPageSize
            + ", requestBytes: "
            + string Limits.MaximumRequestBytes
            + ", responseBytes: "
            + string Limits.MaximumResponseBytes
            + " } as const;"
        ]
        |> String.concat "\n"
        |> fun text -> Encoding.UTF8.GetBytes(text + "\n")
