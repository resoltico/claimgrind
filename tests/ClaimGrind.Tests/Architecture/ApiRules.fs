module internal ClaimGrind.Tests.Architecture.ApiRules

open System.Text.RegularExpressions
open ArchUnitNET.Domain
open ArchUnitNET.Domain.Dependencies
open ArchUnitNET.Fluent
open ArchUnitNET.Fluent.Conditions
open type ArchUnitNET.Fluent.ArchRuleDefinition

/// Members that a rule forbids.
[<RequireQualifiedAccess; NoComparison>]
type Target =
    /// Every member declared by a type whose full name matches.
    | DeclaredBy of Regex
    | Member of Regex

let private matches target (candidate: IMember) =
    match target with
    | Target.DeclaredBy pattern -> pattern.IsMatch candidate.DeclaringType.FullName
    | Target.Member pattern -> pattern.IsMatch candidate.FullName

let private declaredBy pattern = Target.DeclaredBy(Regex pattern)
let private member' pattern = Target.Member(Regex pattern)

/// One part of the surrounding world, such as the clock, with the ways to reach it.
[<NoComparison>]
type Surroundings = { Name: string; Targets: Target list }

let private exactly (fullName: string) =
    declaredBy ("^" + Regex.Escape fullName + "$")

/// What code that computes from explicit inputs must be given rather than reach for.
let surroundings =
    [
        {
            Name = "clock"
            Targets =
                [
                    member' @"\bSystem\.DateTime::get_(Now|UtcNow|Today)\("
                    member' @"\bSystem\.DateTimeOffset::get_(Now|UtcNow)\("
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
                    member' @"\bSystem\.IO\.StreamReader::\.ctor\(System\.String"
                    member' @"\bSystem\.IO\.StreamWriter::\.ctor\(System\.String"
                ]
        }
        {
            Name = "randomness"
            Targets =
                [
                    exactly "System.Random"
                    exactly "System.Security.Cryptography.RandomNumberGenerator"
                    member' @"\bSystem\.Guid::NewGuid\("
                ]
        }
        {
            Name = "HTTP"
            Targets =
                [
                    // HttpMethod carries the method token in the endpoint registry.
                    declaredBy @"^System\.Net\.Http\.(?!HttpMethod$)"
                    exactly "System.Net.WebRequest"
                    exactly "System.Net.WebClient"
                ]
        }
        {
            Name = "sockets"
            Targets = [ declaredBy @"^System\.Net\.Sockets\." ]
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
                    member' @"\bSystem\.Globalization\.CultureInfo::get_CurrentCulture\("
                    member' @"\bSystem\.Globalization\.CultureInfo::get_CurrentUICulture\("
                    member' @"\bSystem\.Threading\.Thread::get_CurrentCulture\("
                    member' @"\bSystem\.Threading\.Thread::get_CurrentUICulture\("
                    member' @"\bSystem\.Globalization\.NumberFormatInfo::get_CurrentInfo\("
                    member' @"\bSystem\.Globalization\.DateTimeFormatInfo::get_CurrentInfo\("
                    member' @"\bSystem\.Globalization\.RegionInfo::get_CurrentRegion\("
                    member' @"\bSystem\.StringComparer::get_CurrentCulture\("
                    member' @"\bSystem\.StringComparer::get_CurrentCultureIgnoreCase\("
                ]
        }
        {
            Name = "embedded resources"
            Targets =
                [
                    member' @"\bSystem\.Reflection\.Assembly::GetManifestResource"
                    member' @"\bSystem\.Reflection\.RuntimeAssembly::GetManifestResource"
                    exactly "System.Resources.ResourceManager"
                    exactly "System.Resources.ResourceReader"
                    exactly "System.Resources.ResourceSet"
                ]
        }
        {
            Name = "time-ordered identifiers"
            Targets = [ member' @"\bSystem\.Guid::CreateVersion7\(" ]
        }
        {
            Name = "local time"
            Targets =
                [
                    member' @"\bSystem\.DateTime::ToLocalTime\("
                    member' @"\bSystem\.DateTimeOffset::ToLocalTime\("
                    member' @"\bSystem\.DateTimeOffset::get_LocalDateTime\("
                ]
        }
        {
            Name = "temporary paths"
            Targets =
                [
                    member' @"\bSystem\.IO\.Path::GetTempPath\("
                    member' @"\bSystem\.IO\.Path::GetTempFileName\("
                    member' @"\bSystem\.IO\.Path::GetRandomFileName\("
                ]
        }
        {
            Name = "key generation"
            Targets =
                [
                    // An algorithm object without a curve or size only receives an imported key.
                    member'
                        @"\bSystem\.Security\.Cryptography\.ECDsa::Create\(System\.Security\.Cryptography\.ECCurve\)"
                    member'
                        @"\bSystem\.Security\.Cryptography\.ECDiffieHellman::Create\(System\.Security\.Cryptography\.ECCurve\)"
                    member' @"\bSystem\.Security\.Cryptography\.RSA::Create\(System\.Int32\)"
                    member' @"\bSystem\.Security\.Cryptography\.\w+::GenerateKey\("
                ]
        }
        {
            Name = "console"
            Targets =
                [
                    exactly "System.Console"
                    member' @"\bMicrosoft\.FSharp\.Core\.Operators::Console(In|Out|Error)\("
                    member'
                        @"\bMicrosoft\.FSharp\.Core\.ExtraTopLevelOperators::PrintFormat(Line)?(ToError)?\("
                    member'
                        @"\bMicrosoft\.FSharp\.Core\.PrintfModule::PrintFormat(Line)?(ToError)?\("
                ]
        }
        {
            Name = "processes"
            Targets = [ exactly "System.Diagnostics.Process" ]
        }
        {
            Name = "delays"
            Targets =
                [
                    // Cancellation timeouts stay allowed: DigestDispatch bounds a relay attempt with them.
                    member' @"\bSystem\.Threading\.Tasks\.Task::Delay\("
                ]
        }
        {
            Name = "sleeping"
            Targets = [ member' @"\bSystem\.Threading\.Thread::Sleep\(" ]
        }
        {
            Name = "periodic timers"
            Targets = [ exactly "System.Threading.PeriodicTimer" ]
        }
        {
            Name = "application context"
            Targets = [ exactly "System.AppContext" ]
        }
        {
            Name = "application domain"
            Targets = [ exactly "System.AppDomain" ]
        }
        {
            Name = "operating system"
            Targets = [ exactly "System.OperatingSystem" ]
        }
        {
            Name = "activation"
            Targets = [ exactly "System.Activator" ]
        }
        {
            Name = "assembly loading"
            Targets = [ member' @"\bSystem\.Reflection\.Assembly::(Unsafe)?Load" ]
        }
    ]

/// Targets that no loaded member matches. Such a target forbids nothing, and its neighbours in the
/// same group would hide that.
let unmatched (architecture: Architecture) surroundings =
    let targets = surroundings |> List.collect _.Targets

    architecture.MethodMembers
    |> Seq.fold
        (fun remaining candidate ->
            remaining |> List.filter (fun target -> not (matches target candidate)))
        targets
    |> List.map string

[<RequireQualifiedAccess; NoComparison>]
type ArchitectureRule =
    | NotReach of Surroundings list
    | Serializer
    | ClosedVocabularyCodecs
    | TaskModules
    | DatabaseAccess

let private describe =
    function
    | ArchitectureRule.NotReach surroundings ->
        "may not reach " + (surroundings |> List.map _.Name |> String.concat ", ")
    | rule -> string rule

let nonEmptyTargets architecture name (provider: IObjectProvider<'T>) =
    if provider.GetObjects architecture |> Seq.isEmpty then
        invalidOp (name + ": no forbidden targets matched")

    provider

let rule (architecture: Architecture) name (subjects: IObjectProvider<IType>) =
    let clauses = Types().That().Are(subjects).Should()

    let targets label (provider: IObjectProvider<IType>) =
        nonEmptyTargets architecture label provider

    match name with
    | ArchitectureRule.NotReach surroundings ->
        let targets = surroundings |> List.collect _.Targets

        // Calls are compared by name: a call of a generic method names its instance, which the
        // library's own condition never finds among the declared members. Few names are distinct,
        // so each is judged once.
        let judged = System.Collections.Generic.Dictionary<string, bool>()

        let forbidden (call: MethodCallDependency) =
            let name = call.TargetMember.FullName

            match judged.TryGetValue name with
            | true, verdict -> verdict
            | _ ->
                let verdict =
                    targets |> List.exists (fun target -> matches target call.TargetMember)

                judged[name] <- verdict
                verdict

        let forbiddenCall (candidate: IType) =
            candidate.Dependencies
            |> Seq.tryPick (function
                | :? MethodCallDependency as call when forbidden call ->
                    Some call.TargetMember.FullName
                | _ -> None)

        clauses.FollowCustomCondition(
            System.Func<IType, ConditionResult>(fun candidate ->
                match forbiddenCall candidate with
                | Some call -> ConditionResult(candidate, false, "calls " + call)
                | None -> ConditionResult(candidate, true)),
            "receive its surroundings as values"
        )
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
                candidate.Dependencies
                |> Seq.forall (fun dependency ->
                    match dependency with
                    | :? IMemberMemberDependency as call ->
                        call.TargetMember.DeclaringType.FullName <> "ClaimGrind.Json.Codec"
                        || not (
                            call.TargetMember.FullName.Contains(
                                "::enumeration(",
                                System.StringComparison.Ordinal
                            )
                        )
                    | _ -> true)),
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
    | ArchitectureRule.DatabaseAccess ->
        // The session carries SQL text, which would need no driver type of its own.
        let driver =
            Types().That().HaveFullNameMatching(@"^Npgsql\.")
            |> targets "database driver types"

        let session =
            Types().That().HaveFullName("ClaimGrind.Application.Storage.DatabaseSession")
            |> targets "database session"

        clauses.NotDependOnAny(driver).AndShould().NotDependOnAny(session) :> IArchRule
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
        let details =
            policy.Evaluate architecture
            |> Seq.filter (fun result -> not result.Passed)
            |> Seq.map string
            |> String.concat "\n"

        invalidOp (project + " " + describe name + ": " + details)
