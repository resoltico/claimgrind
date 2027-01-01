module ClaimGrind.Tests.Architecture.ArchitectureTests

open ClaimGrind.CommandLine

open System
open System.IO
open System.Reflection
open System.Diagnostics
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open ClaimGrind.TestSupport
open Expecto
open ArchUnitNET.Loader
open type ArchUnitNET.Fluent.ArchRuleDefinition
open ClaimGrind.Tests.Architecture.NegativeFixtures
open ClaimGrind.Tests.Architecture.ApiRules

let private root = ClaimGrind.TestSupport.RepositoryRoot.find ()

let private projectPaths =
    lazy
        (Directory.EnumerateFiles(
            Path.Combine(root, "src"),
            "*.fsproj",
            SearchOption.AllDirectories
         )
         |> Seq.toArray)

let private products =
    lazy
        (projectPaths.Value
         |> Array.map (fun path ->
             let document = System.Xml.Linq.XDocument.Load path

             let name =
                 document.Descendants(System.Xml.Linq.XName.Get "AssemblyName")
                 |> Seq.tryHead
                 |> Option.map _.Value
                 |> Option.defaultValue (Path.GetFileNameWithoutExtension path)

             Assembly.Load name))

let private model =
    lazy
        (ArchLoader()
            .LoadAssemblies(
                Array.append
                    products.Value
                    [|
                        typeof<ClockCall>.Assembly
                        typeof<Guid>.Assembly
                        typeof<System.Security.Cryptography.RandomNumberGenerator>.Assembly
                        typeof<System.Net.Http.HttpClient>.Assembly
                        typeof<System.Net.Sockets.Socket>.Assembly
                        typeof<System.Net.Dns>.Assembly
                        Assembly.Load "System.Net.Requests"
                        Assembly.Load "System.Net.WebClient"
                        typeof<Console>.Assembly
                        typeof<Npgsql.NpgsqlConnection>.Assembly
                        typeof<Process>.Assembly
                        typeof<list<int>>.Assembly
                        typeof<System.Text.Json.JsonSerializer>.Assembly
                    |]
            )
            .Build())

let private check rule (assembly: Assembly) =
    ApiRules.check
        model.Value
        rule
        (assembly.GetName().Name |> nonNull)
        (ApiRules.subjects assembly)

/// Selects from the same subjects as a product's, so a control disappears with what it stands for.
let private rejectsMatching rule name pattern =
    let subjects =
        (ApiRules.subjects typeof<ClockCall>.Assembly).And().HaveFullNameMatching pattern

    Expect.isFalse
        (subjects.GetObjects model.Value |> Seq.isEmpty)
        $"The subjects include the compiled control {name}"

    Expect.isFalse
        ((ApiRules.rule model.Value rule subjects).HasNoViolations model.Value)
        $"The rule detects {name}, rather than only throwing"

    Expect.throwsT<InvalidOperationException>
        (fun () -> ApiRules.check model.Value rule name subjects)
        $"The prohibited dependency of {name} must be reported"

let private rejects rule (fixture: System.Type) =
    let name = fixture.FullName |> nonNull
    rejectsMatching rule name ("^" + RegularExpressions.Regex.Escape name + "$")

/// F# compiles a closure or task body to a type named after its member.
let private rejectsDeferred rule members =
    for name in members do
        rejectsMatching rule name (@"\+" + name + "@")

let private explicitInputs = ArchitectureRule.NotReach ApiRules.surroundings

/// Planted calls for each part of the surroundings, by its name.
let private surroundingsControls =
    [
        "clock", typeof<ClockCall>
        "environment", typeof<EnvironmentCall>
        "filesystem", typeof<FilesystemCall>
        "randomness", typeof<RandomnessCall>
        "HTTP", typeof<HttpCall>
        "sockets", typeof<SocketCall>
        "name resolution", typeof<NameResolutionCall>
        "time zones", typeof<TimeZoneCall>
        "current culture", typeof<CurrentCultureCall>
        "embedded resources", typeof<EmbeddedResourceCall>
        "time-ordered identifiers", typeof<TimeOrderedIdentifierCall>
        "local time", typeof<LocalTimeCall>
        "temporary paths", typeof<TemporaryPathCall>
        "key generation", typeof<KeyGenerationCall>
        "console", typeof<ConsoleCall>
        "console", typeof<FormattedPrintCall>
        "processes", typeof<ProcessCall>
        "delays", typeof<DelayCall>
        "sleeping", typeof<SleepCall>
        "periodic timers", typeof<PeriodicTimerCall>
        "application context", typeof<ApplicationContextCall>
        "application domain", typeof<ApplicationDomainCall>
        "operating system", typeof<OperatingSystemCall>
        "activation", typeof<ActivationCall>
        "assembly loading", typeof<AssemblyLoadingCall>
    ]

