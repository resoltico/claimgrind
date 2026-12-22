module ClaimGrind.AcceptanceTests.FrontConnectionTests

open System
open System.Diagnostics
open System.IO
open System.Net.Security
open System.Net.Sockets
open System.Text
open System.Threading.Tasks
open Expecto

/// A TLS connection to the published front. The test probes only how long the front keeps the
/// connection, so it does not check the fixture's certificate.
let private connect (front: Uri) =
    task {
        let client = new TcpClient()
        do! client.ConnectAsync("127.0.0.1", front.Port)

        let stream =
            new SslStream(
                client.GetStream(),
                false,
                RemoteCertificateValidationCallback(fun _ _ _ _ -> true)
            )

        do!
            stream.AuthenticateAsClientAsync(
                SslClientAuthenticationOptions(TargetHost = front.Host)
            )

        return client, stream
    }

/// Waits until the front closes the connection or answers, and returns how long that took.
let private untilClosed (stream: SslStream) (started: Stopwatch) (trickle: unit -> Task) =
    task {
        let buffer = Array.zeroCreate<byte> 4096
        let read = stream.ReadAsync(buffer, 0, buffer.Length)
        let limit = TimeSpan.FromSeconds 30.

        while not read.IsCompleted && started.Elapsed < limit do
            do! trickle ()

        try
            let! _ = read.WaitAsync(TimeSpan.FromSeconds 1.)
            ()
        with
        | :? IOException
        | :? TimeoutException -> ()

        return started.Elapsed
    }

let private slowClients () =
    task {
        use fixture = new PublishedFixture.Fixture()
        do! fixture.Start()
        // Requests name the public origin but go to the front itself, not the fixture's relay.
        let origin = Uri fixture.Origin
        let front = Uri fixture.Backend

        // Request headers that never finish.
        let! client, stream = connect front
        use _client = client
        use _stream = stream
        let started = Stopwatch.StartNew()

        do!
            stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"GET /api/session HTTP/1.1\r\nHost: {origin.Authority}\r\n"
                )
            )

        let! headers = untilClosed stream started (fun () -> Task.Delay 100)

        // At least the timeout passes first, so the front did wait for the headers.
        Expect.isGreaterThan
            headers
            (TimeSpan.FromSeconds 9.)
            "The front waits out its header timeout"

        Expect.isLessThan
            headers
            (TimeSpan.FromSeconds 15.)
            $"The front ends a request whose headers never finish ({headers.TotalSeconds:F1} s)"

        // A body sent at 300 bytes a second, as the field probe sent it.
        let! client, stream = connect front
        use _client = client
        use _stream = stream

        do!
            stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"POST /api/operation.execute HTTP/1.1\r\nHost: {origin.Authority}\r\nContent-Type: application/json\r\nContent-Length: 65000\r\nOrigin: {origin.GetLeftPart UriPartial.Authority}\r\nSec-Fetch-Site: same-origin\r\n\r\n{{"
                )
            )

        let started = Stopwatch.StartNew()

        let! body =
            untilClosed stream started (fun () ->
                task {
                    try
                        do! stream.WriteAsync(ReadOnlyMemory(Array.create 300 'a'B))
                    with :? IOException ->
                        ()

                    do! Task.Delay 1000
                })

        // The data rate's grace passes first, so the front was reading the body. The writer ends a
        // JSON body after 10 seconds; only the front's data rate ends it sooner.
        Expect.isGreaterThan
            body
            (TimeSpan.FromSeconds 4.)
            "The front read the body during its grace"

        Expect.isLessThan
            body
            (TimeSpan.FromSeconds 9.)
            $"The front drops a body slower than its minimum data rate ({body.TotalSeconds:F1} s)"

        fixture.Complete()
    }

[<Tests>]
let tests =
    testList
        "front connection limits"
        [
            testCaseAsync
                "slow clients lose their connections"
                (async { do! slowClients () |> Async.AwaitTask })
        ]
