namespace ClaimGrind.Cli

open System
open System.Diagnostics
open System.ComponentModel
open System.IO
open System.Security.Cryptography
open System.Runtime.InteropServices
open System.Text.RegularExpressions
open System.Text
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.HostSecurity

type internal RecoveryScope =
    {
        ServiceOrigin: string
        InstallationId: Guid
        ActorId: Guid
    }

[<NoComparison>]
type internal RecoveryIdentity =
    {
        ServiceOrigin: string
        InstallationId: Guid
        ActorId: Guid
        AttemptId: Guid
        OperationId: Guid
        Task: string
    }

    member this.Scope: RecoveryScope =
        {
            ServiceOrigin = this.ServiceOrigin
            InstallationId = this.InstallationId
            ActorId = this.ActorId
        }

[<NoComparison>]
type internal RecoveryListing =
    {
        Records: RecoveryIdentity list
        Damaged: int
    }

module private RecoveryFileSync =
    [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
    extern int openDirectory(string path, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int fsync(int descriptor)

    [<DllImport("libc")>]
    extern int close(int descriptor)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint private realpath(string path, nativeint resolved)

    [<DllImport("libc")>]
    extern void private free(nativeint pointer)

    let directory path =
        let descriptor = openDirectory (path, 0)

        if descriptor < 0 then
            raise (IOException("Cannot open the recovery directory for durable publication."))

        try
            if fsync descriptor <> 0 then
                raise (IOException("Cannot sync the recovery directory."))
        finally
            close descriptor |> ignore

    let ancestors path =
        // Resolve after creation: a lexical parent can skip the directory that owns
        // the new entry when the configured path traverses a symlink.
        let resolved = realpath (path, nativeint 0)

        if resolved = nativeint 0 then
            raise (IOException("Cannot resolve the recovery directory for durable publication."))

        let physical =
            try
                Marshal.PtrToStringUTF8 resolved |> nonNull
            finally
                free resolved

        let rec syncParents path =
            match Directory.GetParent path with
            | null -> ()
            | parent ->
                directory parent.FullName
                syncParents parent.FullName

        syncParents physical
        physical

/// Private attempt identities. Each attempt publishes independently and unresolved files never expire.
module internal RecoveryJournal =
    let private directoryMode =
        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

    let private fileMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
    let private maximumBytes = 4096

    let identityCodec =
        (Codec.record (fun origin installation actor attempt operation task () ->
            {
                ServiceOrigin = origin
                InstallationId = installation
                ActorId = actor
                AttemptId = attempt
                OperationId = operation
                Task = task
            })
        : Fields<RecoveryIdentity, _>)
        |> Codec.field "serviceOrigin" _.ServiceOrigin (Codec.boundedText 1 2048)
        |> Codec.field "installationId" _.InstallationId Codec.uuid
        |> Codec.field "actorId" _.ActorId Codec.uuid
        |> Codec.field "attemptId" _.AttemptId Codec.uuid
        |> Codec.field "operationId" _.OperationId Codec.uuid
        |> Codec.field "task" _.Task (Codec.boundedText 1 40)
        |> Codec.field
            "format"
            (fun _ -> ())
            (Codec.integer 1L 1L |> Codec.map (fun _ -> ()) (fun () -> 1L))
        |> Codec.build


    let private valid (record: RecoveryIdentity) =
        let mutable origin = Unchecked.defaultof<Uri>

        Uri.TryCreate(record.ServiceOrigin + "/", UriKind.Absolute, &origin)
        && origin.Scheme = Uri.UriSchemeHttps
        && origin.GetLeftPart(UriPartial.Authority) = record.ServiceOrigin
        && String.IsNullOrEmpty origin.UserInfo
        && origin.AbsolutePath = "/"
        && [ record.InstallationId; record.ActorId; record.AttemptId; record.OperationId ]
           |> List.forall ((<>) Guid.Empty)
        && Regex.IsMatch(
            record.Task,
            "^[A-Za-z][A-Za-z0-9.]{0,39}\\z",
            RegexOptions.CultureInvariant
        )



    let location read =
        let configured setting =
            read (RecoveryRootSetting.token setting)
            |> Option.filter (String.IsNullOrEmpty >> not)
            |> Option.map (fun path -> setting, path)

        let root =
            configured RecoveryRootSetting.XdgStateHome
            |> Option.orElseWith (fun () ->
                configured RecoveryRootSetting.Home
                |> Option.map (fun (setting, home) ->
                    setting, Path.Combine(home, ".local", "state")))

        match root with
        | _ when OperatingSystem.IsWindows() -> Error ClientFailure.RecoveryUnavailable
        | None -> Error ClientFailure.RecoveryUnavailable
        | Some(setting, path) when not (Path.IsPathFullyQualified path) ->
            Error(ClientFailure.RecoveryRootNotAbsolute setting)
        | Some(_, path) -> Ok(Path.Combine(path, "claimgrind"))

    let private originKey origin =
        Encoding.UTF8.GetBytes(origin: string)
        |> SHA256.HashData
        |> Convert.ToHexStringLower

    let private prefix (record: RecoveryScope) =
        originKey record.ServiceOrigin
        + "-"
        + record.InstallationId.ToString("D")
        + "-"
        + record.ActorId.ToString("D")
        + "-"

    let private attemptPath directory scope (attemptId: Guid) =
        Path.Combine(directory, prefix scope + attemptId.ToString("D") + ".json")

    let private path directory (record: RecoveryIdentity) =
        attemptPath directory record.Scope record.AttemptId

    let rec private isAbsent (path: string) =
        try
            File.GetAttributes path |> ignore
            false
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException ->
            // A missing component is harmless only under a usable or genuinely absent parent.
            match Path.GetDirectoryName path with
            | null -> false
            | parent -> Directory.Exists parent || isAbsent parent

    let private privateDirectory directory =
        Directory.Exists directory
        && isNull ((DirectoryInfo directory).LinkTarget)
        && File.GetUnixFileMode directory = directoryMode

    let rec private ensurePrivateDirectory directory =
        if Directory.Exists directory then
            privateDirectory directory
        elif not (isAbsent directory) then
            false
        else
            let parent = (Directory.GetParent(directory) |> nonNull).FullName

            // Existing ancestors are operator-selected. Only newly created components need our mode.
            if not (Directory.Exists parent) && not (ensurePrivateDirectory parent) then
                false
            else
                // The mask belongs to a child process. Remote commands and the shell may have other writers.
                let start =
                    ProcessStartInfo(
                        "/bin/sh",
                        UseShellExecute = false,
                        RedirectStandardError = true
                    )

                start.Environment.Clear()

                for argument in
                    [ "-c"; "umask 077 && exec /bin/mkdir \"$1\""; "claimgrind"; directory ] do
                    start.ArgumentList.Add argument

                use child = Process.Start(start) |> nonNull
                child.StandardError.ReadToEnd() |> ignore
                child.WaitForExit()

                // A concurrent creator may have won. Admit it only under the same policy.
                privateDirectory directory

    let private readRecord file =
        let attributes = File.GetAttributes(file: string)
        let invalidType = FileAttributes.Directory ||| FileAttributes.ReparsePoint

        if
            attributes &&& invalidType <> enum<FileAttributes> 0
            || File.GetUnixFileMode file <> fileMode
        then
            Error()
        else
            match PrivateFile.read maximumBytes file with
            | Error _ -> Error()
            | Ok bytes ->
                try
                    Codec.decode maximumBytes identityCodec bytes
                    |> Result.mapError (fun _ -> ())
                    |> Result.bind (fun record -> if valid record then Ok record else Error())
                finally
                    CryptographicOperations.ZeroMemory(Span<byte> bytes)

    let save directory record =
        try
            // Normalize dot segments before creation and physical path resolution.
            let directory = Path.GetFullPath directory
            let temporaryName = ".attempt-" + Guid.NewGuid().ToString("N")
            let mutable temporary = Path.Combine(directory, temporaryName)

            try
                if not (valid record) || not (ensurePrivateDirectory directory) then
                    Error()
                else
                    // A previous or concurrent creator may have left any ancestor unsynced.
                    let directory = RecoveryFileSync.ancestors directory
                    temporary <- Path.Combine(directory, temporaryName)
                    let destination = path directory record
                    let bytes = Codec.encode identityCodec record

                    use stream =
                        new FileStream(
                            temporary,
                            FileStreamOptions(
                                Mode = FileMode.CreateNew,
                                Access = FileAccess.Write,
                                Share = FileShare.None,
                                UnixCreateMode = fileMode
                            )
                        )

                    File.SetUnixFileMode(stream.SafeFileHandle, fileMode)

                    if File.GetUnixFileMode(stream.SafeFileHandle) <> fileMode then
                        raise (IOException("Cannot establish recovery attempt permissions."))

                    stream.Write bytes
                    stream.Flush(true)
                    stream.Dispose()

                    let published =
                        match ExclusiveFilePublication.publish temporary destination with
                        | Ok() -> true
                        | Error ExclusiveFilePublication.Refusal.Occupied ->
                            readRecord destination = Ok record
                        | Error(ExclusiveFilePublication.Refusal.Io _) -> false

                    if published then
                        File.Delete temporary
                        RecoveryFileSync.directory directory
                        Ok()
                    else
                        Error()
            finally
                if File.Exists temporary then
                    try
                        File.Delete temporary
                    with _ ->
                        ()
        with
        | :? IOException
        | :? Win32Exception
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? NotSupportedException -> Error()

    let remove directory record =
        try
            let directory = Path.GetFullPath directory

            if isAbsent directory then
                Ok()
            elif not (privateDirectory directory) then
                Error()
            else
                let target = path directory record

                if isAbsent target then
                    Ok()
                elif readRecord target = Ok record then
                    File.Delete target
                    RecoveryFileSync.directory directory
                    Ok()
                else
                    Error()
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? NotSupportedException -> Error()

    let private readOwned directory scope file =
        readRecord file
        |> Result.bind (fun record ->
            if (scope |> Option.forall ((=) record.Scope)) && path directory record = file then
                Ok record
            else
                Error())

    let find directory scope attempt =
        try
            let directory = Path.GetFullPath directory

            if isAbsent directory then
                Ok None
            elif not (privateDirectory directory) then
                Error()
            else
                let target = attemptPath directory scope attempt

                if isAbsent target then
                    Ok None
                else
                    readOwned directory (Some scope) target |> Result.map Some
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? NotSupportedException -> Error()

    let list directory scope =
        let empty = { Records = []; Damaged = 0 }

        try
            let directory = Path.GetFullPath directory

            if isAbsent directory then
                Ok empty
            elif not (privateDirectory directory) then
                Error()
            else
                Directory.EnumerateFileSystemEntries(
                    directory,
                    (scope |> Option.map prefix |> Option.defaultValue "") + "*.json"
                )
                |> Seq.fold
                    (fun listing file ->
                        let record =
                            try
                                readOwned directory scope file
                            with
                            | :? IOException
                            | :? UnauthorizedAccessException -> Error()

                        match record with
                        | Ok record ->
                            { listing with
                                Records = record :: listing.Records
                            }
                        | Error() ->
                            { listing with
                                Damaged = listing.Damaged + 1
                            })
                    empty
                |> fun listing ->
                    Ok
                        { listing with
                            Records = List.sortBy _.AttemptId listing.Records
                        }
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? NotSupportedException -> Error()
