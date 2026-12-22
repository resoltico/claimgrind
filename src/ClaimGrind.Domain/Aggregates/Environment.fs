namespace ClaimGrind.Domain.Aggregates

open ClaimGrind.Domain

[<NoEquality; NoComparison>]
type FamilyEnvironment =
    {
        Requester: AccessView
        RequesterPrincipal: PrincipalKey
        Maintenance: bool
        AssigneeEligible: ActorId -> bool
        ReferenceOwner: CaseReference -> CaseId option
        RelatedCase: ValidatedCaseSelector -> (CaseId * Lifecycle) option
    }

type PersonEnvironment =
    {
        Requester: AccessView
        RequesterPrincipal: PrincipalKey
        Maintenance: bool
        TargetCases: Map<GrantTarget, CaseId>
        EnabledHumanOwners: int
        /// Whether accepted history registers anyone at all.
        AnyoneRegistered: bool
        TargetPrincipal: PrincipalKey option
        PrincipalOwner: ActorId option
    }
