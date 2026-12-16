/// The supported CLI distribution, authored independently of the project property that produces it.
module internal ClaimGrind.TestSupport.ReleaseTargets

open System
open System.Buffers.Binary
open System.IO
open System.Text

[<RequireQualifiedAccess>]
type Executable =
    /// A Linux ELF executable started by the named program interpreter.
    | Elf of machine: uint16 * interpreter: string
    /// A thin 64-bit Mach-O executable for the named CPU type.
    | MachO of cpuType: int

[<NoComparison>]
type Target =
    {
        Rid: string
        /// RuntimeInformation.OSArchitecture/ProcessArchitecture name of the native process.
        Architecture: string
        Executable: Executable
    }

let private elfX86_64 = 62us
let private elfAArch64 = 183us
let private machOArm64 = 0x0100000C

/// Exactly the supported CLI release targets.
let cli =
    [
        {
            Rid = "linux-musl-x64"
            Architecture = "X64"
            Executable = Executable.Elf(elfX86_64, "/lib/ld-musl-x86_64.so.1")
        }
        {
            Rid = "linux-musl-arm64"
            Architecture = "Arm64"
            Executable = Executable.Elf(elfAArch64, "/lib/ld-musl-aarch64.so.1")
        }
        {
            Rid = "osx-arm64"
            Architecture = "Arm64"
            Executable = Executable.MachO machOArm64
        }
    ]

let archiveName rid = "claimgrind-cli-" + rid + ".tar.gz"

let find rid =
    cli
    |> List.tryFind (fun target -> target.Rid = rid)
    |> Option.defaultWith (fun () -> invalidOp ("Unsupported CLI release target: " + rid))

let private refuse reason =
    invalidOp ("Native executable does not match its release target: " + reason)

let private u16 (bytes: byte array) offset =
    BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlySpan(bytes, offset, 2))

let private u32 (bytes: byte array) offset =
    BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan(bytes, offset, 4))

let private u64 (bytes: byte array) offset =
    BinaryPrimitives.ReadUInt64LittleEndian(ReadOnlySpan(bytes, offset, 8))

let private elf (bytes: byte array) =

    if bytes.Length < 64 || bytes[0..3] <> [| 0x7Fuy; byte 'E'; byte 'L'; byte 'F' |] then
        refuse "not an ELF file"

    // Supported Linux targets are 64-bit little-endian.
    if bytes[4] <> 2uy || bytes[5] <> 1uy then
        refuse "not a 64-bit little-endian ELF file"

    let machine = u16 bytes 18
    let tableOffset = u64 bytes 32
    let entrySize = int (u16 bytes 54)
    let entries = int (u16 bytes 56)

    let interpreters =
        [
            for index in 0 .. entries - 1 do
                let entry = int64 tableOffset + int64 (index * entrySize)

                if entry < 0L || entry + 56L > int64 bytes.Length then
                    refuse "truncated program header table"

                let header = int entry

                // PT_INTERP
                if u32 bytes header = 3u then
                    let offset = u64 bytes (header + 8)
                    let size = u64 bytes (header + 32)

                    if size = 0UL || offset + size > uint64 bytes.Length then
                        refuse "invalid interpreter segment"

                    let text = Encoding.ASCII.GetString(bytes, int offset, int size)
                    yield text.TrimEnd '\000'
        ]

    match interpreters with
    | [ interpreter ] -> Executable.Elf(machine, interpreter)
    | _ -> refuse "expected exactly one program interpreter"

let private machO (bytes: byte array) =
    if bytes.Length < 32 || u32 bytes 0 <> 0xFEEDFACFu then
        refuse "not a thin 64-bit little-endian Mach-O file"

    Executable.MachO(int (u32 bytes 4))

/// Read the executable's own CPU and loader identity and require the target's values.
let requireExecutable (target: Target) path =
    let bytes = File.ReadAllBytes path

    let actual =
        match target.Executable with
        | Executable.Elf _ -> elf bytes
        | Executable.MachO _ -> machO bytes

    if actual <> target.Executable then
        refuse (sprintf "%s expects %A, found %A" target.Rid target.Executable actual)
