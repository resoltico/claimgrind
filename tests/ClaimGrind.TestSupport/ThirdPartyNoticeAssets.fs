module internal ClaimGrind.TestSupport.ThirdPartyNoticeAssets

open System
open System.IO
open System.Text.Json
open System.Reflection
open System.Runtime.Versioning
open ThirdPartyNoticeManifest

type Asset =
    {
        Path: string
        Library: string
        Kind: string
    }

/// How the publication starts its main assembly.
[<RequireQualifiedAccess>]
type Entry =
    /// The CLI's native host starts the main assembly.
    | AppHost
    /// The container starts `dotnet <assembly>.dll`; a native host is not part of the payload.
    | ManagedOnly

/// The expected publication contract, supplied by the caller rather than read from the files.
[<NoComparison>]
type Publication =
    {
        /// None for a development publication that follows the build host.
        Rid: string option
        Entry: Entry
    }

let private unique (value: JsonElement) =
    let names = value.EnumerateObject() |> Seq.map _.Name |> Seq.toList
    require (names.Length = (Set.ofList names).Count)

let assemblyName root project =
    let path = Path.Combine(root, "src", project, project + ".fsproj")
    let document = System.Xml.Linq.XDocument.Load path

    document.Descendants(System.Xml.Linq.XName.Get "AssemblyName")
    |> Seq.tryHead
    |> Option.map _.Value
    |> Option.defaultValue project

let private owned root =
    Directory.EnumerateFiles(Path.Combine(root, "src"), "*.fsproj", SearchOption.AllDirectories)
    |> Seq.map (Path.GetFileNameWithoutExtension >> assemblyName root)
    |> Set.ofSeq

let private resource (entry: JsonProperty) =
    let locale = text "locale" entry.Value |> filename
    Path.Combine(locale, (Path.GetFileName entry.Name))

let private assets identity (library: JsonElement) =
    unique library

    let allowed =
        Set.ofList
            [
                "dependencies"
                "runtime"
                "resources"
                "native"
                "compile"
                "runtimeTargets"
            ]

    for property in library.EnumerateObject() do
        require (Set.contains property.Name allowed)

        if property.Name = "runtimeTargets" then
            require (property.Value.EnumerateObject() |> Seq.isEmpty)

    [
        for kind in [ "runtime"; "resources"; "native" ] do
            let mutable entries = Unchecked.defaultof<JsonElement>

            if library.TryGetProperty(kind, &entries) then
                unique entries

                for entry in entries.EnumerateObject() do
                    let path =
                        if kind = "resources" then
                            resource entry
                        else
                            (Path.GetFileName entry.Name)

                    require (not (String.IsNullOrWhiteSpace path))

                    yield
                        {
                            Path = path
                            Library = identity
                            Kind = kind
                        }
    ]

let private ownLibrary inventory kind (identity: string) =
    let name = identity.Split('/')[0]

    let owner =
        match kind with
        | "project" -> name
        | "reference" ->
            require (name.EndsWith(".Reference", StringComparison.Ordinal))
            name.Substring(0, name.Length - ".Reference".Length)
        | _ -> refuse ()

    require (Set.contains owner inventory)
    owner

let private review inventory (manifest: Manifest) kind identity (entries: Asset list) =
    if kind = "package" then
        let package =
            manifest.Packages |> List.tryFind (fun entry -> entry.Identity = identity)

        let approved = package |> Option.defaultWith refuse |> _.Assets |> Set.ofList

        for entry in entries do
            require (
                Set.contains
                    (entry.Kind + ":" + entry.Path.Replace(Path.DirectorySeparatorChar, '/'))
                    approved
            )
    else
        let owner = ownLibrary inventory kind identity

        for entry in entries do
            require (entry.Kind = "runtime" && entry.Path = owner + ".dll")

let graph root directory name (publication: Publication) (manifest: Manifest) =
    use document =
        JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(directory, name + ".deps.json")).AsMemory()
        )

    let data = document.RootElement
    let selected = data.GetProperty("runtimeTarget") |> text "name"

    let framework =
        typeof<Manifest>.Assembly.GetCustomAttribute<TargetFrameworkAttribute>()
        |> nonNull
        |> _.FrameworkName

    let expected =
        match publication.Rid with
        | None -> framework
        | Some rid -> framework + "/" + rid

    require (selected = expected)
    let target = data.GetProperty("targets").GetProperty selected
    let libraries = data.GetProperty "libraries"
    unique target
    unique libraries
    let inventory = owned root
    let found = ResizeArray<Asset>()

    for library in target.EnumerateObject() do
        let entries = assets library.Name library.Value

        if not entries.IsEmpty then
            let kind = libraries.GetProperty(library.Name) |> text "type"

            review inventory manifest kind library.Name entries

            for entry in entries do
                require (File.Exists(Path.Combine(directory, entry.Path)))
                found.Add entry

    let paths = found |> Seq.map _.Path |> Seq.toList
    require (paths.Length = (Set.ofList paths).Count)
    found |> Seq.toList

let private frameworkDependent directory name =
    use runtime =
        JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(directory, name + ".runtimeconfig.json")).AsMemory()
        )

    let options = runtime.RootElement.GetProperty "runtimeOptions"
    let mutable value = Unchecked.defaultof<JsonElement>
    require (not (options.TryGetProperty("includedFrameworks", &value)))

    let frameworks =
        [
            if options.TryGetProperty("framework", &value) then
                yield value

            if options.TryGetProperty("frameworks", &value) then
                yield! value.EnumerateArray()
        ]

    require (
        frameworks
        |> List.exists (fun framework ->
            text "name" framework = "Microsoft.NETCore.App"
            || text "name" framework = "Microsoft.AspNetCore.App")
    )

/// Returns the native host file when the publication form requires one.
let host directory name (publication: Publication) (manifest: Manifest) =
    frameworkDependent directory name
    require (File.Exists(Path.Combine(directory, name + ".dll")))

    match publication.Entry with
    | Entry.ManagedOnly ->
        // The unexplained-file check rejects a native host that this form does not list.
        require (not (File.Exists(Path.Combine(directory, name))))
        None
    | Entry.AppHost ->
        require (List.contains name manifest.Host.Assets)
        let path = Path.Combine(directory, name)
        require (File.Exists path)

        publication.Rid
        |> Option.iter (fun rid -> ReleaseTargets.requireExecutable (ReleaseTargets.find rid) path)

        Some name
