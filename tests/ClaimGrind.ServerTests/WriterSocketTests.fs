module ClaimGrind.ServerTests.WriterSocketTests

open System
open System.IO
open System.Net.Sockets
open Expecto
open ClaimGrind.Server

let private mode (value: int) = enum<UnixFileMode> value

/// A socket directory as Compose gives it to the writer: this user's, mode 0711.
let private withDirectory (directoryMode: int) action =
    let parent = Directory.CreateTempSubdirectory "cgs-"

    try
        let directory = Path.Combine(parent.FullName, "socket")
        Directory.CreateDirectory directory |> ignore
        File.SetUnixFileMode(directory, mode directoryMode)
        action parent.FullName directory (Path.Combine(directory, "writer.sock"))
    finally
        for entry in
            Directory.EnumerateDirectories(parent.FullName, "*", SearchOption.AllDirectories) do
            File.SetUnixFileMode(entry, mode 0o700)

        parent.Delete true

let private refused (socket: string) =
    try
        WriterSocket.prepare socket
        failtest "The socket directory must be refused"
    with WebStartupException WebStartupProblem.SocketDirectoryUnsafe ->
        ()

let private plantedSocket (socket: string) =
    use listener =
        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

    listener.Bind(UnixDomainSocketEndPoint socket)

[<Tests>]
let tests =
    testList
        "writer socket directory"
        [
            testCase "what an earlier writer left at the socket path is cleared" (fun () ->
                withDirectory 0o711 (fun parent _ socket ->
                    for plant in
                        [
                            (fun () -> File.WriteAllText(socket, "planted"))
                            (fun () -> plantedSocket socket)
                            (fun () ->
                                let target = Path.Combine(parent, "kept")
                                File.WriteAllText(target, "kept")
                                File.CreateSymbolicLink(socket, target) |> ignore)
                        ] do
                        plant ()
                        WriterSocket.prepare socket
                        Expect.isFalse (Path.Exists socket) "The planted entry is gone"

                    Expect.equal
                        (File.ReadAllText(Path.Combine(parent, "kept")))
                        "kept"
                        "A link is removed, never followed"

                    WriterSocket.prepare socket))

            testCase
                "a directory others can write or that is not this user's own is refused"
                (fun () ->
                    for unsafeMode in [ 0o777; 0o1777; 0o731; 0o713 ] do
                        withDirectory unsafeMode (fun _ _ socket -> refused socket)

                    // Root's directory, which no one else can write, is still not the writer's own.
                    refused "/usr/claimgrind-writer.sock"

                    withDirectory 0o711 (fun parent directory _ ->
                        let link = Path.Combine(parent, "linked")
                        Directory.CreateSymbolicLink(link, directory) |> ignore
                        refused (Path.Combine(link, "writer.sock"))
                        refused (Path.Combine(parent, "missing", "writer.sock"))))

            testCase "a directory planted at the socket path is refused and kept" (fun () ->
                withDirectory 0o711 (fun _ _ socket ->
                    Directory.CreateDirectory socket |> ignore
                    refused socket
                    Expect.isTrue (Directory.Exists socket) "Nothing is removed recursively"))
        ]
