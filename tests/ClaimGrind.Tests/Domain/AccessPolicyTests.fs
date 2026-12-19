module ClaimGrind.Tests.AccessPolicyTests

open ClaimGrind.Domain.Aggregates
open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Tests.AccessPolicyInputs

let private matrix () =
    Expect.isTrue
        (Set.ofList Role.all = (expectedRoles |> List.map (fun (role, _, _) -> role) |> Set.ofList))
        "Exact role inventory"

    Expect.isTrue
        (Set.ofList Capability.all = Set.ofList allCapabilities)
        "Exact capability inventory"

    for role, token, capabilities in expectedRoles do
        Expect.equal (Role.token role) token "Independent role token"
        Expect.equal (Role.parse token) (Some role) "Role parser"

        for principal in [ human; service ] do
            for scope in [ Scope.Installation; Scope.Case caseId ] do
                let current = actor principal [ { Role = role; Scope = scope } ]

                for resource in [ Scope.Installation; Scope.Case caseId; Scope.Case otherCaseId ] do
                    for capability in allCapabilities do
                        let expected =
                            expectedPermission
                                {
                                    Role = role
                                    Capabilities = capabilities
                                }
                                principal
                                scope
                                resource
                                capability

                        Expect.equal
                            (Access.can
                                principal
                                (AccessView.ofActor (Some current))
                                capability
                                resource)
                            expected
                            "Independent role, principal and scope expectation"

    for token in [ "CASE_EDITOR"; "case_handler"; "" ] do
        Expect.isNone (Role.parse token) "Unsupported role names refuse"

let private invalidPrincipals () =
    for admit in [ PrincipalKey.human; PrincipalKey.service ] do
        for value in [ "!"; "exact subject"; String.replicate 255 "~" ] do
            Expect.isOk (admit "https://issuer.example/" value) "Printable ASCII sign-in ID"

        for value in
            [
                String([| char 0xD800 |])
                "a\u0000b"
                "a﷐b"
                "a￿b"
                "a\tb"
                " leading"
                "trailing "
                ""
                "résumé"
                String.replicate 256 "x"
            ] do
            Expect.isError (admit "https://issuer.example/" value) "Invalid sign-in ID"

let private invalidActors () =
    Expect.isNone
        (ActorId.create Guid.Empty)
        "Empty actor identities are rejected before authorization"

    Expect.isNone (CaseId.create Guid.Empty) "Empty case scopes are rejected before authorization"

    let current =
        actor
            human
            [
                {
                    Role = Role.CaseHandler
                    Scope = Scope.Installation
                }
            ]

    for invalid in
        [
            { current with Grants = [] }
            { current with
                Actor = { current.Actor with Enabled = false }
            }
            { current with
                Actor =
                    { current.Actor with
                        Principal = service
                    }
            }
        ] do
        Expect.isFalse
            (Access.can
                human
                (AccessView.ofActor (Some invalid))
                Capability.ReadCase
                (Scope.Case caseId))
            "Invalid actor grants no rights"

    Expect.isFalse
        (Access.can human AccessView.empty Capability.ReadCase (Scope.Case caseId))
        "Absent actor grants no rights"

    let scoped =
        actor
            human
            [
                {
                    Role = Role.Auditor
                    Scope = Scope.Case caseId
                }
            ]

    Expect.isFalse
        (Access.can
            human
            (AccessView.ofActor (Some scoped))
            Capability.ReadAccess
            Scope.Installation)
        "Case-scoped audit does not enumerate the installation"

    invalidPrincipals ()