let private surroundingsRejected () =
    Expect.equal
        (ApiRules.surroundings |> List.map _.Name)
        (surroundingsControls |> List.map fst |> List.distinct)
        "Every part of the surroundings has a control"

    for name, fixture in surroundingsControls do
        let part = ApiRules.surroundings |> List.find (fun part -> part.Name = name)
        rejects (ArchitectureRule.NotReach [ part ]) fixture

    ApiRules.check
        model.Value
        explicitInputs
        "importing a key"
        ((ApiRules.subjects typeof<KeyImport>.Assembly)
            .And()
            .HaveFullName(typeof<KeyImport>.FullName |> nonNull))

    let absent =
        Target.DeclaredBy(RegularExpressions.Regex @"^System\.Net\.Mail\.SmtpClient$")

    Expect.equal
        (ApiRules.unmatched
            model.Value
            [
                {
                    ApiRules.Name = "a loaded type beside one of an assembly that is not loaded"
                    Targets =
                        [
                            Target.DeclaredBy(RegularExpressions.Regex @"^System\.IO\.File$")
                            absent
                        ]
                }
            ])
        [ string absent ]
        "A target that matches nothing is found even beside one that matches"

/// The types of one Application namespace and its children, for a pattern on full names.
let private applicationArea name =
    let area = "ClaimGrind.Application." + name

    // F# startup types retain the source filename, rather than its declaring namespace.
    let files =
        Directory.EnumerateFiles(
            Path.Combine(root, "src", "ClaimGrind.Application"),
            "*.fs",
            SearchOption.AllDirectories
        )
        |> Seq.filter (fun path ->
            RegularExpressions.Regex.IsMatch(
                File.ReadAllText path,
                @"\Anamespace " + RegularExpressions.Regex.Escape area + @"(\.|\s)"
            ))
        |> Seq.map (Path.GetFileNameWithoutExtension >> RegularExpressions.Regex.Escape)
        |> String.concat "|"

    Expect.isNotEmpty files $"The source files of {area} must be discovered"

    "^"
    + RegularExpressions.Regex.Escape area
    + @"(?:\.|$)|^<StartupCode\$ClaimGrind-Application>\.\$(?:"
    + files
    + @")(?:\+|$)"

/// Applies a rule to one Application namespace, deferred bodies included.
let private checkArea rule name =
    let selected =
        (ApiRules.subjects (Assembly.Load "ClaimGrind.Application"))
            .And()
            .HaveFullNameMatching(applicationArea name)

    Expect.exists
        (selected.GetObjects model.Value)
        (fun subject -> subject.FullName.StartsWith("<StartupCode$", StringComparison.Ordinal))
        $"The subjects of {name} include its deferred bodies"

    ApiRules.check model.Value rule name selected

let private ambientEffects () =
    Expect.isEmpty
        (ApiRules.unmatched model.Value ApiRules.surroundings)
        "Every forbidden target matches a loaded member by itself"

    for name in
        [
            "ClaimGrind.Json"
            "ClaimGrind.Wire"
            "ClaimGrind.Domain"
            "ClaimGrind.Application.Contracts"
            "ClaimGrind.RecordFormat"
            "ClaimGrind.ValueFormat"
            "ClaimGrind.Presentation"
            "ClaimGrind.CommandLine"
            "ClaimGrind.Application"
        ] do
        let assembly = Assembly.Load name

        if name = "ClaimGrind.Application" then
            let selected =
                (ApiRules.subjects assembly)
                    .And()
                    .DoNotHaveFullNameMatching(applicationArea "Storage")

            ApiRules.check model.Value explicitInputs name selected
        else
            check explicitInputs assembly

    rejectsDeferred explicitInputs [ "ClockInClosure"; "ClockInTask" ]

/// Storage talks to PostgreSQL and takes time and randomness for its records, but nothing else.
let private storageEffects () =
    let forbidden =
        [ "environment"; "filesystem"; "HTTP"; "sockets"; "name resolution"; "console" ]

    let parts =
        ApiRules.surroundings
        |> List.filter (fun part -> List.contains part.Name forbidden)

    Expect.equal parts.Length forbidden.Length "Every named part of the surroundings is found"
    checkArea (ArchitectureRule.NotReach parts) "Storage"

