module ClaimGrind.ServerTests.DigestSmtpTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Security
open System.Net.Sockets
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Text.Json
open System.Threading
open ClaimGrind.Server
open ClaimGrind.Domain
open ClaimGrind.TestSupport.MailpitFixture
open Expecto

/// Sends and returns the result with the failures that the sender reported.
let private send smtp recipient subject body ct =
    task {
        let failures = ResizeArray<DigestSendFailure>()
        let! result = DigestSmtp.send failures.Add smtp recipient subject body ct
        return result, List.ofSeq failures
    }

let private failed stage cause = [ { Stage = stage; Cause = cause } ]

let private sendsOnlyThroughTls tls =
    task {
        use timeout = new CancellationTokenSource(TimeSpan.FromMinutes 2.)
        let ct = timeout.Token
        use fixture = new Mailpit(tls, Some "@allowed[.]example[.]test$")
        do! fixture.Start ct

        let smtp = fixture.Smtp
        let recipient = "recipient@allowed.example.test"
        let subject = "1 reminder"
        let body = "1 overdue deadline\nhttps://claims.example.test/reminders?scope=mine"

        let! untrusted = send { smtp with TrustRoot = None } recipient subject body ct

        match untrusted with
        | DigestRelayResult.Refused,
          [ {
                Stage = DigestSendStage.Greeting
                Cause = DigestSendCause.Tls(errors, chain)
            } ] ->
            Expect.isTrue
                (errors.HasFlag SslPolicyErrors.RemoteCertificateChainErrors)
                $"The private certificate requires its root, but the handshake reported {errors}; {chain}"
        | other -> failtestf "The private certificate requires its root: %A" other

        let! sent = send smtp recipient subject body ct
        Expect.equal sent (DigestRelayResult.Accepted, []) "The relay acknowledged the message"

        let! denied = send smtp "denied@example.test" subject body ct

        Expect.equal
            denied
            (DigestRelayResult.Refused,
             failed
                 DigestSendStage.Submission
                 (DigestSendCause.Rejected MailKit.Net.Smtp.SmtpStatusCode.MailboxUnavailable))
            "SMTP refused the recipient"

        use http = new HttpClient(BaseAddress = fixture.Api)
        let! messages = http.GetStringAsync("messages", ct)
        use response = JsonDocument.Parse messages
        let items = response.RootElement.GetProperty "messages"
        Expect.equal (items.GetArrayLength()) 1 "Exactly the accepted message was stored"
        let id = items[0].GetProperty("ID").GetString() |> nonNull
        let! message = http.GetStringAsync("message/" + id, ct)
        use response = JsonDocument.Parse message
        let data = response.RootElement
        Expect.equal (data.GetProperty("Subject").GetString()) subject "Subject preserved"

        let text = data.GetProperty("Text").GetString() |> nonNull
        Expect.equal (text.Replace("\r\n", "\n").TrimEnd()) body "Plain-text body preserved"
    }

let private losesDataAcknowledgement () =
    task {
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
        let token = deadline.Token
        use root = rootCertificate ()
        use key = RSA.Create 2048
        use leaf = serverCertificate root key
        use certificate = leaf.CopyWithPrivateKey key
        use listener = new TcpListener(IPAddress.Loopback, 0)
        listener.Start()

        let relay =
            task {
                use! socket = listener.AcceptTcpClientAsync(token)
                use tls = new SslStream(socket.GetStream())

                do!
                    tls.AuthenticateAsServerAsync(
                        SslServerAuthenticationOptions(ServerCertificate = certificate),
                        token
                    )

                use reader = new StreamReader(tls, leaveOpen = true)
                use writer = new StreamWriter(tls, leaveOpen = true)
                writer.NewLine <- "\r\n"
                writer.AutoFlush <- true

                do! writer.WriteLineAsync("220 synthetic relay")
                let mutable preparing = true

                while preparing do
                    let! command = reader.ReadLineAsync(token)

                    match Option.ofObj command with
                    | Some command when command.StartsWith("EHLO ", StringComparison.Ordinal) ->
                        do! writer.WriteLineAsync("250 synthetic relay")
                    | Some command when
                        command.StartsWith("MAIL FROM:", StringComparison.Ordinal)
                        || command.StartsWith("RCPT TO:", StringComparison.Ordinal)
                        ->
                        do! writer.WriteLineAsync("250 accepted")
                    | Some "DATA" ->
                        preparing <- false
                        do! writer.WriteLineAsync("354 send message")
                    | _ -> failtest "Unexpected SMTP command"

                let mutable completed = false
                let mutable lines = 0

                while not completed do
                    let! line = reader.ReadLineAsync(token)

                    match Option.ofObj line with
                    | Some "." -> completed <- true
                    | Some _ -> lines <- lines + 1
                    | None -> failtest "The relay never received the complete SMTP message"

                // The relay committed the message on receiving the terminator. Close TCP before
                // its final 250 reaches the sender.
                socket.Client.Shutdown(SocketShutdown.Both)
                return lines
            }

        let smtp =
            {
                Host = "127.0.0.1"
                Port = (listener.LocalEndpoint :?> IPEndPoint).Port
                Tls = DigestSmtpTls.Implicit
                Credentials = None
                TrustRoot = Some root
                From = MimeKit.MailboxAddress("", "digest@example.test")
            }

        let! result =
            send smtp "recipient@example.test" "Synthetic digest" "Synthetic aggregate counts" token

        let! acceptedLines = relay
        Expect.isGreaterThan acceptedLines 0 "The TLS relay received a complete message"

        Expect.equal
            result
            (DigestRelayResult.Uncertain,
             failed DigestSendStage.Submission DigestSendCause.Disconnected)
            "A lost final SMTP response gives uncertain delivery"
    }