let private humanOnlyCapabilities () =
    Expect.equal
        (Role.all |> List.filter Access.humanOnlyRole)
        [ Role.Owner; Role.DataSteward ]
        "Role principal restrictions are independent of optional human-only capabilities"

    Expect.isTrue
        (Access.humanOnlyCapability Capability.ManageCaseWork)
        "The capability is human-only"

    Expect.isFalse (Access.humanOnlyRole Role.CaseHandler) "Services retain CASE_HANDLER admission"

    let grant =
        {
            Role = Role.CaseHandler
            Scope = Scope.Installation
        }

    Expect.equal
        (Access.restrictedGrantCapabilities PrincipalKind.Service grant)
        [ Capability.ManageCaseWork ]
        "Review and receipt describe exactly the service restriction"

    Expect.isEmpty
        (Access.restrictedGrantCapabilities PrincipalKind.Human grant)
        "The same grant has no human capability restriction"

    let current =
        actor
            service
            [
                {
                    Role = Role.CaseHandler
                    Scope = Scope.Installation
                }
            ]

    let view = AccessView.ofActor (Some current)
    Expect.isTrue (Access.validActor service view) "Positive service handler control"

    Expect.isTrue
        (Access.can service view Capability.Decide Scope.Installation)
        "Retained service capability"

    Expect.isFalse
        (Access.can service view Capability.ManageCaseWork Scope.Installation)
        "New capability is withheld"

    let forbidden =
        { current with
            Grants =
                {
                    Role = Role.DataSteward
                    Scope = Scope.Installation
                }
                :: current.Grants
        }

    Expect.isFalse
        (Access.validActor service (AccessView.ofActor (Some forbidden)))
        "A real human-only role remains an invalid service grant"

[<Tests>]
let tests =
    testList
        "independent actor authorization policy"
        [
            testCase
                "authorized case visibility uses installation rights or the specific case"
                (fun () ->
                    let installation =
                        actor
                            human
                            [
                                {
                                    Role = Role.CaseReader
                                    Scope = Scope.Installation
                                }
                            ]
                        |> Some
                        |> AccessView.ofActor

                    let scoped =
                        actor
                            human
                            [
                                {
                                    Role = Role.CaseReader
                                    Scope = Scope.Case caseId
                                }
                            ]
                        |> Some
                        |> AccessView.ofActor

                    Expect.isTrue
                        (Access.can human installation Capability.ReadCase (Scope.Case caseId))
                        "Installation grant authorizes the case"

                    Expect.isTrue
                        (Access.can human scoped Capability.ReadCase (Scope.Case caseId))
                        "Scoped grant authorizes the case"

                    Expect.equal
                        (Access.caseVisibility human installation caseId)
                        (Some CaseVisibility.Every)
                        "Installation read covers every case"

                    Expect.equal
                        (Access.caseVisibility human scoped caseId)
                        (Some CaseVisibility.Scoped)
                        "A case-specific read remains scoped"

                    Expect.isNone
                        (Access.caseVisibility human scoped otherCaseId)
                        "A view does not authorize a case it did not load"

                    Expect.isNone
                        (Access.caseVisibility human (AccessView.ofActor None) caseId)
                        "A view without a person authorizes no case")
            testCase
                "all role, capability, principal and scope combinations match independent expectations"
                matrix
            testCase "invalid actors and installation access boundaries default deny" invalidActors
            testCase
                "human-only capabilities do not invalidate admitted service roles"
                humanOnlyCapabilities
            testCase "case task declarations retain independently specified capabilities" (fun () ->
                for token, capability in
                    [
                        "case.open", Capability.Register
                        "case.amendRegistration", Capability.Register
                        "case.decide", Capability.Decide
                        "case.withdrawDecision", Capability.Decide
                        "case.recordPayment", Capability.RecordPayment
                        "case.removePayment", Capability.RecordPayment
                        "case.close", Capability.Close
                        "case.reopen", Capability.Close
                        "case.void", Capability.Steward
                        "case.reinstate", Capability.Steward
                        "case.erase", Capability.Steward
                    ] do
                    let declaration =
                        ClaimGrind.Domain.Tasks.Registry.findDeclaration (TaskId.ofLiteral token)
                        |> Option.get

                    Expect.equal
                        declaration.Capabilities
                        [ capability ]
                        "Literal capability contract")
            testCase
                "readable denied tasks disclose capability while unreadable or missing targets remain unavailable"
                (fun () ->
                    let state = ClaimGrind.Tests.TaskBuilders.family ()

                    let readable =
                        actor
                            human
                            [
                                {
                                    Role = Role.CaseReader
                                    Scope = Scope.Installation
                                }
                            ]
                        |> Some
                        |> AccessView.ofActor

                    let original = ClaimGrind.Tests.TaskBuilders.context 3

                    let context =
                        { original with
                            Decision =
                                { original.Decision with
                                    Principal = human
                                }
                            Stamp =
                                { original.Stamp with
                                    Authority = Authority.Actor readable.Actor.Value.ActorId
                                }
                        }

                    let environment access =
                        { ClaimGrind.Tests.TaskBuilders.environment with
                            RequesterPrincipal = human
                            Requester = access
                        }

                    let decide access state =
                        ClaimGrind.Domain.Tasks.Case.Void.decide
                            context
                            (environment access)
                            state
                            (ClaimGrind.Tests.TaskBuilders.caseBinding (
                                ClaimGrind.Tests.TaskBuilders.family ()
                            ))
                            (ClaimGrind.Tests.TaskBuilders.inputs
                                [
                                    ClaimGrind.Tests.TaskBuilders.text
                                        InputTarget.Reason
                                        "Recorded in error"
                                ])

                    Expect.equal
                        (decide readable (Some(DecisionFacts.fromReplay state)))
                        (Error(
                            Rejection.Refused(
                                Refusal.Access(AccessRefusal.NotAuthorized Capability.Steward)
                            )
                        ))
                        "Readable denial"

                    let disabled =
                        { readable with
                            Actor =
                                readable.Actor
                                |> Option.map (fun actor -> { actor with Enabled = false })
                        }

                    for access, target in
                        [
                            AccessView.empty, Some state
                            { readable with Installation = [] }, Some state
                            disabled, Some state
                            readable, None
                        ] do
                        Expect.equal
                            (decide
                                access
                                (target
                                 |> Option.map
                                     ClaimGrind.Domain.Aggregates.DecisionFacts.fromReplay))
                            (Error(
                                Rejection.Refused(Refusal.Access AccessRefusal.ResourceUnavailable)
                            ))
                            "No existence or permission leak")
        ]

