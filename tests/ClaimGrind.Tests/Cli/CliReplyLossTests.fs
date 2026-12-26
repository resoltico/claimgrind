module ClaimGrind.Tests.CliReplyLossTests

open ClaimGrind.CommandLine

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Net.Security
open System.Net.Sockets
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Cli
open CliTransportFixture

let private certificate () =
    use key = RSA.Create(2048)

    let request =
        CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)

    let names = SubjectAlternativeNameBuilder()
    names.AddIpAddress IPAddress.Loopback
    request.CertificateExtensions.Add(names.Build())

    request.CreateSelfSigned(
        DateTimeOffset.UtcNow.AddMinutes(-1.),
        DateTimeOffset.UtcNow.AddMinutes(10.)
    )

let private receiveHeaders (stream: SslStream) (cancelled: CancellationToken) =
    task {
        use headers = new MemoryStream()
        let one = Array.zeroCreate<byte> 1
        let mutable complete = false

        while not complete && headers.Length < 8192L do
            let! count = stream.ReadAsync(one.AsMemory(), cancelled)

            if count = 0 then
                failwith "Request ended before headers."

            headers.WriteByte one[0]
            let current = headers.ToArray()

            complete <-
                current.Length >= 4
                && current[current.Length - 4 ..] = [| 13uy; 10uy; 13uy; 10uy |]

        if not complete then
            failwith "Request headers exceeded fixture bound."

        return Encoding.ASCII.GetString(headers.ToArray())
    }

let private receiveRequest (stream: SslStream) (cancelled: CancellationToken) =
    task {
        let! text = receiveHeaders stream cancelled

        let length =
            text.Split("\r\n")
            |> Array.pick (fun line ->
                if line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) then
                    Some(Int32.Parse((line.Split(':')[1]).Trim()))
                else
                    None)

        let body = Array.zeroCreate<byte> length
        do! stream.ReadExactlyAsync(body.AsMemory(), cancelled)
        return text, body
    }

/// Sends one invocation to a TLS peer that answers each connection in turn and then closes it.
let private exchanges invocation (serve: (SslStream -> CancellationToken -> Task<'received>) list) =
    use signed = certificate ()
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

    let received =
        task {
            let received = ResizeArray()

            for answer in serve do
                use! socket = listener.AcceptTcpClientAsync(timeout.Token)
                use secure = new SslStream(socket.GetStream(), false)

                do!
                    secure.AuthenticateAsServerAsync(
                        SslServerAuthenticationOptions(ServerCertificate = signed),
                        timeout.Token
                    )

                let! value = answer secure timeout.Token
                received.Add value

            return List.ofSeq received
        }

    use handler = new HttpClientHandler(AllowAutoRedirect = false)

    handler.ServerCertificateCustomValidationCallback <-
        Func<_, _, _, _, _>(fun _ presented _ errors ->
            match presented with
            | null -> false
            | presented ->
                errors = SslPolicyErrors.RemoteCertificateChainErrors
                && presented.RawData = signed.RawData)

    use client = new HttpClient(handler)
    client.Timeout <- TimeSpan.FromSeconds 5.
    let mutable dispatched = false

    let reply =
        RemoteServiceCall.send
            client
            {
                InstallationId = Some(System.Guid.Parse "90000000-0000-4000-8000-000000000001")
                Service = (Uri($"https://127.0.0.1:{port}/"))
                Authorization = (AuthenticationHeaderValue("Bearer", "synthetic-token"))
            }
            invocation
            (fun () -> dispatched <- true)
            timeout.Token
        |> _.GetAwaiter().GetResult()

    Expect.isTrue dispatched "Dispatch marker was reached"
    received.GetAwaiter().GetResult(), reply

let private exchange invocation serve =
    let received, reply = exchanges invocation [ serve ]
    List.exactlyOne received, reply

let private physicalReplyLoss () =
    let invocation = peopleFrame ()
    // Disposing the TLS connection delivers no HTTP status or response body.
    let (headers, body), reply = exchange invocation receiveRequest

    Expect.stringStarts
        headers
        "POST /api/operation.execute HTTP/1.1"
        "Actual mutation reached peer"

    Expect.equal body (Frames.inputBytes invocation) "Entire original request reached peer"
    Expect.equal reply.ExitCode 4 "Reply loss cannot establish commit outcome"
    Expect.isOk (Frames.decode reply.Bytes) "Uncertainty has an admitted reply"

let private answer status (stream: SslStream) (cancelled: CancellationToken) =
    task {
        let body = """{"hostFailure":{"code":"SESSION_REJECTED","phase":"NOT_STARTED"}}"""

        do!
            stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\n"
                    + $"Connection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}"
                ),
                cancelled
            )
    }

let private fileUpload () =
    peopleFrame ()
    |> Frames.withUpload (Some(Array.zeroCreate<byte> AttachmentLimits.FileBytes))

let private refusalOf (reply: CliReply) =
    Expect.stringContains
        (Encoding.UTF8.GetString reply.Bytes)
        "SESSION_REJECTED"
        "The refusal reaches the person"

/// A server may refuse an upload from its headers and close without reading the file.
let private refusedUpload () =
    let headers, reply =
        exchange (fileUpload ()) (fun stream cancelled ->
            task {
                let! headers = receiveHeaders stream cancelled
                do! answer "401 Unauthorized" stream cancelled
                return headers
            })

    refusalOf reply
    Expect.stringContains headers "Expect: 100-continue" "The client asks before it sends the file"

let private wholeUpload stream cancelled =
    task {
        let! headers, body = receiveRequest stream cancelled
        do! answer "401 Unauthorized" stream cancelled
        return headers, body
    }

/// A proxy may keep the question to itself; the file then follows without an answer.
let private unansweredQuestion () =
    let (_, body), reply = exchange (fileUpload ()) wholeUpload
    Expect.isGreaterThan body.Length AttachmentLimits.FileBytes "The whole upload arrived"
    refusalOf reply

let private refusedQuestion () =
    let invocation = fileUpload ()

    let received, reply =
        exchanges
            invocation
            [
                (fun stream cancelled ->
                    task {
                        let! headers = receiveHeaders stream cancelled
                        do! answer "417 Expectation Failed" stream cancelled
                        return headers, Array.empty
                    })
                wholeUpload
            ]

    let headers, body = List.last received
    Expect.isFalse (headers.Contains "Expect:") "The second attempt does not ask"
    Expect.isGreaterThan body.Length AttachmentLimits.FileBytes "The whole upload arrived"

    // It carries the first attempt's operation ID, so that a change cannot be recorded twice.
    Expect.isGreaterThanOrEqual
        (body.AsSpan().IndexOf(ReadOnlySpan(Frames.inputBytes invocation)))
        0
        "The same request"

    refusalOf reply

[<Tests>]
let tests =
    testList
        "CLI TLS reply loss"
        [
            testCase
                "complete dispatched mutation and dropped TLS reply produce exit four"
                physicalReplyLoss
            testCase "an upload refused before its file is sent keeps its reason" refusedUpload
            testCase "an upload whose question nobody answers is sent" unansweredQuestion
            testCase "an upload whose question is refused is sent without it" refusedQuestion
        ]
