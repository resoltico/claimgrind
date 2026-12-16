module internal ClaimGrind.TestSupport.PublishedClientClosure

open System.IO
open System.Text.Json

let private forbidden = set [ "ClaimGrind.Application"; "ClaimGrind.RecordFormat" ]

/// Inspect actual deliverable files and resolved dependency identities, including copied assemblies.
let violations directory =
    let files =
        Directory.EnumerateFiles(directory, "*.dll", SearchOption.AllDirectories)
        |> Seq.map Path.GetFileNameWithoutExtension
        |> Set.ofSeq

    use dependencies =
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "claimgrind.deps.json")))

    let libraries =
        dependencies.RootElement.GetProperty("libraries").EnumerateObject()
        |> Seq.map (fun library -> library.Name.Split('/')[0])
        |> Set.ofSeq

    Set.intersect forbidden (Set.union files libraries) |> Set.toList
