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

let private damageCases () =
    [
        "missing project notice",
        fun directory -> File.Delete(Path.Combine(directory, "PROJECT-NOTICE.md"))
        "missing source", fun directory -> File.Delete(Path.Combine(directory, "SOURCE.tar.gz"))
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

        for name in [ "ClaimGrind.Cli"; "ClaimGrind.Server"; "ClaimGrind.Server" ] do
            let binary = PublishedProcesses.publish root directory name
            let output = Path.GetDirectoryName binary |> nonNull
            distributed <- Set.union distributed (ThirdPartyNotices.qualify root output name)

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
                (fun () -> ThirdPartyNotices.qualify root target "ClaimGrind.Cli" |> ignore)
                reason

        manifestRefusals directory root
    finally
        Directory.Delete(directory, true)

[<Tests>]
let tests =
    testCase
        "third-party notices cover publications and refuse incomplete distribution evidence"
        qualify
