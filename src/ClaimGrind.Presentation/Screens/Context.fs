namespace ClaimGrind.Presentation

open System
open ClaimGrind.Domain
open ClaimGrind.Domain.Tasks
open ClaimGrind.Application.Contracts
open ScreenEntries
open PeopleScreen

module ContextScreen =
    let private status =
        function
        | RequesterKind.NotRegistered ->
            PresentedValue.Message "requesterState.NOT_REGISTERED.status"
        | RequesterKind.SignInRequired ->
            PresentedValue.Message "requesterState.SIGN_IN_REQUIRED.status"
        | state -> code RequesterKind.vocabulary state

    let private unregisteredKind =
        function
        | RequesterState.AccessPending _ -> RequesterKind.AccessPending
        | _ -> RequesterKind.NotRegistered

    let context (reply: ContextReply) =
        let state, details =
            match reply.Requester with
            | RequesterState.Active item ->
                RequesterKind.Active,
                [
                    value
                        "self"
                        "label.accountName"
                        Prominence.Primary
                        (PresentedValue.Actor item.Self)
                    value
                        "capabilities"
                        "label.capabilities"
                        Prominence.Primary
                        (codes Capability.vocabulary item.Capability)
                    value
                        "views"
                        "label.views"
                        Prominence.Secondary
                        (codes View.vocabulary item.View)
                    value
                        "issuer"
                        "field.principal.issuer.label"
                        Prominence.Detail
                        (PresentedValue.Identifier item.Issuer)
                    value
                        "installationId"
                        "label.installationId"
                        Prominence.Detail
                        (PresentedValue.Identifier(item.InstallationId.ToString("D")))
                    value
                        "productVersion"
                        "label.productVersion"
                        Prominence.Detail
                        (PresentedValue.Identifier item.Runtime.ProductVersion)
                ]
            | RequesterState.NoRoles item ->
                RequesterKind.NoRoles,
                [
                    value
                        "self"
                        "label.accountName"
                        Prominence.Primary
                        (PresentedValue.Actor item.Self)
                    value
                        "installationId"
                        "label.installationId"
                        Prominence.Detail
                        (PresentedValue.Identifier(item.InstallationId.ToString("D")))
                    value
                        "businessDate"
                        "label.businessDate"
                        Prominence.Secondary
                        (PresentedValue.Date(CalendarDate.ofDate item.BusinessDate))
                    value
                        "timeZone"
                        "label.timeZone"
                        Prominence.Secondary
                        (PresentedValue.Text item.TimeZone)
                ]
            | RequesterState.Disabled item ->
                RequesterKind.Disabled,
                [
                    value "self" "label.accountName" Prominence.Primary (PresentedValue.Actor item)
                ]
            | RequesterState.SignInRequired -> RequesterKind.SignInRequired, []
            | RequesterState.SecondFactorRequired -> RequesterKind.SecondFactorRequired, []
            | RequesterState.FormerIdentity -> RequesterKind.FormerIdentity, []
            | (RequesterState.NotRegistered item | RequesterState.AccessPending item) as state ->
                unregisteredKind state,
                claims item.Claims
                @ [
                    value
                        "issuer"
                        "field.principal.issuer.label"
                        Prominence.Detail
                        (PresentedValue.Identifier item.Issuer)
                    value
                        "subject"
                        "field.principal.subject.label"
                        Prominence.Detail
                        (PresentedValue.Identifier item.Subject)
                ]

        [
            section
                "label.account"
                ([
                    value "state" "label.accountState" Prominence.Primary (status state)
                    if state <> RequesterKind.Active then
                        value
                            "guidance"
                            "label.signInGuidance"
                            Prominence.Primary
                            (PresentedValue.Message(RequesterGuidance.meaningId state))
                 ]
                 @ details)
        ]
        @ (match reply.Requester with
           | RequesterState.Active item -> roleSections item.Roles
           | RequesterState.NoRoles _
           | RequesterState.Disabled _
           | RequesterState.AccessPending _
           | RequesterState.SignInRequired
           | RequesterState.SecondFactorRequired
           | RequesterState.FormerIdentity
           | RequesterState.NotRegistered _ -> [])

    let session authenticated contractIdentity =
        [
            section
                "label.account"
                [
                    value
                        "authenticated"
                        "label.authenticated"
                        Prominence.Primary
                        (boolean authenticated)
                ]
            section
                "label.technicalDetails"
                [
                    value
                        "contractIdentity"
                        "label.contractIdentity"
                        Prominence.Detail
                        (PresentedValue.Identifier contractIdentity)
                ]
        ]

    let logout () =
        [
            section
                "label.account"
                [
                    value
                        "result"
                        "label.accountState"
                        Prominence.Primary
                        (PresentedValue.Message "label.signedOut")
                ]
        ]


    let view (reply: ContextReply) =
        let state, identity, facts, details =
            match reply.Requester with
            | RequesterState.Active item ->
                RequesterKind.Active,
                [
                    value
                        "self"
                        "label.accountName"
                        Prominence.Primary
                        (PresentedValue.Actor item.Self)
                ],
                [
                    value
                        "businessDate"
                        "label.businessDate"
                        Prominence.Secondary
                        (PresentedValue.Date(CalendarDate.ofDate item.Runtime.Basis.BusinessDate))
                    value
                        "timeZone"
                        "label.timeZone"
                        Prominence.Secondary
                        (PresentedValue.Text item.Runtime.Basis.TimeZoneId)
                    value
                        "maintenance"
                        "label.maintenance"
                        Prominence.Secondary
                        (boolean item.Maintenance.Active)
                ],
                [
                    value
                        "issuer"
                        "field.principal.issuer.label"
                        Prominence.Detail
                        (PresentedValue.Identifier item.Issuer)
                    value
                        "installationId"
                        "label.installationId"
                        Prominence.Detail
                        (PresentedValue.Identifier(item.InstallationId.ToString("D")))
                    value
                        "productVersion"
                        "label.productVersion"
                        Prominence.Detail
                        (PresentedValue.Identifier item.Runtime.ProductVersion)
                ]
            | RequesterState.NoRoles item ->
                RequesterKind.NoRoles,
                [
                    value
                        "self"
                        "label.accountName"
                        Prominence.Primary
                        (PresentedValue.Actor item.Self)
                ],
                [
                    value
                        "businessDate"
                        "label.businessDate"
                        Prominence.Secondary
                        (PresentedValue.Date(CalendarDate.ofDate item.BusinessDate))
                    value
                        "timeZone"
                        "label.timeZone"
                        Prominence.Secondary
                        (PresentedValue.Text item.TimeZone)
                ],
                [
                    value
                        "installationId"
                        "label.installationId"
                        Prominence.Detail
                        (PresentedValue.Identifier(item.InstallationId.ToString("D")))
                ]
            | RequesterState.Disabled item ->
                RequesterKind.Disabled,
                [
                    value "self" "label.accountName" Prominence.Primary (PresentedValue.Actor item)
                ],
                [],
                []
            | RequesterState.SignInRequired -> RequesterKind.SignInRequired, [], [], []
            | RequesterState.SecondFactorRequired -> RequesterKind.SecondFactorRequired, [], [], []
            | RequesterState.FormerIdentity -> RequesterKind.FormerIdentity, [], [], []
            | (RequesterState.NotRegistered item | RequesterState.AccessPending item) as state ->
                unregisteredKind state,
                claims item.Claims,
                [],
                [
                    value
                        "issuer"
                        "field.principal.issuer.label"
                        Prominence.Detail
                        (PresentedValue.Identifier item.Issuer)
                    value
                        "subject"
                        "field.principal.subject.label"
                        Prominence.Detail
                        (PresentedValue.Identifier item.Subject)
                ]

        let identity =
            [
                value "state" "label.accountState" Prominence.Primary (status state)
                if state <> RequesterKind.Active then
                    value
                        "guidance"
                        "label.signInGuidance"
                        Prominence.Secondary
                        (PresentedValue.Message(RequesterGuidance.meaningId state))
            ]
            @ identity

        let heading =
            match state with
            | RequesterKind.Active -> None
            | RequesterKind.Disabled -> Some "label.accessDisabled"
            | RequesterKind.SignInRequired -> None
            | RequesterKind.SecondFactorRequired ->
                Some "requesterState.SECOND_FACTOR_REQUIRED.label"
            | RequesterKind.FormerIdentity -> Some "requesterState.FORMER_IDENTITY.label"
            | RequesterKind.NotRegistered -> None
            | _ -> Some "label.accessPending"

        Screen.create
            [
                entryRegion RegionRole.Identity heading identity
                match reply.Requester with
                | RequesterState.SignInRequired when reply.SignInRetryAt.IsSome ->
                    region
                        RegionRole.Notice
                        None
                        (RegionContent.Notice
                            [
                                {
                                    MessageId = "requesterState.SIGN_IN_REQUIRED.retry"
                                    Arguments = Map.empty
                                    Tone = NoticeTone.Info
                                    Reason =
                                        reply.SignInRetryAt
                                        |> Option.map PresentedValue.PreciseInstant
                                }
                            ])
                | RequesterState.AccessPending _ ->
                    region
                        RegionRole.Notice
                        None
                        (RegionContent.Notice
                            [
                                {
                                    MessageId = "label.accessRequested"
                                    Reason = None
                                    Arguments = Map.empty
                                    Tone = NoticeTone.Info
                                }
                            ])
                | RequesterState.Active item when item.Maintenance.Active ->
                    region
                        RegionRole.Notice
                        None
                        (RegionContent.Notice
                            [
                                {
                                    MessageId = "diagnostic.REGISTER_MAINTENANCE"
                                    Reason = None
                                    Arguments = Map.empty
                                    Tone = NoticeTone.Warning
                                }
                            ])
                | _ -> ()
                if not facts.IsEmpty then
                    entryRegion RegionRole.Facts None facts
                match reply.Requester with
                | RequesterState.Active item -> yield! roleSections item.Roles |> factRegions
                | _ -> ()
                if not details.IsEmpty then
                    entryRegion RegionRole.Details (Some "label.technicalDetails") details
            ]

    let sessionView authenticated contractIdentity =
        let sections = session authenticated contractIdentity

        Screen.create
            [
                entryRegion RegionRole.Identity None sections[0].Entries
                entryRegion RegionRole.Details (Some "label.technicalDetails") sections[1].Entries
            ]

    let logoutView () =
        Screen.create [ entryRegion RegionRole.Notice None (logout () |> List.collect _.Entries) ]

    let approvalView () =
        Screen.create
            [
                region
                    RegionRole.Notice
                    None
                    (RegionContent.Notice
                        [
                            {
                                MessageId = "notice.approvalNeeded"
                                Reason = None
                                Arguments = Map.empty
                                Tone = NoticeTone.Info
                            }
                        ])
            ]

    let document (value: ContextReply) =
        let identity, basis, actions, links =
            match value.Requester with
            | RequesterState.Active actor ->
                let cases = List.contains View.Cases actor.View
                let people = List.contains View.People actor.View
                let trail = List.contains Capability.ReadDisclosureTrail actor.Capability

                let caseOpenRefusal =
                    Registry.openCase.EntryRefusal
                        (fun capability -> List.contains capability actor.Capability)
                        actor.Maintenance.Active
                    |> Option.map TaskAffordances.availability

                let viewRefusals =
                    [
                        if not cases then
                            for endpoint in
                                [
                                    QueryTaskId.CaseList
                                    QueryTaskId.CaseSummary
                                    QueryTaskId.ReminderList
                                ] do
                                yield endpoint, Capability.ReadCase
                        if not people then
                            yield QueryTaskId.PeopleList, Capability.ReadAccess
                        if not trail then
                            yield QueryTaskId.DisclosureTrail, Capability.ReadDisclosureTrail
                    ]
                    |> List.map (fun (endpoint, capability) ->
                        endpoint,
                        TaskAffordances.availability (
                            Refusal.Access(AccessRefusal.NotAuthorized capability)
                        ))

                let actions =
                    if actor.Maintenance.Active then
                        []
                    else
                        actor.Offers
                        |> List.map (TaskAffordances.installationOffer (Some actor.Issuer))

                let links =
                    actor.View
                    |> List.map (function
                        | View.Cases ->
                            NamedLink.create
                                "view.CASES.label"
                                LinkRelation.View
                                (Link.caseList (Some CaseView.NeedsAttention))
                        | View.People ->
                            NamedLink.create
                                "view.PEOPLE.label"
                                LinkRelation.View
                                (Link.PeopleList
                                    {
                                        Role = None
                                        AfterCursor = None
                                        Limit = Paging.DefaultPageSize
                                        Text = None
                                    })
                        | View.Operations ->
                            NamedLink.create
                                "view.OPERATIONS.label"
                                LinkRelation.View
                                Link.OperationLookupForm)

                let links =
                    links
                    @ [
                        if cases then
                            yield
                                NamedLink.create
                                    "label.reminders"
                                    LinkRelation.View
                                    (Link.reminderList ReminderView.Pending)
                        if List.contains Capability.ReadAccess actor.Capability then
                            yield
                                NamedLink.create
                                    "endpoint.people.history.label"
                                    LinkRelation.View
                                    (Link.PeopleHistory
                                        {
                                            TargetActorId = None
                                            AfterCursor = None
                                            Limit = Paging.DefaultPageSize
                                        })
                        if trail then
                            yield
                                NamedLink.create
                                    "endpoint.disclosure.trail.label"
                                    LinkRelation.View
                                    (Link.DisclosureTrail
                                        {
                                            ActorId = None
                                            CaseId = None
                                            CaseReference = None
                                            Kind = None
                                            From = None
                                            Until = None
                                            FromDate = None
                                            ThroughDate = None
                                            AfterCursor = None
                                            Limit = Paging.DefaultPageSize
                                        })
                        if List.contains Capability.ManageAccess actor.Capability then
                            yield
                                NamedLink.create
                                    "endpoint.people.requests.label"
                                    LinkRelation.View
                                    (Link.PeopleRequests
                                        {
                                            Traversal = None
                                            AfterCursor = None
                                            Limit = Paging.DefaultPageSize
                                        })
                    ]

                {
                    State = RequesterKind.Active
                    TerminationScope = value.TerminationScope
                    AuthorityVersion = Some actor.AuthorityVersion
                    InstallationId = Some actor.InstallationId
                    ActorId = Some actor.ActorId
                    ViewRefusals = if viewRefusals.IsEmpty then None else Some viewRefusals
                    CaseOpenRefusal = caseOpenRefusal
                },
                ObservationBasis.Snapshot actor.Runtime.Basis,
                actions,
                links
            | RequesterState.NoRoles actor ->
                {
                    State = RequesterKind.NoRoles
                    TerminationScope = value.TerminationScope
                    AuthorityVersion = None
                    InstallationId = Some actor.InstallationId
                    ActorId = Some actor.Self.ActorId
                    ViewRefusals = None
                    CaseOpenRefusal = None
                },
                ObservationBasis.Unavailable,
                [],
                []
            | RequesterState.Disabled actor ->
                {
                    State = RequesterKind.Disabled
                    TerminationScope = value.TerminationScope
                    AuthorityVersion = None
                    InstallationId = None
                    ActorId = Some actor.ActorId
                    ViewRefusals = None
                    CaseOpenRefusal = None
                },
                ObservationBasis.Unavailable,
                [],
                []
            | (RequesterState.NotRegistered _ | RequesterState.AccessPending _ | RequesterState.FormerIdentity | RequesterState.SignInRequired | RequesterState.SecondFactorRequired) as state ->
                {
                    TerminationScope = value.TerminationScope
                    AuthorityVersion = None
                    State =
                        match state with
                        | RequesterState.SignInRequired -> RequesterKind.SignInRequired
                        | RequesterState.SecondFactorRequired -> RequesterKind.SecondFactorRequired
                        | RequesterState.FormerIdentity -> RequesterKind.FormerIdentity
                        | _ -> unregisteredKind state
                    InstallationId = None
                    ActorId = None
                    ViewRefusals = None
                    CaseOpenRefusal = None
                },
                ObservationBasis.Unavailable,
                (match state with
                 | RequesterState.NotRegistered _
                 | RequesterState.AccessPending _ ->
                     [ Affordance.command CommandRequest.RequestAccess ]
                 | _ -> []),
                []

        HumanDocument.create
            (DocumentSubject.Requester identity)
            (view value)
            (actions
             @ [
                 if RequesterState.offersOwnSessionTermination value.Requester then
                     Affordance.command CommandRequest.TerminateOwnSessions
             ])
            links
            None
            basis
            HumanDisclosure.Current
            None
