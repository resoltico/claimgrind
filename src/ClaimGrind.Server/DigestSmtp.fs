namespace ClaimGrind.Server

open System
open System.Net.Security
open System.Security.Cryptography.X509Certificates
open System.Threading
open ClaimGrind.HostSecurity
open ClaimGrind.Domain
open MailKit
open MailKit.Net.Smtp
open MailKit.Security
open MimeKit

[<RequireQualifiedAccess>]
type internal DigestSendStage =
    | Composition
    | Greeting
    | Authentication
    | Submission

/// Why a digest was not sent. Only values of closed sets: neither the address nor the message, the
/// relay's name, its credentials or the text of its reply.
[<RequireQualifiedAccess>]
type internal DigestSendCause =
    | InvalidAddress
    | TimedOutOrStopped
    /// The network refused, with the name of the socket error.
    | Socket of Net.Sockets.SocketError
    /// The TLS handshake failed, with what was wrong with the relay's certificate, if anything.
    | Tls of SslPolicyErrors * X509ChainStatusFlags
    | TlsUnavailable
    | CredentialsRefused
    /// The relay refused a command, with its status code.
    | Rejected of SmtpStatusCode
    | Disconnected
    | Other

type internal DigestSendFailure =
    {
        Stage: DigestSendStage
        Cause: DigestSendCause
    }

module internal DigestSendStage =
    let token =
        function
        | DigestSendStage.Composition -> "composition"
        | DigestSendStage.Greeting -> "greeting"
        | DigestSendStage.Authentication -> "authentication"
        | DigestSendStage.Submission -> "submission"

module internal DigestSendCause =
    let token =
        function
        | DigestSendCause.InvalidAddress -> "INVALID_ADDRESS"
        | DigestSendCause.TimedOutOrStopped -> "TIMED_OUT_OR_STOPPED"
        | DigestSendCause.Socket _ -> "SOCKET"
        | DigestSendCause.Tls _ -> "TLS"
        | DigestSendCause.TlsUnavailable -> "TLS_UNAVAILABLE"
        | DigestSendCause.CredentialsRefused -> "CREDENTIALS_REFUSED"
        | DigestSendCause.Rejected _ -> "REJECTED"
        | DigestSendCause.Disconnected -> "DISCONNECTED"
        | DigestSendCause.Other -> "OTHER"

    let detail =
        function
        | DigestSendCause.Socket error -> Some(string error)
        | DigestSendCause.Tls(policy, chain) -> Some $"{policy}; {chain}"
        | DigestSendCause.Rejected status -> Some(string (int status))
        | _ -> None