let private closesDuringHandshake () =
    task {
        use listener = new TcpListener(IPAddress.Loopback, 0)
        listener.Start()

        let closing =
            task {
                use! connection = listener.AcceptTcpClientAsync()
                let! _ = connection.GetStream().ReadAsync(Memory(Array.zeroCreate<byte> 1))
                connection.Client.LingerState <- LingerOption(true, 0)
            }

        let! result =
            send
                {
                    Host = "127.0.0.1"
                    Port = (listener.LocalEndpoint :?> IPEndPoint).Port
                    Tls = DigestSmtpTls.Implicit
                    Credentials = None
                    TrustRoot = None
                    From = MimeKit.MailboxAddress("", "digest@example.test")
                }
                "recipient@example.test"
                "Synthetic digest"
                "Synthetic counts"
                CancellationToken.None

        do! closing

        // macOS names the reset; Linux reports only that the stream ended.
        Expect.contains
            [
                DigestSendCause.Socket SocketError.ConnectionReset
                DigestSendCause.Disconnected
            ]
            (result |> snd |> List.exactlyOne |> _.Cause)
            "The cause is the broken connection"

        Expect.equal
            (fst result, result |> snd |> List.map _.Stage)
            (DigestRelayResult.Refused, [ DigestSendStage.Greeting ])
            "Refused before any mail was offered"
    }

[<Tests>]
let tests =
    testList
        "digest SMTP transport"
        [
            testTask "an invalid mailbox fails before relay acceptance" {
                let smtp =
                    {
                        Host = "127.0.0.1"
                        Port = 1
                        Tls = DigestSmtpTls.Implicit
                        Credentials = None
                        TrustRoot = None
                        From = MimeKit.MailboxAddress("", "digest@example.test")
                    }

                let attempt recipient =
                    send smtp recipient "Synthetic digest" "Synthetic counts" CancellationToken.None

                let! malformed = attempt "<recipient@example.test>"

                Expect.equal
                    malformed
                    (DigestRelayResult.Refused,
                     failed DigestSendStage.Composition DigestSendCause.InvalidAddress)
                    "Malformed recipient is a definite refusal"

                let! unreachable = attempt "recipient@example.test"

                Expect.equal
                    unreachable
                    (DigestRelayResult.Refused,
                     failed
                         DigestSendStage.Greeting
                         (DigestSendCause.Socket SocketError.ConnectionRefused))
                    "A relay that cannot be reached is a definite refusal"
            }
            testCase "a failed send is logged by stage and cause only"
            <| fun _ ->
                for cause, expected in
                    [
                        DigestSendCause.Rejected MailKit.Net.Smtp.SmtpStatusCode.MailboxUnavailable,
                        "\"cause\":\"REJECTED\",\"detail\":\"550\""
                        DigestSendCause.Tls(
                            SslPolicyErrors.RemoteCertificateChainErrors,
                            X509ChainStatusFlags.UntrustedRoot
                        ),
                        "\"cause\":\"TLS\",\"detail\":\"RemoteCertificateChainErrors; UntrustedRoot\""
                        DigestSendCause.Disconnected, "\"cause\":\"DISCONNECTED\",\"detail\":null"
                    ] do
                    Expect.equal
                        (DigestService.failureLine
                            {
                                Stage = DigestSendStage.Submission
                                Cause = cause
                            })
                        ("{"
                         + expected
                         + ",\"kind\":\"digest_send_failure\",\"stage\":\"submission\"}")
                        "The line holds the stage, the cause and its code"
            testTask "a relay that closes during the TLS handshake is told from a bad certificate" {
                do! closesDuringHandshake ()
            }
            testTask "losing the final SMTP response after DATA is uncertain" {
                do! losesDataAcknowledgement ()
            }
            testTask "STARTTLS verifies the root, sends plain text and reports rejection" {
                do! sendsOnlyThroughTls DigestSmtpTls.StartTls
            }
            testTask "implicit TLS verifies the root, sends plain text and reports rejection" {
                do! sendsOnlyThroughTls DigestSmtpTls.Implicit
            }
        ]
    |> testSequenced
