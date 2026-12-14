module ClaimGrind.AcceptanceTests.ThirdPartyNoticeTests

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.IO
open System.Text.Json.Nodes
open Expecto
open ClaimGrind.TestSupport

let private copy directory target =
    Directory.CreateDirectory target |> ignore

    for file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories) do
        let destination = Path.Combine(target, Path.GetRelativePath(directory, file))

        Directory.CreateDirectory(Path.GetDirectoryName destination |> nonNull)
        |> ignore

        File.Copy(file, destination)

let private changedDeps directory change =
    let file = Path.Combine(directory, "claimgrind.deps.json")
    let root = JsonNode.Parse(File.ReadAllText file) |> nonNull
    change root
    File.WriteAllText(file, root.ToJsonString())

let private selected (root: JsonNode) =
    let runtime = root["runtimeTarget"] |> nonNull
    let name = runtime["name"] |> nonNull |> _.GetValue<string>()

    root["targets"]
    |> nonNull
    |> fun targets -> targets[name] |> nonNull |> _.AsObject()

let private fsharpIdentity (entries: JsonObject) =
    entries
    |> Seq.map _.Key
    |> Seq.filter (fun identity -> identity.StartsWith("FSharp.Core/", StringComparison.Ordinal))
    |> Seq.exactlyOne

let private renamePackage replacement directory =
    changedDeps directory (fun root ->
        let target = selected root
        let libraries = root["libraries"] |> nonNull |> _.AsObject()

        for entries in [ target; libraries ] do
            let identity = fsharpIdentity entries
            let original = entries[identity] |> nonNull
            entries.Remove identity |> ignore
            entries.Add(replacement, original))

let private resource directory =
    Directory.EnumerateFiles(directory, "*.resources.dll", SearchOption.AllDirectories)
    |> Seq.head

let private omitResource directory =
    changedDeps directory (fun root ->
        let target = selected root
        let library = target[fsharpIdentity target] |> nonNull
        let entries = library["resources"] |> nonNull |> _.AsObject()
        let first = entries |> Seq.head |> _.Key
        entries.Remove first |> ignore)

let private unreviewedAsset kind file directory =
    File.WriteAllBytes(Path.Combine(directory, file), [| 1uy |])

    changedDeps directory (fun root ->
        let target = selected root
        let library = target[fsharpIdentity target] |> nonNull
        let mutable entries = Unchecked.defaultof<JsonNode | null>

        if not (library.AsObject().TryGetPropertyValue(kind, &entries)) then
            library[kind] <- JsonObject()

        let values = library[kind] |> nonNull |> _.AsObject()
        values.Add(file, JsonObject()))

/// Rewrite the delivered source archive, keeping only the members `keep` selects and
/// optionally changing one member's bytes. The result remains a valid gzip tar archive.
let private rewriteSource keep (change: string -> byte array -> byte array) directory =
    let path = Path.Combine(directory, "SOURCE.tar.gz")
    let members = ResizeArray<string * byte array>()

    do
        use input = File.OpenRead path

        use gzip =
            new System.IO.Compression.GZipStream(
                input,
                System.IO.Compression.CompressionMode.Decompress
            )

        use reader = new System.Formats.Tar.TarReader(gzip)
        let mutable entry = reader.GetNextEntry()

        while not (isNull entry) do
            let item = nonNull entry

            if keep item.Name then
                use bytes = new MemoryStream()
                (nonNull item.DataStream).CopyTo bytes
                members.Add(item.Name, change item.Name (bytes.ToArray()))

            entry <- reader.GetNextEntry()

    use output = File.Create path

    use gzip =
        new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Fastest)

    use writer = new System.Formats.Tar.TarWriter(gzip)

    for name, bytes in members do
        let entry =
            System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name)

        entry.DataStream <- new MemoryStream(bytes)
        writer.WriteEntry entry

/// A valid archive holding only the legal-notice source and the inventory.
let private truncatedSource =
    rewriteSource
        (fun name -> name = "src/ClaimGrind.Wire/LegalNotice.fs" || name = "SOURCE-FILES")
        (fun _ bytes -> bytes)

let private alteredSource =
    rewriteSource (fun _ -> true) (fun name bytes ->
        if name = "src/ClaimGrind.Cli/Program.fs" then
            Array.append bytes [| byte '\n' |]
        else
            bytes)

let private damageCases () =
    [
        "missing project notice",
        fun directory -> File.Delete(Path.Combine(directory, "PROJECT-NOTICE.md"))
        "missing source", fun directory -> File.Delete(Path.Combine(directory, "SOURCE.tar.gz"))
        "truncated source", truncatedSource
        "altered source", alteredSource
        "corrupt source",
        fun directory ->
            File.WriteAllText(Path.Combine(directory, "SOURCE.tar.gz"), "not a source archive")
        "absent text",
        fun directory -> File.Delete(Path.Combine(directory, "licenses/Microsoft-MIT.txt"))
        "empty text",
        fun directory ->
            File.WriteAllText(Path.Combine(directory, "licenses/Microsoft-MIT.txt"), "")
        "unrelated text",
        fun directory ->
            File.WriteAllText(Path.Combine(directory, "licenses/Microsoft-MIT.txt"), "unrelated")
        "unknown package", renamePackage "Unreviewed.Component/1.0.0"
        "unreviewed version", renamePackage "FSharp.Core/99.0.0"
        "unreviewed runtime asset", unreviewedAsset "runtime" "unreviewed.dll"
        "unreviewed native asset", unreviewedAsset "native" "unreviewed.so"
        "missing apphost", fun directory -> File.Delete(Path.Combine(directory, "claimgrind"))
        "unexplained runtime",
        fun directory -> File.WriteAllBytes(Path.Combine(directory, "unexplained.so"), [| 1uy |])
        "missing resource", fun directory -> File.Delete(resource directory)
        "omitted resource contribution", omitResource
        "test supervisor leaked",
        fun directory ->
            File.WriteAllBytes(Path.Combine(directory, "claimgrind-test-supervisor"), [| 1uy |])
    ]

