namespace ClaimGrind.Server

open System.IO
open System.Runtime.InteropServices

/// The account the writer admits on its socket: the front's exact user and group.
[<Struct>]
type PeerCredentials = { User: uint32; Group: uint32 }

/// The writer's socket lives in a directory only the writer can change, so no other account can
/// plant, replace or remove the socket while the writer is down.
module internal WriterSocket =
    // The shipped .NET Unix runtime supplies a common stat layout across glibc, musl and Darwin.
    // See src/native/libs/System.Native/pal_io.h in the runtime source.
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private FileStatus =
        val Flags: int
        val Mode: int
        val Uid: uint32
        val Gid: uint32
        val Size: int64
        val ATime: int64
        val ATimeNsec: int64
        val MTime: int64
        val MTimeNsec: int64
        val CTime: int64
        val CTimeNsec: int64
        val BirthTime: int64
        val BirthTimeNsec: int64
        val Dev: int64
        val RDev: int64
        val Ino: int64
        val UserFlags: uint32
        val HardLinkCount: uint32

    [<DllImport("System.Native", EntryPoint = "SystemNative_LStat", SetLastError = true)>]
    extern int private entryStatus(
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string path,
        FileStatus& result
    )

    [<DllImport("libc", EntryPoint = "geteuid")>]
    extern uint32 private geteuid()

    let private typeMask = 0o170000
    let private directoryType = 0o040000
    let private othersWrite = 0o022

    /// The account this process runs as.
    let effectiveUser () = geteuid ()

    let private status path =
        let mutable result = FileStatus()

        if entryStatus (path, &result) = 0 then
            Some result
        else
            None

    let private admit forbidden problem (socket: string) =
        let unsafe () = WebStartupDiagnostics.refuse problem

        match Path.GetDirectoryName socket |> Option.ofObj |> Option.bind status with
        | Some directory when
            directory.Mode &&& typeMask = directoryType
            && directory.Uid = effectiveUser ()
            && directory.Mode &&& forbidden = 0
            ->
            match status socket with
            | Some entry when entry.Mode &&& typeMask = directoryType -> unsafe ()
            | Some _ -> File.Delete socket
            | None -> ()
        | _ -> unsafe ()

    /// Admits the socket's directory and clears what an earlier writer left at the socket path.
    /// The directory must be a real directory that this process owns and no one else may write;
    /// only then is whatever sits at the socket path this process's own, or root's.
    let prepare socket =
        admit othersWrite WebStartupProblem.SocketDirectoryUnsafe socket

    /// Admits the health socket's directory, which no other account may enter at all.
    let prepareHealth socket =
        admit 0o077 WebStartupProblem.HealthDirectoryUnsafe socket
