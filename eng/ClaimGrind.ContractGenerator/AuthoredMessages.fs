namespace ClaimGrind.ContractGeneration

open System
open System.Reflection
open System.IO
open System.Text.RegularExpressions
open ClaimGrind.Presentation

/// Resource I/O is isolated from the generator's testable catalog admission.
module AuthoredMessages =
    type Issue = ClaimGrind.Presentation.LocalizationPolicy.Issue

    let private admitted =
        lazy
            (let assembly = Assembly.GetExecutingAssembly()

             let resources =
                 assembly.GetManifestResourceNames()
                 |> Array.filter (fun name ->
                     name.StartsWith("ClaimGrind.Localization.", StringComparison.Ordinal))
                 |> Array.groupBy (fun name -> name.Split('.')[2])
                 |> Array.map (fun (language, names) ->
                     language,
                     names
                     |> Array.map (fun name ->
                         use stream = assembly.GetManifestResourceStream(name) |> nonNull
                         use bytes = new MemoryStream()
                         stream.CopyTo bytes
                         bytes.ToArray())
                     |> Array.toList)
                 |> Map.ofArray

             for language in Map.keys resources do
                 if
                     not (
                         List.contains language ClaimGrind.Presentation.LocalizationPolicy.languages
                     )
                 then
                     invalidOp ("Unknown localization language: " + language)

             let english = LocalizationPolicy.readEnglish resources["en"]
             let englishTexts = LocalizationPolicy.englishTexts english

             let translated =
                 LocalizationPolicy.languages
                 |> List.filter ((<>) "en")
                 |> List.map (fun language ->
                     let sources = Map.tryFind language resources |> Option.defaultValue []
                     language, LocalizationPolicy.readTranslations language sources)
                 |> Map.ofList

             let localized =
                 translated
                 |> Map.map (fun language -> LocalizationPolicy.resolve language englishTexts)
                 |> Map.add "en" (englishTexts, [])

             let authored =
                 translated
                 |> Map.map (fun _ ->
                     Map.map (fun _ (entry: LocalizationPolicy.Translation) -> entry.Text))
                 |> Map.add "en" englishTexts

             english, authored, localized)

    let english () = let data, _, _ = admitted.Value in data

    let texts () =
        let _, texts, _ = admitted.Value in texts

    let all () =
        let _, _, localized = admitted.Value
        localized |> Map.map (fun _ (entries, _) -> Map.toList entries)

    let issues () =
        let _, _, localized = admitted.Value
        localized |> Map.toList |> List.collect (snd >> snd)

    let browserSources () =
        let assembly = Assembly.GetExecutingAssembly()

        let digest name =
            use stream = assembly.GetManifestResourceStream(name) |> nonNull
            Security.Cryptography.SHA256.HashData stream |> Convert.ToHexStringLower

        [
            for language in ClaimGrind.Presentation.LocalizationPolicy.languages do
                $"core/{language}", digest $"ClaimGrind.Localization.{language}.json"
                $"chrome/{language}", digest $"ClaimGrind.Localization.{language}.browser.json"
            "policy", digest "ClaimGrind.BrowserCatalogPolicy.fs"
        ]
        |> Map.ofList

    let required (issues: Issue list) =
        issues
        |> List.filter (fun issue ->
            (ClaimGrind.Presentation.LocalizationPolicy.languageOption issue.Language).required)

    let requiredIssues () = required (issues ())

    let internal root () =
        let rec find directory =
            if File.Exists(Path.Combine(directory, "ClaimGrind.slnx")) then
                Some directory
            else
                match Directory.GetParent directory with
                | null -> None
                | parent -> find parent.FullName

        find (Directory.GetCurrentDirectory())
        |> Option.orElseWith (fun () -> find AppContext.BaseDirectory)
        |> Option.defaultWith (fun () ->
            invalidOp "Run the contract generator in a ClaimGrind checkout.")

    let references renderer =
        let directory =
            Path.Combine(
                root (),
                if renderer = "browser" then
                    "web/src"
                else
                    "src/ClaimGrind.Cli"
            )

        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        |> Seq.filter (fun path ->
            not (
                path.Split(Path.DirectorySeparatorChar)
                |> Array.exists (fun part -> List.contains part [ "generated"; "obj"; "bin" ])
            )
            && List.contains
                (Path.GetExtension path)
                (if renderer = "browser" then
                     [ ".ts"; ".tsx" ]
                 else
                     [ ".fs" ]))
        |> Seq.collect (fun path ->
            Regex.Matches(File.ReadAllText path, "[\"']((?:ui|cli)\\.[A-Za-z0-9_.-]+)[\"']")
            |> Seq.map (fun matched -> matched.Groups[1].Value))
        |> Set.ofSeq
