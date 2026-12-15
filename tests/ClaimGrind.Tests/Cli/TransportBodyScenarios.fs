module ClaimGrind.Tests.TransportBodyScenarios

open ClaimGrind.CommandLine

open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Json


open System
open System.IO
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Cli
open CliTransportFixture
open ClaimGrind.Tests.TransportFailureScenarios


let internal successfulBody endpoint invocation =
    let tag =
        if (frameEndpoint invocation |> Api.executesLedger) then
            "ACCEPTED"
        else
            "SUCCEEDED"

    samples endpoint
    |> List.map (echoedBody invocation)
    |> List.find (fun body ->
        use document = JsonDocument.Parse(ReadOnlyMemory body)

        document.RootElement.GetProperty("outcome").GetProperty("kind").GetString() = tag
        && (result invocation body |> Result.isOk))

let internal mediaVariants () =
    for endpoint in [ "case.get"; "operation.execute" ] do
        let invocation = frame endpoint

        for status, body, exit in
            [
                200, successfulBody endpoint invocation, 0
                500, HostFailureCodecs.encode HostFailureReason.BeforeDispatchFailed, 3
            ] do
            use canonical = new Handler(fun _ -> Task.FromResult(response status body))
            let expected = send canonical invocation
            Expect.equal expected.ExitCode exit "Canonical result and delivery exit"

            for media in
                [ "application/json"; "APPLICATION/JSON"; "Application/Json; charset=utf-8" ] do
                use handler =
                    new Handler(fun _ ->
                        let message = response status body

                        message.Content.Headers.ContentType <-
                            System.Net.Http.Headers.MediaTypeHeaderValue.Parse media

                        Task.FromResult message)

                let actual = send handler invocation
                Expect.equal actual.ExitCode expected.ExitCode "Media casing retains exit"

                Expect.equal
                    actual.Bytes
                    expected.Bytes
                    "Typed result and delivery remain identical"

let internal mixedMediaRefusals () =
    for endpoint in [ "case.get"; "operation.execute" ] do
        let invocation = frame endpoint

        let expected =
            if (frameEndpoint invocation |> Api.executesLedger) then
                4
            else
                3

        for media in [ Some "Application/JSON"; Some "text/plain"; None ] do
            for status, body in
                [
                    200, bytes "{"
                    200, bytes "{}"
                    403, HostFailureCodecs.encode HostFailureReason.SessionRejected
                ] do
                use handler =
                    new Handler(fun _ ->
                        let message = response status body

                        message.Content.Headers.ContentType <-
                            media
                            |> Option.map System.Net.Http.Headers.MediaTypeHeaderValue.Parse
                            |> Option.toObj

                        Task.FromResult message)

                Expect.equal
                    (send handler invocation).ExitCode
                    expected
                    "Invalid replies fail without a conclusive business reply"

let internal absentJsonMedia () =
    for endpoint in [ "case.get"; "operation.execute" ] do
        let invocation = frame endpoint
        let body = successfulBody endpoint invocation

        let expected =
            if (frameEndpoint invocation |> Api.executesLedger) then
                4
            else
                3

        for media in [ Some "text/plain"; None ] do
            use handler =
                new Handler(fun _ ->
                    let message = response 200 body

                    message.Content.Headers.ContentType <-
                        media
                        |> Option.map System.Net.Http.Headers.MediaTypeHeaderValue.Parse
                        |> Option.toObj

                    Task.FromResult message)

            Expect.equal (send handler invocation).ExitCode expected "JSON media is required"

let internal mixedCaseJsonMedia () =
    let invocation = frame "operation.execute"
    let body = successfulBody "operation.execute" invocation

    use handler =
        new Handler(fun _ ->
            let message = response 200 body

            message.Content.Headers.ContentType <-
                System.Net.Http.Headers.MediaTypeHeaderValue "Application/JSON"

            Task.FromResult message)

    Expect.equal
        (send handler invocation).ExitCode
        0
        "JSON media type admission is case-insensitive"

let internal responseBounds () =
    for endpoint in [ "case.get"; "operation.execute" ] do
        let invocation = frame endpoint
        let executesLedger = (frameEndpoint invocation |> Api.executesLedger)

        use oversize =
            new Handler(fun _ ->
                Task.FromResult(
                    response
                        200
                        (Array.create (RemoteServiceCall.MaximumResponseBytes + 1) (byte ' '))
                ))

        Expect.equal
            (send oversize invocation).ExitCode
            (if executesLedger then 4 else 3)
            "Response buffering is bounded"

        use media =
            new Handler(fun _ ->
                let message =
                    response 500 (HostFailureCodecs.encode HostFailureReason.BeforeDispatchFailed)

                message.Content.Headers.ContentType <-
                    System.Net.Http.Headers.MediaTypeHeaderValue "text/html"

                Task.FromResult message)

        Expect.equal
            (send media invocation).ExitCode
            (if executesLedger then 4 else 3)
            "Wrong media type cannot settle a mutation"

