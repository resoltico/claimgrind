namespace ClaimGrind.Server

open System
open System.Globalization
open System.IO
open System.Security.Cryptography.X509Certificates
open ClaimGrind.Presentation
open MimeKit

[<RequireQualifiedAccess>]
type DigestSmtpTls =
    | Implicit
    | StartTls

[<NoEquality; NoComparison>]
type DigestSmtpConfiguration =
    {
        Host: string
        Port: int
        Tls: DigestSmtpTls
        Credentials: (string * string) option
        TrustRoot: X509Certificate2 option
        From: MailboxAddress
    }

[<NoEquality; NoComparison>]
type DigestConfiguration =
    {
        Smtp: DigestSmtpConfiguration
        Time: TimeOnly
        Language: string
    }

module internal DigestMailbox =
    let parse (value: string) =
        let mutable parsed: MailboxAddress | null = null

        if MailboxAddress.TryParse(value, &parsed) then
            parsed
            |> Option.ofObj
            |> Option.filter (fun address ->
                address.Address = value && String.IsNullOrEmpty address.Name)
        else
            None

module internal DigestConfiguration =
    let private invalid setting =
        WebStartupDiagnostics.refuse (WebStartupProblem.InvalidSetting setting)

    let private credentials path =
        let setting = WebSetting.DigestSmtpCredentialsFile

        let contents =
            match PrivateInputs.text 8192 path with
            | Ok text -> text
            | Error _ -> invalid setting

        use lines = new StringReader(contents)

        let line () =
            match lines.ReadLine() |> Option.ofObj with
            | Some value when
                not (String.IsNullOrWhiteSpace value) && not (Seq.exists Char.IsControl value)
                ->
                value
            | _ -> invalid setting

        let user = line ()
        let password = line ()

        if not (isNull (lines.ReadLine())) then
            invalid setting

        user, password

    let read (validation: StartupValidation) read =
        if WebSettings.digest |> List.forall (read >> Option.isNone) then
            None
        else
            let check setting parse =
                validation.Check(fun () ->
                    match read setting with
                    | Some value -> parse value
                    | None ->
                        WebStartupDiagnostics.refuse (WebStartupProblem.MissingSetting setting))

            let host =
                check WebSetting.DigestSmtpHost (fun host ->
                    if Uri.CheckHostName host = UriHostNameType.Unknown then
                        invalid WebSetting.DigestSmtpHost

                    host)

            let port =
                check WebSetting.DigestSmtpPort (fun value ->
                    match
                        Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture)
                    with
                    | true, port when 1 <= port && port <= 65535 -> port
                    | _ -> invalid WebSetting.DigestSmtpPort)

            let tls =
                check WebSetting.DigestSmtpTls (function
                    | "IMPLICIT" -> DigestSmtpTls.Implicit
                    | "STARTTLS" -> DigestSmtpTls.StartTls
                    | _ -> invalid WebSetting.DigestSmtpTls)

            let sender =
                check WebSetting.DigestFrom (fun value ->
                    DigestMailbox.parse value
                    |> Option.defaultWith (fun () -> invalid WebSetting.DigestFrom))

            let time =
                check WebSetting.DigestTime (fun (value: string) ->
                    let format = "HH:mm"

                    match
                        TimeOnly.TryParseExact(
                            value,
                            format,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None
                        )
                    with
                    | true, time when time.ToString(format, CultureInfo.InvariantCulture) = value ->
                        time
                    | _ -> invalid WebSetting.DigestTime)

            let language = read WebSetting.DigestLanguage |> Option.defaultValue "en"

            if not (List.contains language LocalizationPolicy.languages) then
                validation.Add(WebStartupProblem.InvalidSetting WebSetting.DigestLanguage)

            let smtpCredentials =
                read WebSetting.DigestSmtpCredentialsFile
                |> Option.bind (fun path -> validation.Check(fun () -> credentials path))

            match host, port, tls, sender, time with
            | Some host, Some port, Some tls, Some sender, Some time ->
                Some
                    {
                        Smtp =
                            {
                                Host = host
                                Port = port
                                Tls = tls
                                Credentials = smtpCredentials
                                TrustRoot = None
                                From = sender
                            }
                        Time = time
                        Language = language
                    }
            | _ -> None

    let loadTrustRoot path configuration =
        let trustRoot =
            path
            |> Option.map (
                PrivateTrustRoot.load (
                    WebStartupProblem.InvalidSetting WebSetting.DigestSmtpCaCertFile
                )
            )

        { configuration with
            Smtp =
                { configuration.Smtp with
                    TrustRoot = trustRoot
                }
        }

    let dispose (configuration: DigestConfiguration) =
        configuration.Smtp.TrustRoot |> Option.iter _.Dispose()
