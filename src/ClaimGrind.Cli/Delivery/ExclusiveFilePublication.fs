module internal ClaimGrind.Cli.ExclusiveFilePublication

open System.IO
open System.Runtime.InteropServices

[<RequireQualifiedAccess>]
type Refusal =
    | Occupied
    | Io of errno: int

[<DllImport("libc", EntryPoint = "link", SetLastError = true)>]
extern int private link(
    [<MarshalAs(UnmanagedType.LPUTF8Str)>] string existing,
    [<MarshalAs(UnmanagedType.LPUTF8Str)>] string destination
)

/// Publish an already complete file without replacing any destination entry.
let publish source destination =
    // Use the same lexical path resolution as the managed file operations that staged the file.
    if link (Path.GetFullPath source, Path.GetFullPath destination) = 0 then
        Ok()
    else
        match Marshal.GetLastPInvokeError() with
        | 17 -> Error Refusal.Occupied // EEXIST on Darwin and Linux
        | errno -> Error(Refusal.Io errno)