let internal nearFrameLimitBody endpoint failure =
    let original =
        if failure then
            HostFailureCodecs.encode HostFailureReason.BeforeDispatchFailed
        else
            samples endpoint
            |> List.find (fun body ->
                use document = JsonDocument.Parse(ReadOnlyMemory<byte> body)

                document.RootElement.GetProperty("outcome").GetProperty("kind").GetString() =
                    "REJECTED")

    let node = System.Text.Json.Nodes.JsonNode.Parse(original) |> nonNull

    let target =
        if failure then
            node
        else
            node["outcome"] |> nonNull |> fun outcome -> outcome["rejection"] |> nonNull

    target["message"] <- System.Text.Json.Nodes.JsonValue.Create("x")
    let baseline = node.ToJsonString() |> bytes

    target["message"] <-
        System.Text.Json.Nodes.JsonValue.Create(
            String('a', Limits.MaximumResponseBytes - baseline.Length - 31)
        )

    node.ToJsonString() |> bytes

let internal frameResponseBounds () =
    for endpoint in [ "case.get"; "operation.execute" ] do
        for failure in [ false; true ] do
            let body = nearFrameLimitBody endpoint failure
            let invocation = frame endpoint
            let selected = frameEndpoint invocation

            Expect.equal
                body.Length
                (Limits.MaximumResponseBytes - 32)
                "The HTTP body is within its own bound."

            if failure then
                Expect.isError
                    (HostFailureCodecs.decode body)
                    "Host failures reject injected prose."
            else
                Expect.isError
                    (result invocation body)
                    "Structured refusals reject an injected prose member."

            use handler =
                new Handler(fun _ -> Task.FromResult(response (if failure then 500 else 200) body))

            let reply = send handler invocation

            Expect.equal
                reply.ExitCode
                (if Api.executesLedger selected then 4 else 3)
                "An unencodable response cannot settle a mutation."

            Expect.isLessThanOrEqual
                reply.Bytes.Length
                Limits.MaximumResponseBytes
                "The delivered frame stays bounded."

            let frame = Frames.decode reply.Bytes |> CaseBuilders.accepted

            match frame.Result with
            | FrameResult.LocalFailure CliFailure.InvalidResponse -> ()
            | _ ->
                failtest "An invalid response must produce a bounded InvalidResponse local failure."


            Expect.equal
                frame.Delivery
                DeliveryState.Uncertain
                "The frame retains that dispatch occurred without an admitted reply."

let internal frameResponseAtMaximum () =
    let original =
        samples "case.get"
        |> List.find (fun body ->
            use document = JsonDocument.Parse(ReadOnlyMemory<byte> body)

            document.RootElement.GetProperty("representation").GetString() = "HUMAN"
            && document.RootElement.GetProperty("outcome").GetProperty("kind").GetString() =
                "SUCCEEDED")

    let node = System.Text.Json.Nodes.JsonNode.Parse original |> nonNull
    let data = node["outcome"] |> nonNull
    let document = data["document"] |> nonNull
    let screen = document["screen"] |> nonNull
    let regions = System.Text.Json.Nodes.JsonArray()
    let values = ResizeArray<System.Text.Json.Nodes.JsonNode>()

    for group in 1..30 do
        let region =
            System.Text.Json.Nodes.JsonNode.Parse
                """{"role":"FACTS","content":{"kind":"ENTRIES","entries":[]}}"""
            |> nonNull

        let content = region["content"] |> nonNull
        let entries = (content["entries"] |> nonNull).AsArray()

        for item in 1..40 do
            let entry =
                System.Text.Json.Nodes.JsonNode.Parse
                    """{"key":"fact","labelId":"label.details","prominence":"PRIMARY","value":{"kind":"TEXT","value":""}}"""
                |> nonNull

            entry["key"] <- System.Text.Json.Nodes.JsonValue.Create(sprintf "fact-%d-%d" group item)
            values.Add(entry["value"] |> nonNull)
            entries.Add entry

        regions.Add region

    screen["regions"] <- regions
    let remaining = 4194304 - (node.ToJsonString() |> bytes).Length

    for index in 0 .. values.Count - 1 do
        let length =
            remaining / values.Count + (if index < remaining % values.Count then 1 else 0)

        values[index]["value"] <- System.Text.Json.Nodes.JsonValue.Create(String('x', length))

    let body = node.ToJsonString() |> bytes
    Expect.equal body.Length 4194304 "The independently authored reply fills the HTTP cap"

    let invocation = frame "case.get" |> Frames.withRepresentation Representation.Human
    use handler = new Handler(fun _ -> Task.FromResult(response 200 body))
    let reply = send handler invocation
    Expect.equal reply.ExitCode 0 "A complete valid maximum-size HTTP reply is deliverable"
    Expect.isGreaterThan reply.Bytes.Length 4194304 "The response frame needs additional headroom"
    Expect.isOk (Frames.decode reply.Bytes) "The response codec admits its complete maximum reply"
