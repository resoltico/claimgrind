module internal ClaimGrind.TestSupport.ThirdPartyNotices

open System
open System.IO
open ThirdPartyNoticeManifest

let private runtimeFile (path: string) =
    let extension = Path.GetExtension path
    List.contains extension [ ".dll"; ".so"; ".dylib"; ".a"; ".o" ]

let private explained name known (relative: string) =
    Set.contains relative known
    || relative = name + ".deps.json"
    || relative = name + ".runtimeconfig.json"
    || relative = name + ".staticwebassets.endpoints.json"
    || relative = "web.config"
    || List.contains
        relative
        [ "LICENSE"; "PROJECT-NOTICE.md"; "LICENSE-COMMERCIAL.md"; "SOURCE.tar.gz" ]
    || (relative.StartsWith("wwwroot/", StringComparison.Ordinal)
        && not (runtimeFile relative))
    || (Path.GetExtension relative = ".pdb"
        && Set.contains (Path.ChangeExtension(relative, ".dll")) known)

let qualify root directory project publication =
    let name = ThirdPartyNoticeAssets.assemblyName root project

    let sourcePath =
        match project with
        | "ClaimGrind.Cli" -> "SOURCE.tar.gz"
        | "ClaimGrind.Server" -> Path.Combine("wwwroot", "SOURCE.tar.gz")
        | _ -> invalidArg (nameof project) "Unexpected shipped application."

    let manifest = delivered root directory sourcePath
    let assets = ThirdPartyNoticeAssets.graph root directory name publication manifest
    let native = ThirdPartyNoticeAssets.host directory name publication manifest

    let notices =
        "third-party-notices.json" :: (manifest.Texts |> List.map _.File)
        |> List.map (fun file -> "licenses/" + file)

    let known =
        assets
        |> List.map _.Path
        |> Set.ofList
        |> Set.union (Option.toList native |> Set.ofList)
        |> Set.union (Set.ofList notices)

    for file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories) do
        let relative =
            Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/')

        require (explained name known relative)

    assets
    |> List.filter (fun asset ->
        manifest.Packages |> List.exists (fun item -> item.Identity = asset.Library))
    |> List.map _.Library
    |> Set.ofList