module internal DigestSmtp =
    type private Client(root: X509Certificate2 option) =
        inherit SmtpClient()

        let mutable found = SslPolicyErrors.None, X509ChainStatusFlags.NoError

        // The decision is MailKit's default, which accepts no error; the callback also keeps what it saw.
        do
            base.ServerCertificateValidationCallback <-
                RemoteCertificateValidationCallback(fun _ _ chain errors ->
                    let statuses =
                        match chain with
                        | null -> [||]
                        | chain -> chain.ChainStatus

                    found <-
                        errors,
                        (X509ChainStatusFlags.NoError, statuses)
                        ||> Array.fold (fun found status -> found ||| status.Status)

                    errors = SslPolicyErrors.None)

        /// What was wrong with the relay's certificate.
        member _.Found = found

        override _.GetSslClientAuthenticationOptions
            (host, validation: RemoteCertificateValidationCallback)
            =
            let options = base.GetSslClientAuthenticationOptions(host, validation)

            root
            |> Option.iter (fun certificate ->
                let policy =
                    X509ChainPolicy(
                        TrustMode = X509ChainTrustMode.CustomRootTrust,
                        RevocationMode = X509RevocationMode.NoCheck
                    )

                policy.CustomTrustStore.Add certificate |> ignore
                TlsCertificatePurpose.requireServerAuthentication policy
                options.CertificateChainPolicy <- policy)

            options

    let rec private causeOf found (error: exn) =
        match error with
        | :? OperationCanceledException -> DigestSendCause.TimedOutOrStopped
        // A handshake can also break because the connection did; its inner error then says so.
        | :? SslHandshakeException ->
            match fst found, error.InnerException with
            | SslPolicyErrors.None, NonNull inner ->
                match causeOf found inner with
                | DigestSendCause.Other -> DigestSendCause.Tls found
                | cause -> cause
            | _ -> DigestSendCause.Tls found
        | :? SmtpCommandException as error -> DigestSendCause.Rejected error.StatusCode
        | :? MailKit.Security.AuthenticationException -> DigestSendCause.CredentialsRefused
        | :? Net.Sockets.SocketException as error -> DigestSendCause.Socket error.SocketErrorCode
        | :? ProtocolException
        | :? ServiceNotConnectedException -> DigestSendCause.Disconnected
        | :? NotSupportedException -> DigestSendCause.TlsUnavailable
        | :? FormatException -> DigestSendCause.InvalidAddress
        | _ ->
            match error.InnerException with
            | null when (error :? IO.IOException) -> DigestSendCause.Disconnected
            | null -> DigestSendCause.Other
            | inner -> causeOf found inner

    let private measure stage (run: unit -> Threading.Tasks.Task<'result>) =
        task {
            let start = Diagnostics.Stopwatch.GetTimestamp()

            try
                return! run ()
            finally
                WebMetrics.relay
                    (DigestSendStage.token stage)
                    (Diagnostics.Stopwatch.GetElapsedTime start)
        }

    /// `report` receives the stage and cause of every send that the relay did not accept.
    let send
        (report: DigestSendFailure -> unit)
        (configuration: DigestSmtpConfiguration)
        (recipient: string)
        (subject: string)
        (body: string)
        (ct: CancellationToken)
        =
        task {
            let secure =
                match configuration.Tls with
                | DigestSmtpTls.Implicit -> SecureSocketOptions.SslOnConnect
                | DigestSmtpTls.StartTls -> SecureSocketOptions.StartTls

            use client = new Client(configuration.TrustRoot)
            let stage = ref DigestSendStage.Composition

            let enter next run =
                stage.Value <- next
                measure next run

            let failed error =
                report
                    {
                        Stage = stage.Value
                        Cause = causeOf client.Found error
                    }

            try
                use message =
                    new MimeMessage(Subject = subject, Body = new TextPart("plain", Text = body))

                message.From.Add(configuration.From.Clone())

                let recipient =
                    DigestMailbox.parse recipient
                    |> Option.defaultWith (fun () ->
                        raise (FormatException("Invalid digest mailbox.")))

                message.To.Add recipient

                do!
                    enter DigestSendStage.Greeting (fun () ->
                        task {
                            do!
                                client.ConnectAsync(
                                    configuration.Host,
                                    configuration.Port,
                                    secure,
                                    ct
                                )
                        })

                match configuration.Credentials with
                | None -> ()
                | Some(user, password) ->
                    do!
                        enter DigestSendStage.Authentication (fun () ->
                            task { do! client.AuthenticateAsync(user, password, ct) })

                ct.ThrowIfCancellationRequested()

                let! _ =
                    enter DigestSendStage.Submission (fun () ->
                        client.SendAsync(SendRequest(message), ct))

                return DigestRelayResult.Accepted
            with
            | :? SmtpCommandException as error when
                error.ErrorCode = SmtpErrorCode.SenderNotAccepted
                || error.ErrorCode = SmtpErrorCode.RecipientNotAccepted
                || error.ErrorCode = SmtpErrorCode.MessageNotAccepted
                ->
                failed error
                return DigestRelayResult.Refused
            | error ->
                failed error

                return
                    if stage.Value = DigestSendStage.Submission then
                        DigestRelayResult.Uncertain
                    else
                        DigestRelayResult.Refused
        }
