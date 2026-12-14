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

module internal DigestSmtp =
    type private Client(root: X509Certificate2 option) =
        inherit SmtpClient()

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

    let private measure stage (run: unit -> Threading.Tasks.Task<'result>) =
        task {
            let start = Diagnostics.Stopwatch.GetTimestamp()

            try
                return! run ()
            finally
                WebMetrics.relay stage (Diagnostics.Stopwatch.GetElapsedTime start)
        }

    let send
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
            let mutable submitting = false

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
                    measure "greeting" (fun () ->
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
                        measure "authentication" (fun () ->
                            task { do! client.AuthenticateAsync(user, password, ct) })

                ct.ThrowIfCancellationRequested()
                submitting <- true
                let! _ = measure "submission" (fun () -> client.SendAsync(SendRequest(message), ct))
                return DigestRelayResult.Accepted
            with
            | :? SmtpCommandException as error when
                error.ErrorCode = SmtpErrorCode.SenderNotAccepted
                || error.ErrorCode = SmtpErrorCode.RecipientNotAccepted
                || error.ErrorCode = SmtpErrorCode.MessageNotAccepted
                ->
                return DigestRelayResult.Refused
            | _ ->
                return
                    if submitting then
                        DigestRelayResult.Uncertain
                    else
                        DigestRelayResult.Refused
        }
