module internal ClaimGrind.TestSupport.ThirdPartyNoticeManifest

open System
open System.IO
open System.Security.Cryptography
open System.Text.Json

let refuse () =
    invalidOp "Third-party publication notice coverage refused."

let require condition =
    if not condition then
        refuse ()

let fields expected (value: JsonElement) =
    require (value.ValueKind = JsonValueKind.Object)
    let names = value.EnumerateObject() |> Seq.map _.Name |> Seq.toList

    require (
        names.Length = (Set.ofList names).Count
        && Set.ofList names = Set.ofList expected
    )

let text (name: string) (value: JsonElement) =
    let field = value.GetProperty name
    require (field.ValueKind = JsonValueKind.String)
    let result = field.GetString() |> nonNull
    require (not (String.IsNullOrWhiteSpace result))
    result

let strings (name: string) (value: JsonElement) =
    let field = value.GetProperty name
    require (field.ValueKind = JsonValueKind.Array)

    let values =
        field.EnumerateArray()
        |> Seq.map (fun item -> item.GetString() |> nonNull)
        |> Seq.toList

    require (not values.IsEmpty && values.Length = (Set.ofList values).Count)
    values

let filename (name: string) =
    require (
        name <> ""
        && name <> "."
        && name <> ".."
        && name = Path.GetFileName name
        && not (name.Contains '\\')
    )

    name

type Text = { File: string; Hash: string }

type Package =
    {
        Identity: string
        Texts: string list
        Assets: string list
    }

type Host =
    {
        Assets: string list
        Texts: string list
    }

type Manifest =
    {
        Texts: Text list
        Packages: Package list
        Host: Host
    }

let private notice (value: JsonElement) =
    fields [ "file"; "sha256"; "source" ] value
    text "source" value |> ignore

    {
        File = text "file" value |> filename
        Hash = text "sha256" value
    }

let private package (value: JsonElement) =
    fields
        [
            "id"
            "version"
            "repository"
            "packageRevision"
            "licenseRevision"
            "texts"
            "assets"
        ]
        value

    for field in [ "repository"; "packageRevision"; "licenseRevision" ] do
        text field value |> ignore

    {
        Identity = text "id" value + "/" + text "version" value
        Texts = strings "texts" value |> List.map filename
        Assets = strings "assets" value
    }

let private host (value: JsonElement) =
    fields [ "assets"; "texts" ] value

    {
        Assets = strings "assets" value |> List.map filename
        Texts = strings "texts" value |> List.map filename
    }

let read path =
    use document = JsonDocument.Parse(File.ReadAllBytes(path).AsMemory())
    let root = document.RootElement
    fields [ "format"; "scope"; "texts"; "packages"; "host" ] root
    require (root.GetProperty("format").GetInt32() = 1)
    text "scope" root |> ignore

    let texts =
        root.GetProperty("texts").EnumerateArray() |> Seq.map notice |> Seq.toList

    let packages =
        root.GetProperty("packages").EnumerateArray() |> Seq.map package |> Seq.toList

    require (
        not texts.IsEmpty
        && texts.Length = (texts |> List.map _.File |> Set.ofList).Count
    )

    require (
        not packages.IsEmpty
        && packages.Length = (packages |> List.map _.Identity |> Set.ofList).Count
    )

    let host = host (root.GetProperty "host")
    let known = texts |> List.map _.File |> Set.ofList

    for names in host.Texts :: (packages |> List.map _.Texts) do
        require (names |> List.forall (fun name -> Set.contains name known))

    {
        Texts = texts
        Packages = packages
        Host = host
    }

let exactFile expected actual =
    let bytes = File.ReadAllBytes expected
    require (bytes.Length > 0 && bytes = File.ReadAllBytes actual)

/// The source inventory eng/source-archive.sh publishes: Git index membership in a checkout,
/// otherwise the SOURCE-FILES inventory of an extracted source archive.
let sourceInventory root =
    if
        Directory.Exists(Path.Combine(root, ".git"))
        || File.Exists(Path.Combine(root, ".git"))
    then
        let start =
            Diagnostics.ProcessStartInfo(
                "git",
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                UseShellExecute = false
            )

        for argument in [ "ls-files"; "-z" ] do
            start.ArgumentList.Add argument

        use git = Diagnostics.Process.Start start |> nonNull
        use bytes = new MemoryStream()
        git.StandardOutput.BaseStream.CopyTo bytes
        git.WaitForExit()
        require (git.ExitCode = 0)
        bytes.ToArray()
    else
        File.ReadAllBytes(Path.Combine(root, "SOURCE-FILES"))

/// Require the delivered source archive to hold exactly the source inventory, with current bytes,
/// plus the SOURCE-FILES inventory itself. Compressed bytes and tar metadata are not compared.
let sourceComplete root (archivePath: string) =
    let inventory = sourceInventory root

    let expected =
        Text.Encoding.UTF8.GetString(inventory).Split('\000', StringSplitOptions.RemoveEmptyEntries)
        |> Array.toList

    require (not expected.IsEmpty && expected.Length = (Set.ofList expected).Count)
    require (not (List.contains "SOURCE-FILES" expected))
    require (File.Exists archivePath)
    use compressed = File.OpenRead archivePath

    use archive =
        new System.IO.Compression.GZipStream(
            compressed,
            System.IO.Compression.CompressionMode.Decompress
        )

    use reader = new System.Formats.Tar.TarReader(archive)
    let found = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
    let wanted = Set.ofList expected
    let mutable entry = reader.GetNextEntry()

    while not (isNull entry) do
        let item = nonNull entry

        require (
            (item.EntryType = System.Formats.Tar.TarEntryType.RegularFile
             || item.EntryType = System.Formats.Tar.TarEntryType.V7RegularFile)
            && found.Add item.Name
        )

        use bytes = new MemoryStream()

        match Option.ofObj item.DataStream with
        | Some data -> data.CopyTo bytes
        | None -> ()

        if item.Name = "SOURCE-FILES" then
            require (bytes.ToArray() = inventory)
        else
            require (Set.contains item.Name wanted)
            require (bytes.ToArray() = File.ReadAllBytes(Path.Combine(root, item.Name)))

        entry <- reader.GetNextEntry()

    require (found.Count = expected.Length + 1 && found.Contains "SOURCE-FILES")

let delivered root directory sourcePath =
    let owner = Path.Combine(root, "eng/licenses")
    let output = Path.Combine(directory, "licenses")
    let manifest = read (Path.Combine(owner, "third-party-notices.json"))

    exactFile
        (Path.Combine(owner, "third-party-notices.json"))
        (Path.Combine(output, "third-party-notices.json"))

    for entry in manifest.Texts do
        let source = Path.Combine(owner, entry.File)
        require (Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes source)) = entry.Hash)
        exactFile source (Path.Combine(output, entry.File))

    for file in [ "LICENSE"; "PROJECT-NOTICE.md"; "LICENSE-COMMERCIAL.md" ] do
        exactFile (Path.Combine(root, file)) (Path.Combine(directory, file))

    let sourceArchive = Path.Combine(directory, sourcePath)

    require (
        Directory.EnumerateFiles(directory, "SOURCE.tar.gz", SearchOption.AllDirectories)
        |> Seq.toList =
            [ sourceArchive ]
    )

    sourceComplete root sourceArchive
    manifest