let private manifestRefusals directory root =
    let source = Path.Combine(root, "eng/licenses/third-party-notices.json")
    let original = File.ReadAllText source
    let file = Path.Combine(directory, "invalid-notices.json")

    let missing = JsonNode.Parse(original) |> nonNull
    let texts = missing["texts"] |> nonNull |> _.AsArray()
    texts.RemoveAt 0
    let duplicate = JsonNode.Parse(original) |> nonNull
    let repeated = duplicate["packages"] |> nonNull |> _.AsArray()
    repeated.Add((repeated[0] |> nonNull).DeepClone())

    let cases =
        [
            "{}"
            original.Replace("\"format\": 1", "\"format\": 1, \"format\": 1")
            missing.ToJsonString()
            duplicate.ToJsonString()
        ]

    for content in cases do
        File.WriteAllText(file, content)

        Expect.throws
            (fun () -> ThirdPartyNoticeManifest.read file |> ignore)
            "Malformed coverage refuses"

let private qualify () =
    let root = RepositoryRoot.find ()

    let directory =
        Directory
            .CreateDirectory(
                Path.Combine(
                    root,
                    "artifacts",
                    "verification",
                    "third-party-notices-" + Guid.NewGuid().ToString("N")
                )
            )
            .FullName

    try
        let mutable distributed = Set.empty

        for name in [ "ClaimGrind.Cli"; "ClaimGrind.Server" ] do
            let binary = PublishedProcesses.publish root directory name
            let output = Path.GetDirectoryName binary |> nonNull

            distributed <-
                Set.union
                    distributed
                    (ThirdPartyNotices.qualify
                        root
                        output
                        name
                        (PublishedProcesses.publication name))

        let manifest =
            ThirdPartyNoticeManifest.read (
                Path.Combine(root, "eng/licenses/third-party-notices.json")
            )

        Expect.equal
            distributed
            (manifest.Packages |> List.map _.Identity |> Set.ofList)
            "No obsolete package review records"

        let original = Path.Combine(directory, "ClaimGrind.Cli")

        for index, (reason, damage) in damageCases () |> List.indexed do
            let target = Path.Combine(directory, string index)
            copy original target
            damage target

            Expect.throws
                (fun () ->
                    ThirdPartyNotices.qualify
                        root
                        target
                        "ClaimGrind.Cli"
                        (PublishedProcesses.publication "ClaimGrind.Cli")
                    |> ignore)
                reason

        let servedSource =
            Path.Combine(directory, "ClaimGrind.Server", "wwwroot", "SOURCE.tar.gz")

        let rootSource = Path.Combine(directory, "ClaimGrind.Server", "SOURCE.tar.gz")
        File.Copy(servedSource, rootSource)

        Expect.throws
            (fun () ->
                ThirdPartyNotices.qualify
                    root
                    (Path.GetDirectoryName rootSource |> nonNull)
                    "ClaimGrind.Server"
                    (PublishedProcesses.publication "ClaimGrind.Server")
                |> ignore)
            "A second source archive is rejected even when its bytes are identical"

        File.Delete rootSource

        // The container form starts the DLL with dotnet; an unused native host is refused.
        let server = Path.Combine(directory, "ClaimGrind.Server")
        let withHost = Path.Combine(directory, "server-with-apphost")
        copy server withHost
        File.WriteAllBytes(Path.Combine(withHost, "claimgrind-server"), [| 0x7Fuy |])

        Expect.throws
            (fun () ->
                ThirdPartyNotices.qualify
                    root
                    withHost
                    "ClaimGrind.Server"
                    (PublishedProcesses.publication "ClaimGrind.Server")
                |> ignore)
            "unused server native host"

        // A development publication follows the build host; a release RID must match exactly.
        for rid in [ "linux-musl-x64"; "linux-arm64"; "osx-arm64" ] do
            Expect.throws
                (fun () ->
                    ThirdPartyNotices.qualify
                        root
                        original
                        "ClaimGrind.Cli"
                        {
                            Rid = Some rid
                            Entry = ThirdPartyNoticeAssets.Entry.AppHost
                        }
                    |> ignore)
                ("RID-less dependency graph is not a " + rid + " release")

        manifestRefusals directory root
    finally
        Directory.Delete(directory, true)

[<Tests>]
let tests =
    testCase
        "third-party notices cover publications and refuse incomplete distribution evidence"
        qualify
