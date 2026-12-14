module ClaimGrind.TestSupport.RepositoryRoot

open System
open System.IO

let private isRepositoryRoot (directory: string) =
    File.Exists(Path.Combine(directory, "ClaimGrind.slnx"))
    && File.Exists(Path.Combine(directory, "Directory.Build.props"))
    && File.Exists(Path.Combine(directory, "tests/ClaimGrind.Tests/ClaimGrind.Tests.fsproj"))

let tryFindFrom (startDirectory: string) =
    if
        String.IsNullOrWhiteSpace(startDirectory)
        || not (Path.IsPathFullyQualified(startDirectory))
    then
        None
    else
        let rec search (directory: DirectoryInfo) =
            if isRepositoryRoot directory.FullName then
                Some directory.FullName
            else
                match directory.Parent with
                | null -> None
                | parent -> search parent

        search (DirectoryInfo(Path.GetFullPath(startDirectory)))

let find () =
    [ AppContext.BaseDirectory; Environment.CurrentDirectory ]
    |> List.tryPick tryFindFrom
    |> Option.defaultWith (fun () ->
        invalidOp "Could not locate the ClaimGrind repository root from test runtime directories.")
