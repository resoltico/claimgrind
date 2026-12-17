module ClaimGrind.ServerTests.RequestLogTests

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Net.Http
open System.Text
open System.Text.Json
open System.IO
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Http
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Server
open ClaimGrind.TestSupport.HandlerStub
open ClaimGrind.TestSupport.TestServerFixture

let private lines (text: string) =
    text.Split('\n', StringSplitOptions.RemoveEmptyEntries)

let private names (element: JsonElement) =
    element.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq

let private canaryLog () =
    task {
        use host = new Host(true)
        let! _ = host.Login()
        let! token = host.Token()
        host.ClearLog()
        let canary = "sensitive-canary-" + Guid.NewGuid().ToString("N")

        let input =
            Encoding.UTF8.GetBytes(
                "{\"target\":{\"kind\":\"REFERENCE\",\"caseReference\":\"" + canary + "\"}}"
            )

        let! status, _ = host.Call("case.get", input, token)
        Expect.equal status 200 "Reference-bearing request"
        Expect.equal (lines host.Log).Length 1 "Exactly one request line"
        use entry = JsonDocument.Parse((lines host.Log)[0])

        Expect.equal
            (names entry.RootElement)
            (set
                [
                    "endpoint"
                    "outcome"
                    "status"
                    "responseStarted"
                    "delivery"
                    "interruption"
                    "hostCode"
                    "gate"
                    "durationMs"
                    "actorId"
                    "operationId"
                    "correlation"
                    "edgeRequestId"
                ])
            "Closed field set"

        Expect.notEqual
            (entry.RootElement.GetProperty("correlation").GetGuid())
            Guid.Empty
            "Internal request correlation"

        Expect.isTrue
            (entry.RootElement.GetProperty("responseStarted").GetBoolean())
            "Written response headers"

        Expect.equal
            (entry.RootElement.GetProperty("delivery").GetString())
            "written"
            "Host delivery is recorded independently"

        Expect.isFalse (host.Log.Contains canary) "No case reference"
        host.ClearLog()
        host.HandlerStub.Error <- Some(InvalidOperationException canary)
        let! status, _ = host.Call("case.get", input, token)
        Expect.equal status 500 "Unexpected failure"
        Expect.isFalse (host.Log.Contains canary) "No body or exception message"
        let entries = lines host.Log |> Array.map (fun text -> JsonDocument.Parse text)

        try
            Expect.equal entries.Length 2 "One sanitized exception and one request"

            let error =
                entries
                |> Array.find (fun entry -> entry.RootElement.TryGetProperty("kind") |> fst)

            Expect.equal
                (names error.RootElement)
                (set [ "kind"; "exceptionType"; "stack" ])
                "Exception contains only type and method stack"

            Expect.isGreaterThan
                (error.RootElement.GetProperty("stack").GetArrayLength())
                0
                "Useful stack evidence"
        finally
            entries |> Array.iter _.Dispose()
    }
    |> _.GetAwaiter().GetResult()

let private receiptAuthorIsNotRequester () =
    task {
        use host = new Host(true)
        let! _ = host.Login()
        let! token = host.Token()
        let endpoint = Api.operationExecute
        let input = Array.copy commandInput

        let authorId = System.Guid.Parse "20000000-0000-4000-8000-000000000999"

        let accepted =
            { receipt operationId "WEB-001" with
                RecordedBy =
                    AuthorityRef.Actor(
                        ClaimGrind.TestSupport.DomainInputs.actorReference (
                            ActorId.create authorId |> Option.get
                        )
                    )
            }

        for representation in [ Representation.Data; Representation.Human ] do
            for outcome in
                [ ExecuteResult.Accepted accepted; ExecuteResult.AlreadyAccepted accepted ] do
                host.ClearLog()
                host.HandlerStub.Execute <- (fun _ -> Task.FromResult outcome)

                let! status, _ =
                    host.Call(endpoint.Token, input, token, representation = representation)

                Expect.equal status 200 "Mutation"
                use entry = JsonDocument.Parse((lines host.Log)[0])

                Expect.equal
                    (entry.RootElement.GetProperty("actorId").ValueKind)
                    JsonValueKind.Null
                    "A receipt author does not identify a requester in the handler stub"

                Expect.equal
                    (entry.RootElement.GetProperty("operationId").ValueKind)
                    JsonValueKind.String
                    "Validated request identity"
    }
    |> _.GetAwaiter().GetResult()