[<Tests>]
let workPolicy =
    testCase
        "work offers and admission share current access without disclosing unreadable cases"
        (fun () ->
            let snapshot =
                ClaimGrind.Tests.TaskBuilders.family ()
                |> ClaimGrind.Domain.Aggregates.CaseFamily.snapshot
                |> Option.get

            let handler =
                actor
                    human
                    [
                        {
                            Role = Role.CaseHandler
                            Scope = Scope.Installation
                        }
                    ]
                |> fun value -> AccessView.ofActor (Some value)

            let reader =
                actor
                    human
                    [
                        {
                            Role = Role.CaseReader
                            Scope = Scope.Installation
                        }
                    ]
                |> fun value -> AccessView.ofActor (Some value)

            let disabled =
                { handler with
                    Actor =
                        handler.Actor |> Option.map (fun value -> { value with Enabled = false })
                }

            Expect.equal
                (CaseWorkPolicy.authorize human reader snapshot.CaseId)
                (Error(Refusal.Access(AccessRefusal.NotAuthorized Capability.ManageCaseWork)))
                "Readable case names the missing capability"

            for access in [ AccessView.empty; disabled ] do
                Expect.equal
                    (CaseWorkPolicy.authorize human access snapshot.CaseId)
                    (Error(Refusal.Access AccessRefusal.ResourceUnavailable))
                    "Unreadable or disabled state is not disclosed"

                Expect.isFalse
                    (CaseWorkPolicy.canAssign human access false snapshot)
                    "No assignment offer"

            Expect.isTrue
                (CaseWorkPolicy.canAssign human handler false snapshot)
                "Open active case"

            Expect.isFalse (CaseWorkPolicy.canAssign human handler true snapshot) "Maintenance"

            Expect.isTrue
                (Access.eligibleAssignee human handler snapshot.CaseId)
                "Enabled human handler is eligible"

            for access in [ reader; disabled; AccessView.empty ] do
                Expect.isFalse
                    (Access.eligibleAssignee human access snapshot.CaseId)
                    "Read access alone, disabled and absent access cannot receive work"

            Expect.isFalse
                (Access.eligibleAssignee service handler snapshot.CaseId)
                "A service cannot receive responsibility"


            let closed =
                { snapshot with
                    State =
                        snapshot.State
                        |> CaseState.map (fun fields ->
                            { fields with
                                Handling =
                                    Handling.Closed
                                        {
                                            Outcome = ClosureOutcome.Settled
                                            Note = None
                                        }
                            })
                }

            Expect.isTrue
                (CaseWorkPolicy.canEdit human handler false closed)
                "Closed case permits summary edits"

            Expect.isFalse
                (CaseWorkPolicy.canAssign human handler false closed)
                "Closed case forbids assignment"

            let erased =
                { snapshot with
                    State = CaseState.Erased
                }

            Expect.isFalse
                (CaseWorkPolicy.canEdit human handler false erased)
                "Erased case forbids edits")

