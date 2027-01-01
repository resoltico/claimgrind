module ClaimGrind.Tests.RequesterControlDocumentTests

open System
open System.Text
open System.Text.Json.Nodes
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Application.Contracts
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.Json
open ClaimGrind.TestSupport

let private actor =
    {
        ActorContext.Issuer = "https://issuer.example/"
        Roles = []
        Self = ResponseExamples.caseRead.RecordedBy
        Maintenance = RegisterMaintenance.initial
        InstallationId = Guid.Parse "90000000-0000-4000-8000-000000000001"
        ActorId = ResponseExamples.caseRead.RecordedBy.ActorId
        Runtime =
            {
                ProductVersion = "synthetic"
                Basis = DomainInputs.workBasis
            }
        Capability = [ Capability.ReadAccess ]
        View = [ View.People; View.Operations ]
        Offers = []
        HasScopedCases = false
        AuthorityVersion = 1L
    }

let private document actor =
    ContextScreen.document
        {
            Requester = RequesterState.Active actor
            TerminationScope = None
            SignInRetryAt = None
        }

[<Tests>]
let tests =
    testList
        "requester human controls"
        [
            testCase "each refused read of the register names the role it needs" (fun () ->
                let refused person =
                    match (document person).Subject with
                    | DocumentSubject.Requester identity ->
                        identity.ViewRefusals
                        |> Option.defaultValue []
                        |> List.map (fun (task, advice) ->
                            QueryTaskId.key task, advice.Message.Arguments["required"])
                        |> Map.ofList
                    | other -> failtestf "Expected the requester: %A" other

                let without =
                    refused
                        { actor with
                            Capability = []
                            View = [ View.Operations ]
                        }

                Expect.equal
                    (without.Keys |> Set.ofSeq)
                    (set
                        [
                            "case.list"
                            "case.summary"
                            "reminder.list"
                            "work.views"
                            "people.list"
                            "people.grants"
                            "people.history"
                            "people.requests"
                            "disclosure.trail"
                        ])
                    "Someone without rights is told why for every read of the register"

                Expect.equal
                    without["people.requests"]
                    (PresentedValue.Codes("role", [ "OWNER" ]))
                    "Requests for access belong to an owner"

                let scoped =
                    refused
                        { actor with
                            Capability = []
                            View = [ View.Cases; View.Operations ]
                        }

                Expect.isFalse
                    (scoped.ContainsKey "case.list")
                    "Rights to single cases open the list of cases")
            testCase "requester identity and navigation come from Core" (fun () ->
                let value = document actor

                match value.Subject with
                | DocumentSubject.Requester identity ->
                    Expect.equal identity.InstallationId (Some actor.InstallationId) "Installation"
                    Expect.equal identity.ActorId (Some actor.ActorId) "Account"

                    let refused = identity.ViewRefusals |> Option.get |> Map.ofList

                    Expect.equal
                        (Map.keys refused |> Set.ofSeq)
                        (set
                            [
                                QueryTaskId.CaseList
                                QueryTaskId.CaseSummary
                                QueryTaskId.ReminderList
                                QueryTaskId.WorkViews
                                QueryTaskId.PeopleRequests
                                QueryTaskId.DisclosureTrail
                            ])
                        "Unavailable read views include refusal advice without actionable links"

                    let audit = refused[QueryTaskId.DisclosureTrail]

                    Expect.equal
                        audit.Message.MessageId
                        "diagnostic.NOT_AUTHORIZED"
                        "The Core owns the refusal wording"

                    Expect.equal
                        audit.Message.Arguments["required"]
                        (PresentedValue.Codes("role", [ "AUDITOR" ]))
                        "The role comes from Core access policy"

                    let creation = identity.CaseOpenRefusal |> Option.get

                    Expect.equal
                        creation.Message.MessageId
                        "diagnostic.NOT_AUTHORIZED"
                        "Case creation has its own refusal"

                    Expect.equal
                        creation.Message.Arguments["required"]
                        (PresentedValue.Codes("role", [ "CASE_REGISTRAR"; "CASE_HANDLER" ]))
                        "Creation requires an installation registration role"
                | _ -> failtest "Requester subject required"

                Expect.equal
                    (value.Links |> List.map (_.Link >> Link.endpoint))
                    [ QueryTaskId.PeopleList; QueryTaskId.OperationGet; QueryTaskId.PeopleHistory ]
                    "Advertised destinations"

                Expect.equal
                    (value.Actions |> List.map _.Control)
                    [ ActionControl.Command CommandRequest.TerminateOwnSessions ]
                    "Read-only requester may still end browser sessions"

                Expect.isOk
                    (Codec.encode HumanDocumentCodecs.document value
                     |> Codec.decode 65536 HumanDocumentCodecs.document)
                    "Boundary")
            testCase "retry guidance preserves the UTC second for a short sign-in window" (fun () ->
                let instant = System.DateTimeOffset(2026, 12, 2, 9, 0, 5, System.TimeSpan.Zero)

                let value =
                    ContextScreen.document
                        {
                            Requester = RequesterState.SignInRequired
                            TerminationScope = None
                            SignInRetryAt = Some instant
                        }

                let notice =
                    value.Screen.Regions
                    |> List.collect (fun region ->
                        match region.Content with
                        | RegionContent.Notice notices -> notices
                        | _ -> [])
                    |> List.exactlyOne

                Expect.equal
                    notice.MessageId
                    "requesterState.SIGN_IN_REQUIRED.retry"
                    "The notice owns the guidance"

                Expect.equal
                    notice.Reason
                    (Some(PresentedValue.PreciseInstant instant))
                    "The notice supplies a typed instant with seconds for local rendering")
            testCase
                "case creation advice matches the owning decision across scope and maintenance"
                (fun () ->
                    let context = TaskBuilders.context 42
                    let principal = context.Decision.Principal

                    let selected =
                        CaseId.create (Guid.Parse "20000000-0000-4000-8000-000000000001")
                        |> Option.get

                    let denied = Refusal.Access(AccessRefusal.NotAuthorized Capability.Register)

                    for installation, scoped, paused, expected in
                        [
                            [ Role.CaseReader ], [], false, Some denied
                            [], [ Role.CaseHandler ], false, Some denied
                            [], [ Role.CaseHandler ], true, Some denied
                            [ Role.CaseRegistrar ], [], true, Some Refusal.RegisterMaintenance
                            [ Role.CaseRegistrar ], [], false, None
                        ] do
                        let access =
                            { TaskBuilders.access with
                                Installation = installation
                                Cases = Map.ofList [ selected, scoped ]
                            }

                        let maintenance =
                            if paused then
                                RegisterMaintenance.create
                                    1L
                                    (Some(Guid.Parse "30000000-0000-4000-8000-000000000001"))
                            else
                                RegisterMaintenance.initial

                        let environment =
                            { TaskBuilders.environment with
                                Requester = access
                                Maintenance = paused
                            }

                        let binding = Binding.CaseNew Revision.zero
                        let opening = Registry.openCase
                        let applicable = opening.Availability environment None binding

                        Expect.equal
                            applicable.Blocked
                            expected
                            "Core opening availability and precedence"

                        let execution =
                            match
                                opening.Admit context environment None binding InputMap.empty
                            with
                            | Ok _ -> None
                            | Error(Rejection.Refused refusal) -> Some refusal
                            | Error other -> failtestf "Unexpected opening rejection %A" other

                        Expect.equal
                            execution
                            expected
                            "The owning decision reports the same refusal"

                        let projected =
                            document
                                { actor with
                                    Capability =
                                        Capability.all
                                        |> List.filter (fun capability ->
                                            Access.can
                                                principal
                                                access
                                                capability
                                                Scope.Installation)
                                    Maintenance = maintenance
                                }

                        match projected.Subject with
                        | DocumentSubject.Requester requester ->
                            Expect.equal
                                requester.CaseOpenRefusal
                                (expected |> Option.map TaskAffordances.availability)
                                "Requester advice comes from the same opening decision"
                        | _ -> failtest "Requester subject required"

                        match Case.AmendRegistration.task with
                        | Task.Family amend ->
                            Expect.equal
                                (amend.Authorize principal access None InputMap.empty)
                                (Error(Refusal.Access AccessRefusal.ResourceUnavailable))
                                "An unavailable existing case remains opaque"
                        | _ -> failtest "Expected a case-family task")
            testCase "maintenance removes authoring seeds and retains its Core notice" (fun () ->
                let manager =
                    { actor with
                        Capability = [ Capability.ReadAccess; Capability.ManageAccess ]
                        Offers =
                            [
                                InstallationOffer.PeopleAct(TaskId.ofLiteral "people.register")
                                InstallationOffer.PeopleAct(TaskId.ofLiteral "people.admit")
                            ]
                    }

                let current = document manager

                let creation =
                    current.Actions
                    |> List.filter (fun action ->
                        match action.Control with
                        | ActionControl.Operation _ -> true
                        | _ -> false)

                Expect.equal creation.Length 2 "Creation controls"

                for action in creation do
                    Expect.equal
                        (Map.tryFind
                            (TaskAffordances.input InputTarget.PrincipalIssuer)
                            action.Seeds)
                        (Some(InputValue.Text "https://issuer.example/"))
                        "Issuer default"

                let paused =
                    document
                        { manager with
                            Maintenance =
                                RegisterMaintenance.create
                                    1L
                                    (Some(System.Guid.Parse "10000000-0000-4000-8000-000000000099"))
                        }

                Expect.equal
                    (paused.Actions |> List.map _.Control)
                    [ ActionControl.Command CommandRequest.TerminateOwnSessions ]
                    "Maintenance retains independent browser-session termination"

                Expect.isTrue
                    (paused.Screen.Regions
                     |> List.exists (fun region ->
                         match region.Content with
                         | RegionContent.Notice notices ->
                             notices
                             |> List.exists (fun notice ->
                                 notice.MessageId = "diagnostic.REGISTER_MAINTENANCE")
                         | _ -> false))
                    "Core notice"

                Expect.isOk
                    (Codec.encode HumanDocumentCodecs.document paused
                     |> Codec.decode 65536 HumanDocumentCodecs.document)
                    "Boundary")
            testCase
                "active requester construction requires identity and a snapshot basis"
                (fun () ->
                    let value = document actor

                    let identity =
                        {
                            RequesterSubject.State = RequesterKind.Active
                            TerminationScope = None
                            AuthorityVersion = Some 1L
                            InstallationId = None
                            ActorId = Some actor.ActorId
                            ViewRefusals = None
                            CaseOpenRefusal = None
                        }

                    Expect.throws
                        (fun () ->
                            HumanDocument.create
                                (DocumentSubject.Requester identity)
                                value.Screen
                                []
                                []
                                None
                                value.Basis
                                value.Disclosure
                                None
                            |> ignore)
                        "Missing installation refuses"

                    Expect.throws
                        (fun () ->
                            HumanDocument.create
                                value.Subject
                                value.Screen
                                []
                                []
                                None
                                ObservationBasis.Unavailable
                                value.Disclosure
                                None
                            |> ignore)
                        "Missing active basis refuses")
            testCase "case navigation supplies the existing Pending reminder default" (fun () ->
                let value = document { actor with View = [ View.Cases ] }

                let reminder =
                    value.Links
                    |> List.find (fun link -> Link.endpoint link.Link = QueryTaskId.ReminderList)

                Expect.equal reminder.LabelId "label.reminders" "Core caption"

                match reminder.Link with
                | Link.ReminderList query ->
                    Expect.equal
                        query.View
                        (Some ReminderView.Pending)
                        "First supported reminder view"
                | _ -> failtest "Reminder query required")
            testCase
                "actual owner creation offers construct and round trip a ready requester document"
                (fun () ->
                    let principal =
                        PrincipalKey.human actor.Issuer "owner"
                        |> Result.defaultWith (string >> failtest)

                    let account =
                        {
                            Actor.ActorId = actor.ActorId
                            Principal = principal
                            Enabled = true
                            Profile = None
                        }

                    let access =
                        { AccessView.empty with
                            Actor = Some account
                            Installation = [ Role.Owner; Role.CaseRegistrar ]
                            HasAssignedRoles = true
                            RequesterStatus = None
                        }

                    let offers =
                        ClaimGrind.Application.Reads.Advice.installationOffers principal access

                    Expect.equal
                        offers
                        [
                            InstallationOffer.Open(
                                ClaimGrind.Domain.Tasks.Case.Open.editableInputs
                            )
                            InstallationOffer.PeopleAct(TaskId.ofLiteral "people.register")
                            InstallationOffer.PeopleAct(TaskId.ofLiteral "people.admit")
                        ]
                        "Only bindings with no selected existing actor are offered here"

                    let value = document { actor with Offers = offers }

                    Expect.equal
                        value.Actions.Length
                        4
                        "Every real offer and own-session command constructs"

                    Expect.isOk
                        (Codec.encode HumanDocumentCodecs.document value
                         |> Codec.decode 65536 HumanDocumentCodecs.document)
                        "Actual owner context boundary")
        ]
