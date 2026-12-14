namespace ClaimGrind.Cli

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

/// Offline frame schemas derive endpoint payloads from the same registry as admission.
module CliSchemas =
    let invocation =
        Api.all
        |> List.map (fun endpoint ->
            Schema.Object(
                ([ "endpoint", Schema.Const endpoint.Token; "input", endpoint.InputSchema ]
                 @ (if Frames.acceptsInstallationBinding endpoint then
                        [ "installationId", Codec.uuid.Schema ]
                    else
                        [])),
                (if
                     Frames.acceptsInstallationBinding endpoint
                     && not (Api.terminatesSessions endpoint)
                 then
                     [ "installationId" ]
                 else
                     [])
            ))
        |> fun variants -> Schema.OneOf(variants, None)

    let private failures =
        [
            HostFailureCodecs.reply.Schema
            Schema.Object([ "localFailure", Frames.failureCodec.Schema ], [])
        ]

    let private frame endpoint delivery results =
        Schema.Object(
            [
                "endpoint", endpoint
                "operationId", (Codec.nullable Codec.uuid).Schema
                "delivery", delivery
                "result", Schema.OneOf(results, None)
            ],
            []
        )

    let response =
        let delivery =
            Vocabulary.tokens DeliveryState.vocabulary
            |> List.map Schema.Const
            |> fun variants -> Schema.OneOf(variants, None)

        let preparation =
            Schema.Object([ "preparationFailure", Frames.preparationCodec.Schema ], [])

        let endpoints =
            Api.all
            |> List.collect (fun endpoint ->
                let token = Schema.Const endpoint.Token

                [
                    frame token delivery (endpoint.OutputSchema :: failures)
                    frame token (Schema.Const "NOT_SENT") [ preparation ]
                ])

        Schema.OneOf(frame Schema.Null delivery failures :: endpoints, None)

    let framing name =
        match name with
        | "invocation"
        | "response" ->
            let invocation = name = "invocation"

            JsonValue.Object
                [
                    "maximumBytes",
                    JsonValue.Integer(
                        int64 (
                            if invocation then
                                FrameReader.MaximumBytes
                            else
                                Frames.maximumReplyBytes
                        )
                    )
                    "maximumDepth", JsonValue.Integer(int64 Frames.maximumDepth)
                    "delimiter",
                    JsonValue.String(
                        if invocation then
                            "Batch: LF excluded, CR counts. EOF may end the last frame. Call: entire stdin counts."
                        else
                            "One LF after each frame, excluded from the byte limit."
                    )
                    "payloadProfile", HttpJson.profile
                ]
            |> Some
        | _ -> None

    let internal recoveryList =
        Codec.record (fun records damaged ->
            {
                Records = records
                Damaged = int damaged
            })
        |> Codec.field
            "recovery"
            _.Records
            (Codec.list System.Int32.MaxValue RecoveryJournal.identityCodec)
        |> Codec.field
            "damaged"
            (fun listing -> int64 listing.Damaged)
            (Codec.integer 0L (int64 System.Int32.MaxValue))
        |> Codec.fixedField "status" "NOT_CHECKED"
        |> Codec.build
        |> Codec.named "RecoveryList"

    let definitions =
        SchemaDefinitions.merge OpenApi.definitions Frames.failureCodec.Definitions
        |> fun definitions ->
            SchemaDefinitions.merge definitions Frames.preparationCodec.Definitions
        |> fun definitions -> SchemaJson.reachable definitions [ invocation; response ]

    /// Named exports are shared by schema admission, help and lookup.
    let named =
        Map.ofList
            [
                "session.request", (Api.session.Input.Schema, Api.session.Input.Definitions)
                "invocation", (invocation, definitions)
                "response", (response, definitions)
                "recovery", (recoveryList.Schema, recoveryList.Definitions)
                "host-failure",
                (HostFailureCodecs.reply.Schema, HostFailureCodecs.reply.Definitions)
            ]

    let names =
        [
            "openapi"
            yield! Map.keys named
            for endpoint in Api.all do
                if Api.id endpoint <> "session" then
                    Api.id endpoint + ".request"

                Api.id endpoint + ".response"
            yield! Map.keys OpenApi.definitions
        ]
        |> List.distinct
        |> List.sort
