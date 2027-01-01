module internal ClaimGrind.Tests.Architecture.ProjectReferences

open ClaimGrind.CommandLine

open System.Diagnostics
open System.IO
open System.Text.Json

let private evaluate path arguments =
    let start =
        ProcessStartInfo(
            "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    for argument in [ "msbuild"; path; "-nologo"; "-verbosity:quiet" ] @ arguments do
        start.ArgumentList.Add argument

    use child = Process.Start start |> nonNull
    let output = child.StandardOutput.ReadToEndAsync()
    let errors = child.StandardError.ReadToEndAsync()

    if not (child.WaitForExit 30000) then
        child.Kill true
        invalidOp "Project reference evaluation timed out."

    if child.ExitCode <> 0 then
        invalidOp ("Project reference evaluation failed: " + errors.Result)

    output.Result

let shippingConfigurations cli =
    let runtimes = (evaluate cli [ "-getProperty:RuntimeIdentifiers" ]).Trim()

    [
        "Debug", None
        "Release", None
        for runtime in runtimes.Split(';', System.StringSplitOptions.RemoveEmptyEntries) do
            "Release", Some runtime
    ]

/// What a project declares for one configuration, after imports and conditions.
type References =
    {
        Projects: Set<string>
        Packages: Set<string>
        Frameworks: Set<string>
        /// Assemblies named directly, outside any package.
        Assemblies: Set<string>
    }

/// Evaluate imports and conditions without maintaining a second project graph.
let read (configuration, runtime) path =
    let arguments =
        [
            $"-property:Configuration={configuration}"
            match runtime with
            | Some value ->
                $"-property:RuntimeIdentifier={value}"
                $"-property:ClaimGrindCliReleaseRid={value}"
            | None -> ()
            "-getItem:ProjectReference,PackageReference,FrameworkReference,Reference"
        ]

    use document = JsonDocument.Parse(evaluate path arguments)
    let items = document.RootElement.GetProperty "Items"

    let values (kind: string) (property: string) =
        items.GetProperty(kind).EnumerateArray()
        |> Seq.map (fun item -> item.GetProperty(property).GetString() |> nonNull)

    {
        Projects = values "ProjectReference" "FullPath" |> Seq.map Path.GetFullPath |> Set.ofSeq
        Packages = values "PackageReference" "Identity" |> Set.ofSeq
        Frameworks = values "FrameworkReference" "Identity" |> Set.ofSeq
        Assemblies = values "Reference" "Identity" |> Set.ofSeq
    }

/// Allowed direct edges; removing an unnecessary edge preserves the boundary.
let allowed =
    [
        "ClaimGrind.CommandLine", [ "ClaimGrind.Domain"; "ClaimGrind.Json" ]
        "ClaimGrind.Json", []
        "ClaimGrind.Domain", []
        "ClaimGrind.Application.Contracts", [ "ClaimGrind.Domain" ]
        "ClaimGrind.Presentation",
        [ "ClaimGrind.Domain"; "ClaimGrind.Application.Contracts"; "ClaimGrind.Json" ]
        "ClaimGrind.Wire",
        [
            "ClaimGrind.ValueFormat"
            "ClaimGrind.Domain"
            "ClaimGrind.Application.Contracts"
            "ClaimGrind.Json"
            "ClaimGrind.Presentation"
        ]
        "ClaimGrind.ValueFormat", [ "ClaimGrind.Domain"; "ClaimGrind.Json" ]
        "ClaimGrind.RecordFormat",
        [ "ClaimGrind.Domain"; "ClaimGrind.Json"; "ClaimGrind.ValueFormat" ]
        "ClaimGrind.Application",
        [
            "ClaimGrind.Domain"
            "ClaimGrind.Application.Contracts"
            "ClaimGrind.RecordFormat"
            "ClaimGrind.Json"
        ]
        "ClaimGrind.HostSecurity", []
        "ClaimGrind.Server",
        [
            "ClaimGrind.CommandLine"
            "ClaimGrind.RecordFormat"
            "ClaimGrind.Application.Contracts"
            "ClaimGrind.Application"
            "ClaimGrind.Wire"
            "ClaimGrind.Presentation"
            "ClaimGrind.Domain"
            "ClaimGrind.HostSecurity"
            "ClaimGrind.Json"
        ]
        "ClaimGrind.Cli",
        [
            "ClaimGrind.CommandLine"
            "ClaimGrind.Application.Contracts"
            "ClaimGrind.Wire"
            "ClaimGrind.Presentation"
            "ClaimGrind.Domain"
            "ClaimGrind.HostSecurity"
            "ClaimGrind.Json"
        ]

    ]
    |> List.map (fun (name, edges) -> name, Set.ofList edges)
    |> Map.ofList

let permitted (projects: Map<string, string>) project references =
    match Map.tryFind project allowed with
    | Some permitted -> Set.isSubset references (Set.map (fun name -> projects[name]) permitted)
    | None -> false

/// Allowed packages and frameworks beyond the ones every F# project has. No project may name an
/// assembly directly, because no lock file or advisory check would see it.
let allowedComponents =
    [
        "ClaimGrind.CommandLine", [], []
        "ClaimGrind.Json", [], []
        "ClaimGrind.Domain", [], []
        "ClaimGrind.Application.Contracts", [], []
        "ClaimGrind.Presentation", [], []
        "ClaimGrind.Wire", [], []
        "ClaimGrind.ValueFormat", [], []
        "ClaimGrind.RecordFormat", [], []
        "ClaimGrind.Application", [ "Npgsql" ], []
        "ClaimGrind.HostSecurity", [], []
        "ClaimGrind.Server",
        [
            "Acornima"
            "MailKit"
            "Microsoft.AspNetCore.Authentication.JwtBearer"
            "Microsoft.AspNetCore.Authentication.OpenIdConnect"
        ],
        [ "Microsoft.AspNetCore.App" ]
        "ClaimGrind.Cli",
        [
            "Duende.IdentityModel"
            "Duende.IdentityModel.OidcClient"
            "Meziantou.Framework.Unicode"
            "Wcwidth"
        ],
        []
    ]
    |> List.map (fun (name, packages, frameworks) ->
        name,
        (Set.ofList ("FSharp.Core" :: packages), Set.ofList ("Microsoft.NETCore.App" :: frameworks)))
    |> Map.ofList

let componentsPermitted project references =
    match Map.tryFind project allowedComponents with
    | Some(packages, frameworks) ->
        Set.isSubset references.Packages packages
        && Set.isSubset references.Frameworks frameworks
        && references.Assemblies.IsEmpty
    | None -> false
