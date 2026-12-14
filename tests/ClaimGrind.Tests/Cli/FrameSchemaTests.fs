module ClaimGrind.Tests.FrameSchemaTests

open ClaimGrind.Cli

open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open global.Json.Schema
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json
open ClaimGrind.TestSupport

let private schema shape =
    let root =
        JsonNode.Parse(WireWriter.bytes (SchemaJson.value "#/components/schemas/" shape))
        |> nonNull

    let definitions = JsonObject()

    for KeyValue(name, value) in CliSchemas.definitions do
        definitions[name] <-
            JsonNode.Parse(WireWriter.bytes (SchemaJson.value "#/components/schemas/" value))

    let components = JsonObject()
    components["schemas"] <- definitions
    root["components"] <- components
    Utf8SchemaValidation.build (root.ToJsonString())

let private examples response () =
    let direction = if response then "response" else "request"

    let selected =
        schema (
            if response then
                CliSchemas.response
            else
                CliSchemas.invocation
        )

    let path =
        Path.Combine(RepositoryRoot.find (), "tests/fixtures/examples/" + direction + "s.json")

    use fixture = JsonDocument.Parse(File.ReadAllBytes path)

    for example in fixture.RootElement.GetProperty("cases").EnumerateArray() do
        let frame = JsonObject()
        frame["endpoint"] <- JsonValue.Create(example.GetProperty("endpoint").GetString())
        let value = example.GetProperty("value")

        let termination =
            match example.GetProperty("endpoint").GetString() with
            | "session.terminateOwn"
            | "people.terminateSessions" -> true
            | _ -> false

        if response then
            match value.TryGetProperty "operationId" with
            | true, operation -> frame["operationId"] <- JsonNode.Parse(operation.GetRawText())
            | _ -> frame["operationId"] <- null

            frame["delivery"] <- JsonValue.Create "DELIVERED"
            frame["result"] <- JsonNode.Parse(value.GetRawText())
        else
            frame["input"] <- JsonNode.Parse(value.GetRawText())

            if termination then
                frame["installationId"] <- JsonValue.Create "90000000-0000-7000-8000-000000000001"

        let expected = example.GetProperty("valid").GetBoolean()
        let bytes = System.Text.Encoding.UTF8.GetBytes(frame.ToJsonString())

        let admitted =
            if response then
                Frames.decode bytes |> Result.isOk
            else
                Frames.admit bytes |> Result.isOk

        Expect.equal
            admitted
            expected
            ("Actual frame admission for "
             + example.GetProperty(if response then "name" else "id").GetString())

        use document = JsonDocument.Parse bytes

        Expect.equal
            (selected.Evaluate(document.RootElement).IsValid)
            expected
            "Independent frame schema agrees."

        if termination && not response && expected then
            frame.Remove "installationId" |> ignore
            use missing = JsonDocument.Parse(frame.ToJsonString())

            Expect.isFalse
                (selected.Evaluate(missing.RootElement).IsValid)
                "An offline termination frame requires a binding."

            Expect.isError
                (Frames.admit (System.Text.Encoding.UTF8.GetBytes(frame.ToJsonString())))
                "Runtime agrees."

            frame["installationId"] <- JsonValue.Create "90000000-0000-7000-8000-000000000001"

        frame["unexpectedMember"] <- JsonValue.Create true
        use changed = JsonDocument.Parse(frame.ToJsonString())

        Expect.isFalse
            (selected.Evaluate(changed.RootElement).IsValid)
            "Frame schemas reject extra outer members."

[<Tests>]
let tests =
    testList
        "offline frame schemas"
        [
            testCase "invocations derive every registry input" (examples false)
            testCase "reply frames derive every registry output" (examples true)
        ]