/// Decisions and the read model take rows from Storage and Reads.
let private databaseAccess () =
    for area in [ "Execution"; "ReadModel" ] do
        checkArea ArchitectureRule.DatabaseAccess area

    rejects ArchitectureRule.DatabaseAccess typeof<DatabaseDriverCall>
    rejects ArchitectureRule.DatabaseAccess typeof<DatabaseSessionCall>

    rejectsDeferred
        ArchitectureRule.DatabaseAccess
        [ "DriverInClosure"; "DriverInTask"; "SessionInClosure"; "SessionInTask" ]

let private importedReference projects =
    let directory = Directory.CreateTempSubdirectory("claimgrind-project-edge-")

    try
        let properties = Path.Combine(directory.FullName, "edge.props")

        let library = projects |> Map.find "ClaimGrind.Application"
        let escaped = System.Security.SecurityElement.Escape library

        File.WriteAllText(
            properties,
            $"""<Project><ItemGroup Condition="'$(Configuration)' == 'Release'"><ProjectReference Include="{escaped}" /><PackageReference Include="Npgsql" /><FrameworkReference Include="Microsoft.AspNetCore.App" /><Reference Include="Unlisted" /></ItemGroup></Project>"""
        )

        let path = Path.Combine(directory.FullName, "client.fsproj")
        File.WriteAllText(path, "<Project><Import Project=\"edge.props\" /></Project>")

        let debug = ProjectReferences.read ("Debug", None) path
        Expect.isEmpty debug.Projects "This imported edge is absent in Debug"

        Expect.isTrue
            (ProjectReferences.componentsPermitted "ClaimGrind.Wire" debug)
            "The imported components are absent in Debug"

        let references = ProjectReferences.read ("Release", None) path

        Expect.equal
            references.Projects
            (Set.singleton library)
            "The Release-only imported project edge is evaluated"

        Expect.isFalse
            (ProjectReferences.permitted projects "ClaimGrind.Wire" references.Projects)
            "Wire cannot declare the Application edge"

        for kind, only in
            [
                "package",
                { debug with
                    Packages = references.Packages
                }
                "framework",
                { debug with
                    Frameworks = references.Frameworks
                }
                "assembly",
                { debug with
                    Assemblies = references.Assemblies
                }
            ] do
            Expect.isFalse
                (ProjectReferences.componentsPermitted "ClaimGrind.Wire" only)
                $"Wire cannot declare the Release-only imported {kind}"

        let lookalike = Path.Combine(directory.FullName, "ClaimGrind.Domain.fsproj")

        Expect.isFalse
            (ProjectReferences.permitted projects "ClaimGrind.Wire" (Set.singleton lookalike))
            "A different project with an allowed filename is refused"
    finally
        directory.Delete true

let private projectEdges () =
    let projects =
        projectPaths.Value
        |> Array.map (fun path -> Path.GetFileNameWithoutExtension path, Path.GetFullPath path)
        |> Map.ofArray

    Expect.equal projects.Count projectPaths.Value.Length "Product project names are unique"

    Expect.equal
        (projects |> Map.keys |> Set.ofSeq)
        (ProjectReferences.allowed |> Map.keys |> Set.ofSeq)
        "Every product project has an edge policy"

    Expect.equal
        (projects |> Map.keys |> Set.ofSeq)
        (ProjectReferences.allowedComponents |> Map.keys |> Set.ofSeq)
        "Every product project has a package and framework policy"

    let configurations =
        ProjectReferences.shippingConfigurations projects["ClaimGrind.Cli"]

    Expect.equal
        (configurations |> List.choose snd)
        (ReleaseTargets.cli |> List.map _.Rid)
        "The CLI project declares exactly the supported release targets, once each, in order"

    for configuration in configurations do
        for KeyValue(name, path) in projects do
            let references = ProjectReferences.read configuration path

            Expect.isTrue
                (ProjectReferences.permitted projects name references.Projects)
                $"{name} evaluated project references for {configuration}"

            Expect.isTrue
                (ProjectReferences.componentsPermitted name references)
                $"{name} evaluated packages and frameworks for {configuration}: {references}"

    Expect.isTrue
        (ProjectReferences.permitted
            projects
            "ClaimGrind.Wire"
            (Set.singleton projects["ClaimGrind.Domain"]))
        "A smaller dependency surface preserves the boundary"

    Expect.isFalse
        (ProjectReferences.permitted projects "Unknown.Product" Set.empty)
        "A new project requires an explicit boundary policy"

    // Development tooling, such as the ledger seeder, reaches no shipped project's closure.
    let tooling =
        Directory.GetFiles(Path.Combine(root, "eng"), "*.fsproj", SearchOption.AllDirectories)

    Expect.isNonEmpty tooling "Development tooling projects are found"

    for path in tooling do
        for KeyValue(name, _) in projects do
            Expect.isFalse
                (ProjectReferences.permitted projects name (Set.singleton (Path.GetFullPath path)))
                $"{name} cannot reference {Path.GetFileName path}"

    importedReference projects

