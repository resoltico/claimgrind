module internal ClaimGrind.Tests.Architecture.ApiRules

open System.Reflection
open ArchUnitNET.Domain
open ArchUnitNET.Fluent
open type ArchUnitNET.Fluent.ArchRuleDefinition

/// Members that a rule forbids. Each target is looked up alone, so one that matches nothing fails
/// instead of hiding behind its neighbours.
[<RequireQualifiedAccess>]
type Target =
    /// Every member declared by a type whose full name matches.
    | DeclaredBy of pattern: string
    | Member of pattern: string

/// One part of the surrounding world, such as the clock, with the ways to reach it.
type Surroundings = { Name: string; Targets: Target list }

let private exactly (fullName: string) =
    Target.DeclaredBy("^" + System.Text.RegularExpressions.Regex.Escape fullName + "$")

/// What code that computes from explicit inputs must be given rather than reach for.
let surroundings =
    [
        {
            Name = "clock"
            Targets =
                [
                    Target.Member @"\bSystem\.DateTime::get_(Now|UtcNow|Today)\("
                    Target.Member @"\bSystem\.DateTimeOffset::get_(Now|UtcNow)\("
                    exactly "System.TimeProvider"
                    exactly "System.Diagnostics.Stopwatch"
                ]
        }
        {
            Name = "environment"
            Targets = [ exactly "System.Environment" ]
        }
        {
            Name = "filesystem"
            Targets =
                [
                    exactly "System.IO.File"
                    exactly "System.IO.Directory"
                    exactly "System.IO.FileStream"
                    exactly "System.IO.FileInfo"
                    exactly "System.IO.DirectoryInfo"
                    Target.Member @"\bSystem\.IO\.StreamReader::\.ctor\(System\.String"
                    Target.Member @"\bSystem\.IO\.StreamWriter::\.ctor\(System\.String"
                ]
        }
        {
            Name = "randomness"
            Targets =
                [
                    exactly "System.Random"
                    exactly "System.Security.Cryptography.RandomNumberGenerator"
                    Target.Member @"\bSystem\.Guid::NewGuid\("
                ]
        }
        {
            Name = "HTTP"
            Targets =
                [
                    // HttpMethod carries the method token in the endpoint registry.
                    Target.DeclaredBy @"^System\.Net\.Http\.(?!HttpMethod$)"
                    exactly "System.Net.WebRequest"
                    exactly "System.Net.WebClient"
                ]
        }
        {
            Name = "sockets"
            Targets = [ Target.DeclaredBy @"^System\.Net\.Sockets\." ]
        }
        {
            Name = "name resolution"
            Targets = [ exactly "System.Net.Dns" ]
        }
        {
            Name = "time zones"
            Targets = [ exactly "System.TimeZoneInfo" ]
        }
        {
            Name = "current culture"
            Targets =
                [
                    Target.Member @"\bSystem\.Globalization\.CultureInfo::get_CurrentCulture\("
                    Target.Member @"\bSystem\.Globalization\.CultureInfo::get_CurrentUICulture\("
                ]
        }
        {
            Name = "embedded resources"
            Targets =
                [
                    Target.Member @"\bSystem\.Reflection\.Assembly::GetManifestResource"
                    Target.Member @"\bSystem\.Reflection\.RuntimeAssembly::GetManifestResource"
                    exactly "System.Resources.ResourceManager"
                    exactly "System.Resources.ResourceReader"
                    exactly "System.Resources.ResourceSet"
                ]
        }
    ]

let private members architecture target =
    let provider =
        match target with
        | Target.DeclaredBy pattern ->
            MethodMembers().That().AreDeclaredIn(Types().That().HaveFullNameMatching pattern)
        | Target.Member pattern -> MethodMembers().That().HaveFullNameMatching pattern

    let found = provider.GetObjects architecture |> Seq.toArray

    if found.Length = 0 then
        invalidOp $"{target}: no loaded member matches"

    found

[<RequireQualifiedAccess>]
type ArchitectureRule =
    | NotReach of Surroundings list
    | Serializer
    | ClosedVocabularyCodecs
    | TaskModules

let private describe =
    function
    | ArchitectureRule.NotReach surroundings ->
        "may not reach " + (surroundings |> List.map _.Name |> String.concat ", ")
    | rule -> string rule

let nonEmptyTargets architecture name (provider: IObjectProvider<'T>) =
    if provider.GetObjects architecture |> Seq.isEmpty then
        invalidOp (name + ": no forbidden targets matched")

    provider

let rule architecture name (subjects: IObjectProvider<IType>) =
    let clauses = Types().That().Are(subjects).Should()

    let targets label (provider: IObjectProvider<IType>) =
        nonEmptyTargets architecture label provider

    match name with
    | ArchitectureRule.NotReach surroundings ->
        surroundings
        |> Seq.collect _.Targets
        |> Seq.collect (members architecture)
        |> clauses.NotCallAny
        :> IArchRule
    | ArchitectureRule.ClosedVocabularyCodecs ->
        let enumeration =
            MethodMembers()
                .That()
                .HaveFullNameMatching(@"::enumeration\(")
                .And()
                .AreDeclaredIn(Types().That().HaveFullName("ClaimGrind.Json.Codec"))
            |> nonEmptyTargets architecture "codec enumeration"

        enumeration |> ignore

        clauses.FollowCustomCondition(
            System.Func<IType, bool>(fun candidate ->
                candidate.FullName = "ClaimGrind.Wire.VocabularyCodec"
                || (candidate.Dependencies
                    |> Seq.forall (fun dependency ->
                        match dependency with
                        | :? ArchUnitNET.Domain.Dependencies.IMemberMemberDependency as call ->
                            call.TargetMember.DeclaringType.FullName <> "ClaimGrind.Json.Codec"
                            || not (
                                call.TargetMember.FullName.Contains(
                                    "::enumeration(",
                                    System.StringComparison.Ordinal
                                )
                            )
                        | _ -> true))),
            "construct closed enums through VocabularyCodec",
            "Only VocabularyCodec may call the generic enumeration constructor"
        )
        :> IArchRule
    | ArchitectureRule.TaskModules ->
        clauses.NotDependOnAny(
            Types()
                .That()
                .HaveFullNameMatching(
                    @"^ClaimGrind\.Domain\.Tasks\.(?!(?:Registry|Task|TaskModule)(?:$|\+))"
                )
            |> targets "task implementation modules"
        )
        :> IArchRule
    | ArchitectureRule.Serializer ->
        clauses.NotDependOnAny(
            Types().That().HaveFullName("System.Text.Json.JsonSerializer")
            |> targets "JsonSerializer"
        )
        :> IArchRule
// Product subjects must be assembly-scoped: F# task/async/closure bodies live under
// <StartupCode$...>, outside the declaring module's type and namespace.
let subjects (assembly: System.Reflection.Assembly) =
    Types().That().ResideInAssembly assembly

let check architecture name project selected =
    let policy = rule architecture name selected

    if not (policy.HasNoViolations architecture) then
        let details = policy.Evaluate architecture |> Seq.map string |> String.concat "\n"
        invalidOp (project + " " + describe name + ": " + details)
