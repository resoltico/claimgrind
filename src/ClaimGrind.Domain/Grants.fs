namespace ClaimGrind.Domain

[<RequireQualifiedAccess>]
type AuthoredGrantScope =
    | Installation
    | Case of CaseSelector

/// Unvalidated subject facts; Application admits the canonical principal key.
type PrincipalInput =
    {
        Kind: PrincipalKind
        Issuer: string
        Subject: string
    }

[<RequireQualifiedAccess>]
type GrantTarget =
    | Installation
    | Case of ValidatedCaseSelector

module GrantTarget =
    let caseId id =
        GrantTarget.Case(ValidatedCaseSelector.Id id)

    let selector =
        function
        | GrantTarget.Case selector -> Some selector
        | GrantTarget.Installation -> None

type Grant<'scope> = { Role: Role; Scope: 'scope }

type GrantInput = Grant<GrantTarget>

[<RequireQualifiedAccess>]
type ScopeKind =
    | Installation
    | Case

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ScopeKind =
    let vocabulary =
        Vocabulary.ofUnion<ScopeKind> "scope" TokenCasing.ScreamingSnake None

    let all = Vocabulary.all vocabulary
    let token = Vocabulary.token vocabulary

[<RequireQualifiedAccess>]
type Scope =
    | Installation
    | Case of CaseId

type ActorGrant = Grant<Scope>

module PeopleAdmission =
    [<Literal>]
    let MinimumGrants = 1

    [<Literal>]
    let MaximumGrants = 48