[<Tests>]
let accessExplanation =
    testCase "scoped overlapping and dormant authorization sources stay explicit" (fun () ->
        let other = human
        let caseId = caseId

        let target =
            actor
                other
                [
                    {
                        Role = Role.CaseRegistrar
                        Scope = Scope.Installation
                    }
                    {
                        Role = Role.CaseReader
                        Scope = Scope.Case caseId
                    }
                ]
            |> Some
            |> AccessView.ofActor

        let explained = Access.explain other target (Scope.Case caseId)

        let expected =
            [
                {
                    Capability = Capability.ReadCase
                    DirectRoles = [ Role.CaseReader ]
                    InstallationRoles = [ Role.CaseRegistrar ]
                    Effective = true
                }
                {
                    Capability = Capability.ReadHistory
                    DirectRoles = [ Role.CaseReader ]
                    InstallationRoles = [ Role.CaseRegistrar ]
                    Effective = true
                }
                {
                    Capability = Capability.Register
                    DirectRoles = []
                    InstallationRoles = [ Role.CaseRegistrar ]
                    Effective = true
                }
            ]

        Expect.equal explained expected "Scoped and inherited overlapping sources are explicit"

        let disabled =
            { target with
                Actor = target.Actor |> Option.map (fun actor -> { actor with Enabled = false })
            }

        Expect.equal
            (Access.explain other disabled (Scope.Case caseId))
            (expected |> List.map (fun value -> { value with Effective = false }))
            "Disabled actors retain dormant sources without effective rights"

        let noScoped = { target with Cases = Map.empty }

        Expect.equal
            (Access.explain other noScoped (Scope.Case caseId))
            (expected |> List.map (fun value -> { value with DirectRoles = [] }))
            "Removing one overlapping grant does not claim inherited access disappeared"

    )

[<Tests>]
let assigneePlan =
    testCase "assignee plan requires enabled human and all case capabilities" (fun () ->
        for principal in [ human; service ] do
            for role in Role.all do
                for scope in [ Scope.Installation; Scope.Case caseId; Scope.Case otherCaseId ] do
                    for enabled in [ false; true ] do
                        let current = actor principal [ { Role = role; Scope = scope } ]

                        let current =
                            { current with
                                Actor = { current.Actor with Enabled = enabled }
                            }

                        let expected =
                            principal = human
                            && enabled
                            && role = Role.CaseHandler
                            && scope <> Scope.Case otherCaseId

                        Expect.equal
                            (Access.eligibleAssignee
                                principal
                                (AccessView.ofActor (Some current))
                                caseId)
                            expected
                            "Literal role/scope/identity eligibility witness"

        let view = AccessView.ofActor (Some(actor human []))

        Expect.isTrue
            (Access.matchesAssignee (AssigneeSelection.EnabledHumanWithAll []) human view caseId)
            "Empty capability conjunction still requires an enabled human"

        Expect.isFalse
            (Access.matchesAssignee
                (AssigneeSelection.EnabledHumanWithAll [ Capability.ReadAccess ])
                human
                (AccessView.ofActor (
                    Some(
                        actor
                            human
                            [
                                {
                                    Role = Role.Owner
                                    Scope = Scope.Installation
                                }
                            ]
                    )
                ))
                caseId)
            "Installation-only capability never applies to a case"

        Expect.isFalse
            (Access.matchesAssignee
                (AssigneeSelection.EnabledHumanWithAll [])
                human
                AccessView.empty
                caseId)
            "Empty capability requirements cannot enable an absent actor")
