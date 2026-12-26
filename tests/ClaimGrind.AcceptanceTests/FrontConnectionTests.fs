module ClaimGrind.AcceptanceTests.FrontConnectionTests

open System
open System.Diagnostics
open System.IO
open System.Net.Security
open System.Net.Sockets
open System.Text
open System.Threading.Tasks
open ClaimGrind.Wire
open Expecto

/// A TLS connection to the published front. The test probes only how long the front keeps the
/// connection, so it does not check the fixture's certificate.
let rec private connect (front: Uri) = connectAs front front.Host

/// The same, asking TLS for `serverName`.
and private connectAs (front: Uri) (serverName: string) =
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
                SslClientAuthenticationOptions(TargetHost = serverName)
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

        // A body sent at 300 bytes a second, as the field probe sent it. The client is signed in, because
        // the writer refuses any other from the headers and the front then never asks for the body.
        let! token = fixture.ServiceToken()
        let! client, stream = connect front
        use _client = client
        use _stream = stream

        do!
            stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    String.concat
                        "\r\n"
                        [
                            "POST /api/operation.execute HTTP/1.1"
                            $"Host: {origin.Authority}"
                            $"Authorization: Bearer {token}"
                            $"ClaimGrind-Contract: {ContractIdentity.value}"
                            "ClaimGrind-Representation: DATA"
                            $"ClaimGrind-Installation: {Guid.NewGuid()}"
                            "Content-Type: application/json"
                            "Content-Length: 65000"
                            ""
                            "{"
                        ]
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

/// One request for `/health/live` over TLS that asks for `serverName`: the status line, or None
/// when the handshake fails or the front closes the connection without answering.
let private liveAs (origin: Uri) (front: Uri) (serverName: string) =
    task {
        try
            let! client, stream = connectAs front serverName
            use _client = client
            use _stream = stream

            do!
                stream.WriteAsync(
                    Encoding.ASCII.GetBytes(
                        $"GET /health/live HTTP/1.1\r\nHost: {origin.Authority}\r\nConnection: close\r\n\r\n"
                    )
                )

            use reader = new StreamReader(stream)
            let! line = reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds 10.)
            return Option.ofObj line
        with
        | :? IOException
        | :? Security.Authentication.AuthenticationException -> return None
    }

let private serverNames () =
    task {
        use fixture = new PublishedFixture.Fixture()
        do! fixture.Start()
        let origin = Uri fixture.Origin
        let front = Uri fixture.Backend
        let! own = liveAs origin front origin.Host
        Expect.equal own (Some "HTTP/1.1 200 OK") "The origin's own name is answered"
        let! other = liveAs origin front "other.example.test"
        Expect.equal other None "Another TLS server name gets no answer"
        // No provider-initiated sign-out route remains, so a cross-site request cannot end a session.
        use! signOut = fixture.Http.GetAsync(fixture.Origin + "/signout-oidc")
        // The handler would clear the session cookie and redirect; the path is now an ordinary
        // workspace location.
        Expect.equal (int signOut.StatusCode) 200 "The remote sign-out path serves the workspace"

        Expect.isFalse
            (signOut.Headers.Contains "Set-Cookie")
            "The remote sign-out path changes no cookie"

        Expect.equal
            (signOut.Content.Headers.ContentType |> Option.ofObj |> Option.map _.MediaType)
            (Some "text/html")
            "The remote sign-out path is the workspace document"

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
            testCaseAsync
                "the front answers only its origin's TLS server name"
                (async { do! serverNames () |> Async.AwaitTask })
        ]