let private serializer () =
    for name in
        [
            "ClaimGrind.Json"
            "ClaimGrind.Wire"
            "ClaimGrind.RecordFormat"
            "ClaimGrind.ValueFormat"
        ] do
        check ArchitectureRule.Serializer (Assembly.Load name)

    rejects ArchitectureRule.Serializer typeof<JsonSerializerCall>
    rejectsDeferred ArchitectureRule.Serializer [ "SerializerInClosure"; "SerializerInTask" ]

/// The compiler keeps clients on the registry as long as each task's own module is internal.
let private exposedTasks () =
    let exposed =
        (Assembly.Load "ClaimGrind.Domain").GetExportedTypes()
        |> Seq.filter (fun candidate ->
            not candidate.IsNested
            && (candidate.Namespace |> Option.ofObj |> Option.defaultValue "")
                .StartsWith("ClaimGrind.Domain.Tasks", StringComparison.Ordinal))
        |> Seq.map _.FullName
        |> Seq.sort
        |> Seq.toList

    Expect.equal
        exposed
        [
            "ClaimGrind.Domain.Tasks.Registry"
            "ClaimGrind.Domain.Tasks.Task"
            "ClaimGrind.Domain.Tasks.TaskModule"
        ]
        "Clients see the task registry and no task's implementation"

/// Every assembly that may see a product's internals: test projects, their shared support, and the
/// relay fuzzer, which drives the server's own relay code and ships with nothing.
let private friends =
    [
        "ClaimGrind.Application",
        [
            "ClaimGrind.IntegrationTests"
            "ClaimGrind.ServerTests"
            "ClaimGrind.TestSupport"
            "ClaimGrind.Tests"
        ]
        "ClaimGrind.Domain", [ "ClaimGrind.Tests" ]
        "ClaimGrind.HostSecurity", [ "ClaimGrind.Tests" ]
        "claimgrind", [ "ClaimGrind.Tests" ]
        "claimgrind-server",
        [
            "ClaimGrind.IntegrationTests"
            "ClaimGrind.RelayFuzz"
            "ClaimGrind.ServerTests"
            "ClaimGrind.TestSupport"
            "ClaimGrind.Tests"
        ]
    ]
    |> Map.ofList

let private friendship () =
    let declared =
        products.Value
        |> Seq.choose (fun product ->
            match
                product.GetCustomAttributes<InternalsVisibleToAttribute>()
                |> Seq.map _.AssemblyName
                |> Seq.sort
                |> Seq.toList
            with
            | [] -> None
            | names -> Some(product.GetName().Name |> nonNull, names))
        |> Map.ofSeq

    Expect.equal declared friends "Each product opens its internals to exactly these assemblies"

[<Tests>]
let tests =
    testList
        "architecture"
        [
            testCase
                "pure projects reject ambient effects including timezone and resources"
                ambientEffects
            testCase "storage reaches no files, network, environment or console" storageEffects
            testCase
                "each forbidden part of the surroundings rejects its control"
                surroundingsRejected
            testCase "execution and the read model run no SQL" databaseAccess
            testCase "clients see the task registry rather than implementations" exposedTasks
            testCase "product internals are open to declared friends only" friendship
            testCase "evaluated product edges, packages and frameworks" projectEdges
            testCase "Json, Wire and RecordFormat avoid JsonSerializer" serializer
            testCase "closed wire and record vocabularies use the typed codec adapter" (fun () ->
                for name in [ "ClaimGrind.Wire"; "ClaimGrind.RecordFormat" ] do
                    check ArchitectureRule.ClosedVocabularyCodecs (Assembly.Load name)

                rejects ArchitectureRule.ClosedVocabularyCodecs typeof<DirectEnumeration>

                rejectsDeferred
                    ArchitectureRule.ClosedVocabularyCodecs
                    [ "EnumerationInClosure"; "EnumerationInTask" ])
        ]
