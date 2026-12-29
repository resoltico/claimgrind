namespace ClaimGrind.Wire

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Json

open System.Net.Http

module ApiRouting =
    [<NoEquality; NoComparison>]
    type ApiRoute =
        | Endpoint of Route
        | Export
        | Attachment of AttachmentTransfer

    let routes =
        [
            for endpoint in Api.all do
                Api.path endpoint, Api.method endpoint, Endpoint endpoint
            ExportTransport.path, ExportTransport.method, Export
            for transfer in AttachmentTransport.all do
                AttachmentTransport.path transfer, AttachmentTransport.method, Attachment transfer
        ]

/// JSON and complete-object media share the installation and host failure contracts.
module OpenApi =
    let private prefix = "#/components/schemas/"
    let private text = JsonValue.String
    let private object = JsonValue.Object
    let private array = JsonValue.Array
    let private schema = SchemaJson.value prefix

    let private content shape =
        object [ "application/json", object [ "schema", schema shape ] ]

    let private hostContent status =
        object
            [
                "application/json",
                object
                    [
                        "schema",
                        object
                            [
                                "allOf",
                                array
                                    [
                                        schema HostFailureCodecs.reply.Schema
                                        schema (HostFailureCodecs.responseSchema status)
                                    ]
                            ]
                    ]
            ]

    let private header name required shape =
        object
            [
                "name", text name
                "in", text "header"
                "required", JsonValue.Boolean required
                "schema", schema shape
            ]

    let private representationHeader =
        object
            [
                "name", text Representation.HeaderName
                "in", text "header"
                "required", JsonValue.Boolean false
                "description",
                text
                    "Select HUMAN documents or DATA projections. Missing selects DATA. Send one case-sensitive token. Repeated, coalesced, or unknown selections refuse before dispatch. Binary reads and CSV refuse this field."
                "schema",
                object
                    [
                        "type", text "string"
                        "enum",
                        array (
                            Vocabulary.all Representation.vocabulary
                            |> List.map (Representation.token >> text)
                        )
                        "default", text (Representation.token Representation.defaultSelection)
                    ]
            ]

    let private security id =
        let cookie = [ "cookieAuth", array [] ]

        let interactive =
            if id = "session" then
                cookie
            else
                cookie @ [ "antiforgery", array [] ]

        let alternatives = [ object interactive ]

        let alternatives =
            if id = "session.logout" || id = "approval.start" then
                alternatives
            else
                alternatives @ [ object [ "bearerAuth", array [] ] ]

        array (
            if id = "session" then
                object [] :: alternatives
            else
                alternatives
        )

    let private hostResponses =
        HostFailureReason.all
        |> List.map HostFailureReason.status
        |> List.distinct
        |> List.sort
        |> List.map (fun status ->
            let code = status.ToString(System.Globalization.CultureInfo.InvariantCulture)
            let name = "Host" + code

            code,
            name,
            object
                [
                    "description", text ("HTTP " + code)
                    "content", hostContent status
                    if status = HostFailureReason.status HostFailureReason.MethodRejected then
                        "headers",
                        object
                            [
                                "Allow",
                                object
                                    [
                                        "required", JsonValue.Boolean true
                                        "schema", object [ "type", text "string" ]
                                    ]
                            ]
                    if status = HostFailureReason.status HostFailureReason.ContractMismatch then
                        "headers",
                        object
                            [
                                HostFailureReason.ContractIdentityHeader,
                                object
                                    [
                                        "description",
                                        text
                                            "The responding host's contract identity, available on CONTRACT_MISMATCH only."
                                        "schema", schema ResponseScalars.digest.Schema
                                    ]
                            ]
                ])

    let private requires name shape =
        object
            [
                "type", text "object"
                "required", array [ text name ]
                "properties", object [ name, shape ]
            ]

    let private temporaryReply =
        let details =
            object
                [
                    "allOf",
                    array
                        [
                            requires "kind" (object [ "const", text ApplicationReplyHttp.failed ])
                            requires
                                "fault"
                                (requires
                                    "code"
                                    (object [ "const", text ApplicationReplyHttp.temporaryFault ]))
                        ]
                ]

        object [ "anyOf", array [ details; requires "outcome" details ] ]

    let private unwitnessedReply =
        let details =
            requires "kind" (object [ "const", text ApplicationReplyHttp.unwitnessed ])

        object [ "anyOf", array [ details; requires "outcome" details ] ]

    let private applicationSchema output temporary =
        object
            [
                "allOf",
                array
                    [
                        schema output
                        if temporary then
                            temporaryReply
                        else
                            object [ "not", temporaryReply ]
                        object [ "not", unwitnessedReply ]
                    ]
            ]

    /// A change recorded but not yet anchored by the recovery witness. It is not final: the
    /// client sends the same request again after Retry-After seconds, which confirms it.
    let private unwitnessedResponse output =
        object
            [
                "description", text ("HTTP " + string ApplicationReplyHttp.unwitnessedStatus)
                "headers",
                object
                    [
                        "Retry-After",
                        object
                            [
                                "required", JsonValue.Boolean true
                                "schema",
                                object [ "type", text "integer"; "minimum", JsonValue.Integer 0L ]
                            ]
                    ]
                "content",
                object
                    [
                        "application/json",
                        object
                            [
                                "schema",
                                object [ "allOf", array [ schema output; unwitnessedReply ] ]
                            ]
                    ]
            ]

    let private ledgerExecutionResponses effect output =
        if effect = EndpointEffect.LedgerExecution then
            [ string ApplicationReplyHttp.unwitnessedStatus, unwitnessedResponse output ]
        else
            []

    let private applicationContent output =
        object [ "application/json", object [ "schema", applicationSchema output false ] ]

    let private withHostResponsesAnd extra output success =
        let failures =
            hostResponses
            |> List.map (fun (code, name, response) ->
                if name = "Host" + string ApplicationReplyHttp.temporaryStatus then
                    let admitted =
                        JsonValue.tryMember "content" response
                        |> Option.bind (JsonValue.tryMember "application/json")
                        |> Option.bind (JsonValue.tryMember "schema")
                        |> Option.get

                    code,
                    object
                        [
                            "description", text ("HTTP " + code)
                            "content",
                            object
                                [
                                    "application/json",
                                    object
                                        [
                                            "schema",
                                            object
                                                [
                                                    "oneOf",
                                                    array
                                                        [ admitted; applicationSchema output true ]
                                                ]
                                        ]
                                ]
                        ]
                else
                    code, object [ "$ref", text ("#/components/responses/" + name) ])

        object (("200", success) :: extra @ failures)

    let private withHostResponses output success = withHostResponsesAnd [] output success

    let private responses (endpoint: Route) =
        let output = endpoint.OutputSchema

        withHostResponsesAnd
            (ledgerExecutionResponses endpoint.Effect output)
            output
            (object
                [
                    "description", text "HTTP 200"
                    if Api.readRequiresApproval endpoint then
                        "headers",
                        object
                            [
                                Approval.ProofHeaderName,
                                object
                                    [
                                        "required", JsonValue.Boolean false
                                        "schema", schema ResponseScalars.nonempty.Schema
                                    ]
                            ]
                    "content", applicationContent output
                ])

    let private operation (endpoint: Route) =
        let parameters = [ header "ClaimGrind-Contract" true ResponseScalars.digest.Schema ]

        let parameters =
            if endpoint.Token = "session" then
                parameters
            else
                parameters
                @ [ header "X-ClaimGrind-Antiforgery" false ResponseScalars.nonempty.Schema ]

        let parameters =
            match endpoint.Id with
            | EndpointId.Actor _ ->
                parameters
                @ [
                    header
                        "ClaimGrind-Installation"
                        (Api.requiresInstallation endpoint)
                        Codec.uuid.Schema
                ]
            | EndpointId.Host _ -> parameters

        let parameters =
            if Api.requiresRepresentation endpoint then
                parameters @ [ representationHeader ]
            else
                parameters

        let parameters =
            if endpoint.Effect = EndpointEffect.LedgerExecution then
                parameters
                @ [ header Approval.HeaderName false ResponseScalars.nonempty.Schema ]
            elif Api.readRequiresApproval endpoint then
                parameters
                @ [
                    header Approval.HeaderName false ResponseScalars.nonempty.Schema
                    header Approval.IdHeaderName false Codec.uuid.Schema
                    header Approval.ProofHeaderName false ResponseScalars.nonempty.Schema
                ]
            else
                parameters

        let fields =
            [
                "operationId", text endpoint.Token
                "x-claimgrind-effect", text (EndpointEffect.token endpoint.Effect)
                "parameters", array parameters
                "security", security endpoint.Token
                "responses", responses endpoint
            ]

        object (
            if endpoint.Method = HttpMethod.Get then
                fields
            else
                fields
                @ [
                    "requestBody",
                    object
                        [
                            "required", JsonValue.Boolean true
                            "content", content endpoint.InputSchema
                        ]
                ]
        )

    /// CSV success and JSON failure are separate transport media, not semantic representations.
    let private exportOperation =
        let csvHeader required shape =
            object
                [
                    "x-claimgrind-csv-success-only", JsonValue.Boolean true
                    if required then
                        "x-claimgrind-csv-required", JsonValue.Boolean true
                    "schema", shape
                ]

        let response =
            object
                [
                    "description", text "HTTP 200"
                    "headers",
                    object
                        [
                            "Content-Length",
                            object
                                [
                                    "required", JsonValue.Boolean true
                                    "schema",
                                    object
                                        [
                                            "type", text "integer"
                                            "minimum", JsonValue.Integer 1L
                                            "maximum",
                                            JsonValue.Integer(
                                                int64 ExportTransport.MaximumObjectBytes
                                            )
                                        ]
                                ]
                            ExportTransport.installationHeader,
                            csvHeader true (schema Codec.uuid.Schema)
                            ExportTransport.requesterHeader,
                            csvHeader true (schema Codec.uuid.Schema)
                            "Content-Encoding", csvHeader true (object [ "const", text "identity" ])
                            ExportTransport.completeHeader,
                            csvHeader
                                true
                                (object
                                    [
                                        "type", text "string"
                                        "enum",
                                        array
                                            [
                                                text ExportTransport.completeValue
                                                text ExportTransport.continuingValue
                                            ]
                                    ])
                            ExportTransport.nextHeader,
                            object
                                [
                                    "x-claimgrind-csv-success-only", JsonValue.Boolean true
                                    "x-claimgrind-csv-required-when-continuing",
                                    JsonValue.Boolean true
                                    "schema",
                                    object
                                        [
                                            "type", text "string"
                                            "maxLength",
                                            JsonValue.Integer(
                                                int64 ExportTransport.maximumContinuationCharacters
                                            )
                                        ]
                                ]
                            "Content-Disposition", csvHeader true (object [ "type", text "string" ])
                        ]
                    "content",
                    object
                        [
                            ExportTransport.successMediaType,
                            object [ "schema", object [ "type", text "string" ] ]
                            "application/json",
                            object
                                [ "schema", applicationSchema ExportTransport.failure.Schema false ]
                        ]
                ]

        object
            [
                "operationId", text ExportTransport.token
                "x-claimgrind-effect", text (EndpointEffect.token EndpointEffect.Read)
                "parameters",
                array
                    [
                        header "ClaimGrind-Contract" true ResponseScalars.digest.Schema
                        header ExportTransport.installationHeader true Codec.uuid.Schema
                        header "X-ClaimGrind-Antiforgery" false ResponseScalars.nonempty.Schema
                        header
                            ExportTransport.pageSizeHeader
                            false
                            (Codec.integer 1L (int64 Paging.MaximumPageSize)).Schema
                        header
                            ExportTransport.afterHeader
                            false
                            (Codec.boundedText 1 ExportTransport.maximumContinuationCharacters)
                                .Schema
                    ]
                "security", security ExportTransport.token
                "requestBody",
                object
                    [
                        "required", JsonValue.Boolean true
                        "content", content ExportTransport.request.Schema
                    ]
                "responses", withHostResponses ExportTransport.failure.Schema response
            ]

    let private attachmentBinaryResponse transfer =
        let media =
            match transfer with
            | AttachmentTransfer.Download -> [ AttachmentTransport.downloadMediaType ]
            | AttachmentTransfer.Preview ->
                [
                    AttachmentTransport.pngMediaType
                    AttachmentTransport.jpegMediaType
                    AttachmentTransport.pdfMediaType
                ]
            | AttachmentTransfer.Upload -> invalidArg (nameof transfer) "Upload replies are JSON."

        let responseHeader shape =
            object [ "schema", shape; "x-claimgrind-binary-success-only", JsonValue.Boolean true ]

        object
            [
                "description", text "HTTP 200"
                "headers",
                object
                    [
                        "Content-Length",
                        schema (Schema.Integer(0L, int64 AttachmentLimits.FileBytes))
                        |> responseHeader
                        "Content-Encoding", schema (Schema.Const "identity") |> responseHeader
                        "ClaimGrind-Installation",
                        object
                            [
                                "required", JsonValue.Boolean true
                                "schema", schema Codec.uuid.Schema
                            ]
                        AttachmentTransport.requesterHeader,
                        schema Codec.uuid.Schema |> responseHeader
                        AttachmentTransport.caseHeader, schema Codec.uuid.Schema |> responseHeader
                        AttachmentTransport.attachmentHeader,
                        schema Codec.uuid.Schema |> responseHeader
                        AttachmentTransport.digestHeader,
                        object
                            [
                                "type", text "string"
                                "pattern", text "^sha-256=:[A-Za-z0-9+/]{43}=:$"
                            ]
                        |> responseHeader
                        "Cache-Control",
                        schema (Schema.Const "no-store, no-transform, max-age=0") |> responseHeader
                        if transfer = AttachmentTransfer.Download then
                            "Content-Disposition",
                            object
                                [
                                    "type", text "string"
                                    "pattern", text AttachmentTransport.dispositionPattern
                                ]
                            |> responseHeader
                    ]
                "content",
                object (
                    ("application/json",
                     object [ "schema", applicationSchema AttachmentTransport.failure.Schema false ])
                    :: (media |> List.map (fun mediaType -> mediaType, object []))
                )
            ]

    let private attachmentUploadContent =
        let encoding media filename =
            object [ "contentType", text media; "x-claimgrind-filename", text filename ]

        let uploadTask =
            ClaimGrind.Domain.Tasks.Registry.clientDeclarations
            |> List.filter (fun declaration ->
                declaration.Execution = TaskExecution.AttachmentUpload)
            |> List.exactlyOne
            |> _.Id
            |> TaskId.token

        let manifest =
            object
                [
                    "allOf",
                    array
                        [
                            schema Api.operationExecute.Input.Schema
                            object
                                [
                                    "properties",
                                    object [ "task", object [ "const", text uploadTask ] ]
                                ]
                        ]
                ]

        object
            [
                AttachmentTransport.multipartMediaType,
                object
                    [
                        "schema",
                        object
                            [
                                "type", text "object"
                                "required",
                                array (
                                    List.map
                                        text
                                        [
                                            AttachmentTransport.manifestPartName
                                            AttachmentTransport.filePartName
                                        ]
                                )
                                "additionalProperties", JsonValue.Boolean false
                                "properties",
                                object
                                    [
                                        AttachmentTransport.manifestPartName, manifest
                                        AttachmentTransport.filePartName,
                                        object [ "type", text "string"; "format", text "binary" ]
                                    ]
                            ]
                        "encoding",
                        object
                            [
                                AttachmentTransport.manifestPartName,
                                encoding
                                    AttachmentTransport.manifestMediaType
                                    AttachmentTransport.manifestFileName
                                AttachmentTransport.filePartName,
                                encoding
                                    AttachmentTransport.downloadMediaType
                                    AttachmentTransport.fileName
                            ]
                        "x-claimgrind-part-order",
                        array (
                            List.map
                                text
                                [
                                    AttachmentTransport.manifestPartName
                                    AttachmentTransport.filePartName
                                ]
                        )
                        "x-claimgrind-max-request-byte-length",
                        JsonValue.Integer(
                            int64 (
                                AttachmentTransport.maximumUploadBytes Limits.MaximumRequestBytes
                            )
                        )
                    ]
            ]

    let private attachmentOperation transfer =
        let id = AttachmentTransport.token transfer
        let upload = transfer = AttachmentTransfer.Upload

        let result =
            if upload then
                withHostResponsesAnd
                    (ledgerExecutionResponses
                        EndpointEffect.LedgerExecution
                        Api.operationExecute.Output.Schema)
                    Api.operationExecute.Output.Schema
                    (object
                        [
                            "description", text "HTTP 200"
                            "headers",
                            object
                                [
                                    "ClaimGrind-Installation",
                                    object
                                        [
                                            "required", JsonValue.Boolean true
                                            "schema", schema Codec.uuid.Schema
                                        ]
                                ]
                            "content", applicationContent Api.operationExecute.Output.Schema
                        ])
            else
                withHostResponses
                    AttachmentTransport.failure.Schema
                    (attachmentBinaryResponse transfer)

        object
            [
                "operationId", text id
                "x-claimgrind-effect",
                text (
                    EndpointEffect.token (
                        if upload then
                            EndpointEffect.LedgerExecution
                        else
                            EndpointEffect.Read
                    )
                )
                "parameters",
                array
                    [
                        header "ClaimGrind-Contract" true ResponseScalars.digest.Schema
                        header "ClaimGrind-Installation" true Codec.uuid.Schema
                        header "X-ClaimGrind-Antiforgery" false ResponseScalars.nonempty.Schema
                        if upload then
                            representationHeader
                    ]
                "security", security id
                "requestBody",
                object
                    [
                        "required", JsonValue.Boolean true
                        "content",
                        if upload then
                            attachmentUploadContent
                        else
                            content AttachmentTransport.request.Schema
                    ]
                "responses", result
            ]

    let private securitySchemes =
        object
            [
                "cookieAuth",
                object
                    [
                        "type", text "apiKey"
                        "in", text "cookie"
                        "name", text "__Host-ClaimGrindSession"
                    ]
                "antiforgery",
                object
                    [
                        "type", text "apiKey"
                        "in", text "header"
                        "name", text "X-ClaimGrind-Antiforgery"
                    ]
                "bearerAuth", object [ "type", text "http"; "scheme", text "bearer" ]
            ]

    let definitions =
        let roots =
            (Api.all
             |> List.collect (fun endpoint -> [ endpoint.InputSchema; endpoint.OutputSchema ]))
            @ [
                ExportTransport.request.Schema
                ExportTransport.failure.Schema
                AttachmentTransport.request.Schema
                AttachmentTransport.failure.Schema
            ]

        Api.all
        |> List.fold
            (fun state endpoint ->
                SchemaDefinitions.merge
                    state
                    (SchemaDefinitions.merge endpoint.InputDefinitions endpoint.OutputDefinitions))
            (SchemaDefinitions.merge
                HostFailureCodecs.reply.Definitions
                ([
                    ExportTransport.request.Definitions
                    ExportTransport.failure.Definitions
                    AttachmentTransport.request.Definitions
                    AttachmentTransport.failure.Definitions
                 ]
                 |> List.fold SchemaDefinitions.merge Map.empty))
        |> fun definitions ->
            SchemaJson.reachable definitions (HostFailureCodecs.reply.Schema :: roots)

    let document =
        object
            [
                "openapi", text "3.1.0"
                "x-claimgrind-json-profile", HttpJson.profile
                "x-claimgrind-operation-settlement",
                object (
                    Vocabulary.all ReplyKind.vocabulary
                    |> List.map (fun kind ->
                        ReplyKind.token kind,
                        (ChangeConsequence.reply kind |> fst).Settlement
                        |> OperationSettlement.token
                        |> text)
                )
                "jsonSchemaDialect", text "https://json-schema.org/draft/2020-12/schema"
                "info", object [ "title", text "ClaimGrind"; "version", text "1" ]
                "paths",
                object (
                    ApiRouting.routes
                    |> List.map (fun (path, method, target) ->
                        let declaration =
                            match target with
                            | ApiRouting.Endpoint endpoint -> operation endpoint
                            | ApiRouting.Export -> exportOperation
                            | ApiRouting.Attachment transfer -> attachmentOperation transfer

                        path, object [ method.Method.ToLowerInvariant(), declaration ])
                )
                "components",
                object
                    [
                        "securitySchemes", securitySchemes
                        "responses",
                        object (
                            hostResponses |> List.map (fun (_, name, response) -> name, response)
                        )
                        "schemas",
                        object (
                            definitions
                            |> Map.toList
                            |> List.map (fun (name, shape) -> name, schema shape)
                        )
                    ]
            ]
