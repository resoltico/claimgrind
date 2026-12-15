namespace ClaimGrind.Cli

open System
open System.IO
open System.Security.Cryptography
open ClaimGrind.Domain
open ClaimGrind.Json
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.HostSecurity

/// Only public connection settings and presentation preferences belong to the profile format.
module internal CliProfile =
    let maximumBytes = 32768

    let fields =
        [
            CliSetting.ServiceUrl, "serviceUrl"
            CliSetting.Issuer, "issuer"
            CliSetting.ClientId, "clientId"
            CliSetting.AuthMode, "authMode"
            CliSetting.Language, "language"
            CliSetting.DisplayLocale, "displayLocale"
            CliSetting.ServiceTrustRoot, "serviceTrustRootFile"
            CliSetting.OidcTrustRoot, "oidcTrustRootFile"
        ]

    let private invalid () =
        Error(
            ClientFailure.ConfigurationIssue(CliSetting.Profile, ConfigurationIssue.ProfileInvalid)
        )

    let location read =
        let root =
            match read "XDG_CONFIG_HOME" with
            | Some value when not (String.IsNullOrEmpty value) -> value
            | _ ->
                match read "HOME" with
                | Some home when not (String.IsNullOrEmpty home) -> Path.Combine(home, ".config")
                | _ -> ""

        if OperatingSystem.IsWindows() then
            Error(
                ClientFailure.ConfigurationIssue(
                    CliSetting.Profile,
                    ConfigurationIssue.PlatformUnsupported
                )
            )
        elif not (Path.IsPathFullyQualified root) then
            Error(
                ClientFailure.ConfigurationIssue(
                    CliSetting.Profile,
                    ConfigurationIssue.ProfileLocationInvalid
                )
            )
        else
            Ok(Path.Combine(root, "claimgrind", "profile.json"))

    let private admitted setting (value: string) =
        value.Length <= 8192
        && (setting <> CliSetting.Language
            || List.contains value LocalizationPolicy.languages)
        && (setting <> CliSetting.DisplayLocale
            || List.contains value LocalizationPolicy.displayLocales)

    let private field (name, value) =
        match fields |> List.tryFind (fun (_, memberName) -> memberName = name), value with
        | Some(CliSetting.Language, _), JsonValue.String value when
            not (List.contains value LocalizationPolicy.languages)
            ->
            Error(
                ClientFailure.ConfigurationIssue(
                    CliSetting.ProfileLanguage,
                    ConfigurationIssue.LanguageUnknown
                )
            )
        | Some(CliSetting.DisplayLocale, _), JsonValue.String value when
            not (List.contains value LocalizationPolicy.displayLocales)
            ->
            Error(
                ClientFailure.ConfigurationIssue(
                    CliSetting.ProfileDisplayLocale,
                    ConfigurationIssue.DisplayLocaleUnknown
                )
            )
        | Some(setting, _), JsonValue.String value when admitted setting value -> Ok(setting, value)
        | _ -> invalid ()

    let private decode bytes =
        match StrictJson.read maximumBytes bytes with
        | Ok(JsonValue.Object members) ->
            members
            |> List.fold
                (fun state item ->
                    state
                    |> Result.bind (fun values ->
                        field item |> Result.map (fun item -> item :: values)))
                (Ok [])
            |> Result.map Map.ofList
        | _ -> invalid ()

    let read path =
        match PrivateFile.read maximumBytes path with
        | Error PrivateFileFailure.Missing ->
            if (FileInfo path).LinkTarget <> null then
                invalid ()
            else
                Ok Map.empty
        | Error _ -> invalid ()
        | Ok bytes ->
            try
                decode bytes
            finally
                CryptographicOperations.ZeroMemory(Span<byte> bytes)

    let private directoryMode =
        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

    let private fileMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

    let private directory path =
        if Directory.Exists path then
            let info = DirectoryInfo path

            if info.LinkTarget <> null || File.GetUnixFileMode path <> directoryMode then
                invalid ()
            else
                Ok()
        elif File.Exists path then
            invalid ()
        else
            Directory.CreateDirectory(path, directoryMode) |> ignore

            if File.GetUnixFileMode path = directoryMode then
                Ok()
            else
                invalid ()

    let private encoded values =
        fields
        |> List.choose (fun (setting, name) ->
            values
            |> Map.tryFind setting
            |> Option.map (fun value -> name, JsonValue.String value))
        |> JsonValue.Object
        |> WireWriter.indentedBytes

    let private refuseCopy issue =
        Error(ClientFailure.ConfigurationIssue(CliSetting.CopyDestination, issue))

    /// The caller validates public values first. No environment-derived value is written implicitly.
    let private writeTo replace path (values: Map<CliSetting, string>) =
        let targetDirectory = Path.GetDirectoryName(path: string) |> nonNull

        let temporary =
            Path.Combine(targetDirectory, ".profile-" + Guid.NewGuid().ToString("N"))

        try
            try
                let allowed = fields |> List.map fst |> Set.ofList

                let valid =
                    values
                    |> Map.forall (fun key value ->
                        Set.contains key allowed && admitted key value && JsonValue.isText value)

                let bytes = encoded values

                (if valid && bytes.Length <= maximumBytes then
                     directory targetDirectory
                 else
                     invalid ())
                |> Result.bind (fun () ->
                    match (if replace then read path |> Result.map ignore else Ok()) with
                    | Error reason -> Error reason
                    | Ok() ->
                        let options =
                            FileStreamOptions(
                                Mode = FileMode.CreateNew,
                                Access = FileAccess.Write,
                                Share = FileShare.None,
                                UnixCreateMode = fileMode
                            )

                        do
                            use stream = new FileStream(temporary, options)
                            // The reader requires owner read/write even if the umask removes owner bits.
                            File.SetUnixFileMode(stream.SafeFileHandle, fileMode)
                            stream.Write bytes
                            stream.Flush(true)

                        if replace then
                            File.Move(temporary, path, overwrite = true)
                            Ok()
                        else
                            match ExclusiveFilePublication.publish temporary path with
                            | Ok() -> Ok()
                            | Error ExclusiveFilePublication.Refusal.Occupied ->
                                refuseCopy ConfigurationIssue.CopyDestinationExists
                            | Error(ExclusiveFilePublication.Refusal.Io _) ->
                                refuseCopy ConfigurationIssue.CopyDestinationRefused)
            with
            | :? IOException
            | :? UnauthorizedAccessException
            | :? ArgumentException
            | :? NotSupportedException -> invalid ()
        finally
            // A cleanup error cannot retract a completed publication.
            try
                if File.Exists temporary then
                    File.Delete temporary
            with
            | :? IOException
            | :? UnauthorizedAccessException -> ()

    let write path values = writeTo true path values

    let writeFresh (configHome: string) values =
        let occupied path =
            try
                File.Exists path || Directory.Exists path || (FileInfo path).LinkTarget <> null
            with
            | :? IOException
            | :? UnauthorizedAccessException
            | :? ArgumentException
            | :? NotSupportedException -> false

        if OperatingSystem.IsWindows() then
            refuseCopy ConfigurationIssue.PlatformUnsupported
        elif not (Path.IsPathFullyQualified configHome) then
            refuseCopy ConfigurationIssue.CopyDestinationNotAbsolute
        else
            let path = Path.Combine(configHome, "claimgrind", "profile.json")

            if occupied path then
                refuseCopy ConfigurationIssue.CopyDestinationExists
            else
                match writeTo false path values with
                | Error(ClientFailure.ConfigurationIssue(CliSetting.Profile, _)) ->
                    refuseCopy ConfigurationIssue.CopyDestinationRefused
                | outcome -> outcome
