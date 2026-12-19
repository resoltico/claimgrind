namespace ClaimGrind.Domain

/// Potential sources remain visible for disabled actors; Effective reflects current actor validity.
type CapabilityAccess =
    {
        Capability: Capability
        DirectRoles: Role list
        InstallationRoles: Role list
        Effective: bool
    }

/// A case assignee is an enabled human with every declared case capability.
[<RequireQualifiedAccess>]
type AssigneeSelection = EnabledHumanWithAll of Capability list

[<RequireQualifiedAccess>]
type ReviewedAccessScope =
    | Installation
    | SelectedCase of CaseId
    | OtherCaseAssignments

type ReviewedCapability =
    {
        Scope: ReviewedAccessScope
        Capability: Capability
        Before: bool
        After: bool
    }

module Access =
    // Roles, principal restrictions and scoped capabilities have one domain owner.
    type private RoleDeclaration =
        {
            Capabilities: Capability list
            HumanOnly: bool
        }

    let private declaration =
        function
        | Role.Owner ->
            {
                Capabilities = [ Capability.ManageAccess; Capability.ReadAccess ]
                HumanOnly = true
            }
        | Role.CaseReader ->
            {
                Capabilities = [ Capability.ReadCase; Capability.ReadHistory ]
                HumanOnly = false
            }
        | Role.CaseRegistrar ->
            {
                Capabilities = [ Capability.ReadCase; Capability.ReadHistory; Capability.Register ]
                HumanOnly = false
            }
        | Role.CaseHandler ->
            {
                Capabilities =
                    [
                        Capability.ReadCase
                        Capability.ReadHistory
                        Capability.ReadHistoryFull
                        Capability.Register
                        Capability.Decide
                        Capability.Close
                        Capability.ManageCaseWork
                    ]
                HumanOnly = false
            }
        | Role.PaymentRecorder ->
            {
                Capabilities =
                    [ Capability.ReadCase; Capability.ReadHistory; Capability.RecordPayment ]
                HumanOnly = false
            }
        | Role.DataSteward ->
            {
                Capabilities = [ Capability.ReadCase; Capability.ReadHistory; Capability.Steward ]
                HumanOnly = true
            }
        | Role.Auditor ->
            {
                Capabilities =
                    [
                        Capability.ReadCase
                        Capability.ReadHistory
                        Capability.ReadHistoryFull
                        Capability.ReadAccess
                        Capability.ReadDisclosureTrail
                    ]
                HumanOnly = false
            }

    let policy role = (declaration role).Capabilities

    let roles = Role.all

    let rolesFor capability =
        roles |> List.filter (fun role -> List.contains capability (policy role))

    /// Scope meaning belongs to capability policy, independently of principal-kind admission.
    let capabilityScopes =
        function
        | Capability.ManageAccess
        | Capability.ReadAccess
        | Capability.ReadDisclosureTrail -> [ ScopeKind.Installation ]
        | Capability.ReadCase
        | Capability.ReadHistory
        | Capability.ReadHistoryFull
        | Capability.Register
        | Capability.Decide
        | Capability.RecordPayment
        | Capability.Close
        | Capability.ManageCaseWork
        | Capability.Steward -> ScopeKind.all

    let roleScopes role =
        ScopeKind.all
        |> List.filter (fun scope ->
            policy role
            |> List.exists (fun capability -> List.contains scope (capabilityScopes capability)))

    /// Capability restrictions apply when exercising a right, not to every capability of its role.
    let humanOnlyCapability =
        function
        | Capability.Steward
        | Capability.ManageCaseWork
        | Capability.ManageAccess -> true
        | Capability.ReadCase
        | Capability.ReadHistory
        | Capability.ReadHistoryFull
        | Capability.Register
        | Capability.Decide
        | Capability.RecordPayment
        | Capability.Close
        | Capability.ReadAccess
        | Capability.ReadDisclosureTrail -> false

    let humanOnlyRole role = (declaration role).HumanOnly

    let invalidRoles principal =
        if PrincipalKey.isHuman principal then
            []
        else
            roles |> List.filter humanOnlyRole

    let restrictedGrantCapabilities kind (grant: ActorGrant) =
        if kind = PrincipalKind.Human then
            []
        else
            let scope =
                match grant.Scope with
                | Scope.Installation -> ScopeKind.Installation
                | Scope.Case _ -> ScopeKind.Case

            policy grant.Role
            |> List.filter (fun capability ->
                humanOnlyCapability capability
                && List.contains scope (capabilityScopes capability))

    let readRoles principal =
        rolesFor Capability.ReadCase
        |> List.filter (fun role -> PrincipalKey.isHuman principal || not (humanOnlyRole role))

    let grantRefusal principal (grant: ActorGrant) =
        let kind =
            match grant.Scope with
            | Scope.Installation -> ScopeKind.Installation
            | Scope.Case _ -> ScopeKind.Case

        if humanOnlyRole grant.Role && not (PrincipalKey.isHuman principal) then
            Some(PeopleRefusal.HumanPrincipalRequired grant)
        elif not (List.contains kind (roleScopes grant.Role)) then
            Some PeopleRefusal.RoleScopeNotApplicable
        else
            None

    let validActor principal (view: AccessView) =
        let loaded =
            view.Installation @ (view.Cases |> Map.values |> Seq.collect id |> Seq.toList)

        view.Actor
        |> Option.exists (fun actor ->
            actor.Enabled
            && actor.Principal = principal
            && (PrincipalKey.isHuman principal || loaded |> List.forall (humanOnlyRole >> not)))

    let can principal (view: AccessView) capability resource =
        let scoped =
            match resource with
            | Scope.Installation -> Some view.Installation
            | Scope.Case id when List.contains ScopeKind.Case (capabilityScopes capability) ->
                Some(view.Installation @ (view.Cases |> Map.tryFind id |> Option.defaultValue []))
            | _ -> None

        validActor principal view
        && (not (humanOnlyCapability capability) || PrincipalKey.isHuman principal)
        && (scoped
            |> Option.exists (List.exists (fun role -> List.contains capability (policy role))))

    let requireCaseCapability principal view caseId capability =
        let scope = Scope.Case caseId

        if not (can principal view Capability.ReadCase scope) then
            Error(Refusal.Access AccessRefusal.ResourceUnavailable)
        elif humanOnlyCapability capability && not (PrincipalKey.isHuman principal) then
            Error(Refusal.Access(AccessRefusal.HumanAccountRequired capability))
        elif can principal view capability scope then
            Ok()
        else
            Error(Refusal.Access(AccessRefusal.NotAuthorized capability))

    /// Report policy consequences without including identities of other assigned cases.
    let review before after (asserted: ActorGrant list) =
        let previous = AccessView.ofActor before
        let proposed = AccessView.ofActor after
        let enabled view = view.Actor |> Option.exists _.Enabled

        let permits view capability scope =
            view.Actor
            |> Option.exists (fun actor -> can actor.Principal view capability scope)

        let selected =
            asserted
            |> List.choose (fun grant ->
                match grant.Scope with
                | Scope.Case id -> Some id
                | Scope.Installation -> None)
            |> Set.ofList

        let capabilities =
            if enabled previous <> enabled proposed then
                Capability.all
            else
                asserted |> List.collect (_.Role >> policy) |> List.distinct

        let other (view: AccessView) capability =
            let scoped = { view with Installation = [] }

            scoped.Cases
            |> Map.exists (fun id _ ->
                not (Set.contains id selected) && permits scoped capability (Scope.Case id))

        let compare scope permits =
            capabilities
            |> List.choose (fun capability ->
                let earlier = permits previous capability
                let later = permits proposed capability

                if earlier || later then
                    Some
                        {
                            Scope = scope
                            Capability = capability
                            Before = earlier
                            After = later
                        }
                else
                    None)

        compare ReviewedAccessScope.Installation (fun view capability ->
            permits view capability Scope.Installation)
        @ (selected
           |> Set.toList
           |> List.collect (fun id ->
               compare (ReviewedAccessScope.SelectedCase id) (fun view capability ->
                   permits view capability (Scope.Case id))))
        @ compare ReviewedAccessScope.OtherCaseAssignments other

    let assigneeSelection =
        AssigneeSelection.EnabledHumanWithAll [ Capability.ReadCase; Capability.ManageCaseWork ]

    let matchesAssignee selection principal view caseId =
        match selection with
        | AssigneeSelection.EnabledHumanWithAll capabilities ->
            PrincipalKey.isHuman principal
            && validActor principal view
            && capabilities
               |> List.forall (fun capability -> can principal view capability (Scope.Case caseId))

    let eligibleAssignee principal view caseId =
        matchesAssignee assigneeSelection principal view caseId

    let isEnabledHumanOwner (actor: ActorAccess) =
        actor.Enabled
        && PrincipalKey.isHuman actor.Principal
        && List.contains
            {
                ActorGrant.Role = Role.Owner
                Scope = Scope.Installation
            }
            actor.Grants

    /// Explain only the supplied resource snapshot; this does not predict business-act eligibility.
    let explain principal (view: AccessView) resource =
        let kind, direct, inherited =
            match resource with
            | Scope.Installation -> ScopeKind.Installation, view.Installation, []
            | Scope.Case id ->
                ScopeKind.Case,
                (view.Cases |> Map.tryFind id |> Option.defaultValue []),
                view.Installation

        Capability.all
        |> List.choose (fun capability ->
            let sources roles =
                roles
                |> List.filter (fun role -> List.contains capability (policy role))
                |> List.distinct

            let directRoles = sources direct
            let installationRoles = sources inherited

            if
                not (List.contains kind (capabilityScopes capability))
                || (directRoles.IsEmpty && installationRoles.IsEmpty)
            then
                None
            else
                Some
                    {
                        Capability = capability
                        DirectRoles = directRoles
                        InstallationRoles = installationRoles
                        Effective = can principal view capability resource
                    })

    let correctionCapability =
        function
        | RecordGroup.Registration -> Capability.Register
        | RecordGroup.Decision -> Capability.Decide
        | RecordGroup.Payment -> Capability.RecordPayment

    let correctionGroups =
        [ RecordGroup.Registration; RecordGroup.Decision ]
        |> List.map (fun group -> group, correctionCapability group)

    let visibility principal (installation: InstallationAccessView) =
        let view = installation.View

        if not (validActor principal view) then
            None
        elif can principal view Capability.ReadCase Scope.Installation then
            Some CaseVisibility.Every
        elif installation.HasScopedCases then
            Some CaseVisibility.Scoped
        else
            None

    /// The visibility under which one case loaded into this view is read, or None when the view
    /// does not authorize reading it.
    let caseVisibility principal (view: AccessView) caseId =
        if can principal view Capability.ReadCase Scope.Installation then
            Some CaseVisibility.Every
        elif can principal view Capability.ReadCase (Scope.Case caseId) then
            Some CaseVisibility.Scoped
        else
            None