let private edgeCorrelation () =
    let credential = Array.init 32 byte
    let token = Convert.ToHexStringLower credential
    let context = Microsoft.AspNetCore.Http.DefaultHttpContext()
    context.Request.Headers["ClaimGrind-Edge-Request"] <- "0123456789abcdef0123456789abcdef"

    Expect.isNone
        (RequestLog.edgeRequestId (Some credential) context)
        "An untrusted edge cannot inject a key"

    context.Request.Headers["ClaimGrind-Edge-Token"] <- token

    Expect.equal
        (RequestLog.edgeRequestId (Some credential) context)
        (Some "0123456789abcdef0123456789abcdef")
        "Matching credential admits the closed edge identifier"

    context.Request.Headers["ClaimGrind-Edge-Request"] <- "synthetic-case-canary"

    Expect.isNone
        (RequestLog.edgeRequestId (Some credential) context)
        "Case or free text cannot enter correlation"

let private originGateDiagnostics () =
    for failure, expected in
        [
            GateFailure.OriginRejected, "ORIGIN_REJECTED"
            GateFailure.FetchMetadataRejected, "FETCH_METADATA_REJECTED"
            GateFailure.BearerOriginPresent, "BEARER_ORIGIN_PRESENT"
        ] do
        use sink = new StringWriter()
        use body = new MemoryStream()
        let context = DefaultHttpContext()
        context.Request.Path <- PathString "/api/context"
        context.Response.Body <- body

        RequestLog.middleware
            sink
            context
            (RequestDelegate(fun current ->
                (RouteSupport.gateFailure current failure).ExecuteAsync current))
        |> _.GetAwaiter().GetResult()

        use entry = JsonDocument.Parse((lines (sink.ToString()))[0])
        Expect.equal (entry.RootElement.GetProperty("gate").GetString()) expected "Gate kind"

        Expect.equal
            (entry.RootElement.GetProperty("hostCode").GetString())
            "ORIGIN_REJECTED"
            "Wire code is unchanged"

let private activityAfterCollectorRestart () =
    task {
        let endpoint = System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)
        use first = new System.Net.Sockets.UdpClient(endpoint)
        let address = (nonNull first.Client.LocalEndPoint) :?> System.Net.IPEndPoint

        let receiveGauge (collector: System.Net.Sockets.UdpClient) value =
            task {
                use limit = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds 3.)
                let expected = $"claimgrind.admission.active:{value}|g|#gate:csv_delivery"
                let mutable received = false

                while not received do
                    let! datagram = collector.ReceiveAsync limit.Token
                    received <- Encoding.UTF8.GetString(datagram.Buffer) = expected
            }

        use export =
            new MetricExport("127.0.0.1", address.Port, TimeSpan.FromMilliseconds 40.)

        do! export.StartAsync System.Threading.CancellationToken.None

        use held = AdmissionLease.observeWork AdmissionGate.CsvDelivery
        do! receiveGauge first 1
        first.Dispose()

        // Lose datagrams while the collector is absent. The lease spans the interruption.
        do! Task.Delay 150
        use replacement = new System.Net.Sockets.UdpClient(address)
        do! receiveGauge replacement 1

        held.Dispose()
        do! receiveGauge replacement 0
        do! export.StopAsync System.Threading.CancellationToken.None
    }

[<Tests>]
let tests =
    testList
        "request log"
        [
            testCaseTask
                "active admission snapshot recovers across a collector interruption"
                activityAfterCollectorRestart
            testCase "edge correlation admits only authenticated identifiers" edgeCorrelation
            testCase "origin gates retain their distinct diagnostic kinds" originGateDiagnostics
            testCase "closed request lines and exception stacks never contain the canary" canaryLog
            testCase
                "receipt authors are not inferred as current requesters"
                receiptAuthorIsNotRequester
        ]
    |> testSequenced
