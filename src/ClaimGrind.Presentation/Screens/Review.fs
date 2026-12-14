namespace ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ScreenEntries

/// Only part wording adapts the Domain's authoritative differences to display values.
module ReviewScreen =
    let flatten sections =
        sections |> List.collect (fun (section: Section) -> section.Entries)

    let private changed key label format (change: ValueChange<'value>) : PresentedChange =
        {
            PresentedChange.Key = key
            LabelId = label
            Before = optional format change.Before
            After = optional format change.After
        }

    let private actor references id =
        references.Actors
        |> List.tryFind (fun actor -> actor.ActorId = id)
        |> Option.map PresentedValue.Actor
        |> Option.defaultWith (fun () ->
            invalidOp "A changed account has no authorized current label.")

    let private fieldValues (fields: CaseFields option) =
        let values =
            fields
            |> Option.map (fun fields ->
                FieldPresentation.declarations
                |> List.map (fun declaration ->
                    declaration.Field, CaseFields.typedValue declaration.Field fields)
                |> Map.ofList)

        entries (ScreenEntries.fields FieldPresentation.declarations id) values
        |> List.filter (fun entry ->
            match entry.Value with
            | PresentedValue.Absent _ -> false
            | _ -> true)

    let private caseChanges
        prefix
        (fields: CaseFieldDifference list)
        (money: CaseMoneyDifference list)
        =
        let fields =
            fields
            |> List.map (fun field ->
                changed
                    (prefix + BusinessField.key field.FieldName)
                    (FieldPresentation.labelId field.FieldName)
                    scalar
                    {
                        Before = field.Before
                        After = field.After
                    })

        let money =
            money
            |> List.map (fun field ->
                changed
                    (prefix + BusinessField.key field.FieldName)
                    (FieldPresentation.labelId field.FieldName)
                    PresentedValue.money
                    field.Change)

        fields @ money

    let private partyChanges prefix (part: PartyPartDescription) =
        let difference key label format select =
            changed
                (prefix + key)
                label
                format
                {
                    Before = part.Content.Before |> Option.bind select
                    After = part.Content.After |> Option.bind select
                }

        [
            difference "role" "field.partyRole.label" (code PartyRole.vocabulary) (fun party ->
                Some party.Role)
            difference "name" "field.partyName.label" PresentedValue.Party _.Name
            difference
                "details"
                "field.partyDetails.label"
                (PartyDetails.format >> PresentedValue.Narrative)
                _.Details
        ]

    let private grantScope (references: ChangeReferences) =
        function
        | Scope.Installation -> code ScopeKind.vocabulary ScopeKind.Installation
        | Scope.Case id ->
            references.Cases
            |> List.tryFind (fun value -> value.CaseId = id)
            |> Option.map (fun value -> PresentedValue.Reference value.Reference)
            |> Option.defaultValue (PresentedValue.Identifier(CaseId.format id))

    let describePart references (partId: System.Guid) description =
        let prefix = partId.ToString("D") + "."

        match description with
        | PartDescription.Case value ->

            let lifecycle =
                value.Lifecycle
                |> Option.map (
                    changed
                        (prefix + "lifecycle")
                        "input.lifecycle.label"
                        (code Lifecycle.vocabulary)
                )
                |> Option.toList

            let after = fieldValues value.Values.After

            let changedFields =
                (value.Fields |> List.map _.FieldName) @ (value.Money |> List.map _.FieldName)
                |> List.map BusinessField.key
                |> Set.ofList

            let unchanged =
                if value.Values.Before.IsNone || value.Values.After.IsNone then
                    []
                else
                    after |> List.filter (fun entry -> not (Set.contains entry.Key changedFields))

            let removals =
                caseChanges prefix value.Fields value.Money
                |> List.map (fun change ->
                    if value.Lifecycle |> Option.bind _.After = Some Lifecycle.Erased then
                        match change.After with
                        | PresentedValue.Absent _ ->
                            { change with
                                After = PresentedValue.Absent "lifecycle.ERASED.label"
                            }
                        | _ -> change
                    else
                        change)

            let reason =
                value.Disposition
                |> Option.map (fun disposition ->
                    let reason = CaseDisposition.reason disposition

                    changed
                        (prefix + "reason")
                        "field.reason.label"
                        (Reason.format >> PresentedValue.Narrative)
                        { Before = None; After = Some reason })
                |> Option.toList

            let balances =
                value.Balances
                |> List.map (fun balance ->
                    changed
                        (prefix + "netPaid." + Currency.format balance.Currency)
                        "label.netPaid"
                        (PresentedValue.moneyTotal balance.Currency)
                        balance.Net)

            removals @ lifecycle @ reason @ balances, unchanged
        | PartDescription.Payment value ->
            let removed = value.Removed |> Option.bind _.After = Some true

            let entry =
                value.Entry
                |> Option.toList
                |> List.collect (fun entry ->
                    let pair item =
                        if removed then
                            { Before = Some item; After = None }
                        else
                            { Before = None; After = Some item }

                    [
                        changed
                            (prefix + "date")
                            "field.paymentDate.label"
                            PresentedValue.Date
                            (pair (PaymentEntry.date entry))
                        changed
                            (prefix + "amount")
                            "field.paidAmount.label"
                            PresentedValue.money
                            (pair (PaymentEntry.money entry))
                        changed
                            (prefix + "direction")
                            "field.direction.label"
                            (code PaymentDirection.vocabulary)
                            (pair (PaymentEntry.direction entry))
                        match PaymentEntry.reference entry with
                        | Some reference ->
                            changed
                                (prefix + "reference")
                                "field.reference.label"
                                (Identifier.format >> PresentedValue.Identifier)
                                (pair reference)
                        | None -> ()
                        match PaymentEntry.payee entry with
                        | Some payee ->
                            changed
                                (prefix + "payee")
                                "field.payee.label"
                                (PartyId.format >> PresentedValue.Identifier)
                                (pair payee)
                        | None -> ()
                    ])

            entry, []
        | PartDescription.Work value ->
            let differences =
                [
                    value.Responsible
                    |> Option.map (
                        changed
                            (prefix + "responsible")
                            "field.responsibleActor.label"
                            (actor references)
                    )
                    value.Summary
                    |> Option.map (
                        changed
                            (prefix + "summary")
                            "field.handlingSummary.label"
                            (HandlingSummary.format >> PresentedValue.Narrative)
                    )
                ]
                |> List.choose id

            let unchanged =
                [
                    if value.Responsible.IsNone then
                        match value.Values.After |> Option.bind _.Responsible with
                        | Some id ->
                            ScreenEntries.value
                                "responsible"
                                "field.responsibleActor.label"
                                Prominence.Primary
                                (actor references id)
                        | None -> ()
                    if value.Summary.IsNone then
                        match value.Values.After |> Option.bind _.Summary with
                        | Some text ->
                            ScreenEntries.value
                                "summary"
                                "field.handlingSummary.label"
                                Prominence.Primary
                                (PresentedValue.Narrative(HandlingSummary.format text))
                        | None -> ()
                ]

            differences, unchanged
        | PartDescription.Reminder value ->
            let differences =
                [
                    value.Action
                    |> Option.map (
                        changed
                            (prefix + "action")
                            "field.reminderAction.label"
                            (ReminderAction.format >> PresentedValue.Text)
                    )
                    value.Due
                    |> Option.map (
                        changed (prefix + "due") "field.reminderDueDate.label" PresentedValue.Date
                    )
                    value.Kind
                    |> Option.map (
                        changed (prefix + "kind") "field.kind.label" (code ReminderKind.vocabulary)
                    )
                    value.DoneOn
                    |> Option.map (
                        changed (prefix + "doneOn") "field.doneOn.label" PresentedValue.Date
                    )
                    value.State
                    |> Option.map (
                        changed
                            (prefix + "state")
                            "input.reminderState.label"
                            (code ReminderState.vocabulary)
                    )
                ]
                |> List.choose id

            let unchanged =
                [
                    if value.Action.IsNone then
                        match value.Plans.After with
                        | Some plan ->
                            ScreenEntries.value
                                "action"
                                "field.reminderAction.label"
                                Prominence.Primary
                                (PresentedValue.Text(ReminderAction.format plan.Action))
                        | None -> ()
                    if value.Due.IsNone then
                        match value.Plans.After with
                        | Some plan ->
                            ScreenEntries.value
                                "due"
                                "field.reminderDueDate.label"
                                Prominence.Primary
                                (PresentedValue.Date plan.Due)
                        | None -> ()
                ]

            differences, unchanged
        | PartDescription.Party part -> partyChanges prefix part, []
        | PartDescription.Link link ->
            [
                changed
                    (prefix + "target")
                    "field.relatedCaseId.label"
                    (fun id -> PresentedValue.Identifier(CaseId.format id))
                    {
                        Before = link.Before |> Option.map _.Target
                        After = link.After |> Option.map _.Target
                    }
                if (link.Before |> Option.bind _.Note) <> (link.After |> Option.bind _.Note) then
                    changed
                        (prefix + "note")
                        "field.linkNote.label"
                        (NoteText.format >> PresentedValue.Narrative)
                        {
                            Before = link.Before |> Option.bind _.Note
                            After = link.After |> Option.bind _.Note
                        }
            ],
            []
        | PartDescription.Attachment attachment ->
            let changes =
                attachment.Display
                |> Option.map (fun display ->
                    [
                        changed
                            (prefix + "name")
                            "field.attachmentName.label"
                            (AttachmentName.value >> PresentedValue.Narrative)
                            {
                                Before = None
                                After = Some display.Name
                            }
                        changed
                            (prefix + "length")
                            "field.attachmentLength.label"
                            PresentedValue.Count
                            {
                                Before = None
                                After = Some display.Length
                            }
                    ])
                |> Option.defaultValue []

            changes, []
        | PartDescription.Note value ->
            [
                value.Text
                |> Option.map (
                    changed
                        (prefix + "text")
                        "field.noteText.label"
                        (NoteText.format >> PresentedValue.Narrative)
                )
                value.Removed
                |> Option.map (changed (prefix + "removed") "change.NOTE.removed" boolean)
            ]
            |> List.choose id,
            []
        | PartDescription.Person value ->
            let changes =
                [
                    value.Enabled
                    |> Option.map (changed (prefix + "enabled") "label.enabled" boolean)
                    value.ProfilePresent
                    |> Option.map (changed (prefix + "profile") "label.profile" boolean)
                    value.DisplayName
                    |> Option.map (
                        changed
                            (prefix + "name")
                            "field.profile.displayName.label"
                            PresentedValue.Party
                    )
                    value.Contact
                    |> Option.map (
                        changed
                            (prefix + "contact")
                            "field.profile.contact.label"
                            (ContactText.format >> PresentedValue.Text)
                    )
                    value.DigestEmail
                    |> Option.map (
                        changed
                            (prefix + "digestEmail")
                            "field.profile.digestEmail.label"
                            (EmailAddress.format >> PresentedValue.Text)
                    )
                ]
                |> List.choose id

            let principal =
                value.Principal
                |> Option.toList
                |> List.collect (fun principal ->
                    let identityFact select format key label =
                        changed
                            (prefix + "principal." + key)
                            label
                            format
                            {
                                Before = principal.Before |> Option.map select
                                After = principal.After |> Option.map select
                            }

                    [
                        identityFact
                            (fun value -> let kind, _, _ = PrincipalKey.parts value in kind)
                            (code PrincipalKind.vocabulary)
                            "kind"
                            "field.principal.kind.label"
                        identityFact
                            (fun value -> let _, issuer, _ = PrincipalKey.parts value in issuer)
                            PresentedValue.Identifier
                            "issuer"
                            "field.principal.issuer.label"
                        identityFact
                            (fun value -> let _, _, subject = PrincipalKey.parts value in subject)
                            PresentedValue.Identifier
                            "subject"
                            "field.principal.subject.label"
                    ])

            let unchanged =
                [
                    match value.Profiles.After with
                    | Some profile ->
                        if value.DisplayName.IsNone then
                            ScreenEntries.value
                                "name"
                                "field.profile.displayName.label"
                                Prominence.Primary
                                (PresentedValue.Party profile.DisplayName)

                        if value.Contact.IsNone then
                            match profile.Contact with
                            | Some contact ->
                                ScreenEntries.value
                                    "contact"
                                    "field.profile.contact.label"
                                    Prominence.Secondary
                                    (PresentedValue.Text(ContactText.format contact))
                            | None -> ()
                    | None -> ()
                ]

            let grants =
                value.Grants
                |> List.mapi (fun index grant ->
                    let scope = grantScope references grant.Grant.Scope

                    changed
                        (prefix + "role." + string index)
                        ("role." + Role.token grant.Grant.Role + ".label")
                        (fun active -> if active then scope else absent)
                        {
                            Before = Some grant.Before
                            After = Some grant.After
                        })

            principal @ changes @ grants, unchanged

    let private authoredCreationFields inputs =
        function
        | PartDescription.Case value when value.Values.Before.IsNone ->
            PartDescription.Case
                { value with
                    Lifecycle = None
                    Fields =
                        value.Fields
                        |> List.filter (fun change -> change.FieldName <> BusinessField.Status)
                }
        | PartDescription.Note value -> PartDescription.Note { value with Removed = None }
        | PartDescription.Reminder value ->
            PartDescription.Reminder
                { value with
                    State = None
                    Kind =
                        if
                            Map.containsKey (TaskInputId.Target InputTarget.ReminderPlanKind) inputs
                        then
                            value.Kind
                        else
                            None
                }
        | PartDescription.Person value ->
            PartDescription.Person
                { value with
                    Enabled = None
                    ProfilePresent = None
                }
        | description -> description

    let operationReview inputs (review: OperationReview) =
        let creation = (TaskDeclarations.describe (TaskId.token review.Task)).Creates

        let present group (change: PresentedChange) =
            {
                ReviewChange.Key = change.Key
                LabelId = change.LabelId
                Before = change.Before
                After = change.After
                GroupId = group
                Prominence = Prominence.Primary
                Mode =
                    if creation then
                        ReviewValueMode.After
                    else
                        ReviewValueMode.Comparison
            }

        let changes =
            match review.Opening with
            | Some opening ->
                let fields =
                    opening.Case.Fields
                    |> List.filter (fun field ->
                        field.FieldName <> BusinessField.Status
                        && field.FieldName <> BusinessField.CaseReference)

                caseChanges "opening." fields opening.Case.Money
                @ (opening.Parties
                   |> List.mapi (fun index part -> partyChanges $"opening.party.{index}." part)
                   |> List.concat)
                |> List.map (present None)
            | None ->
                review.Changes
                |> List.collect (fun part ->
                    let description =
                        if creation then
                            authoredCreationFields inputs part.Description
                        else
                            part.Description

                    match description with
                    | PartDescription.Payment payment ->
                        let entry =
                            payment.Entry
                            |> Option.defaultWith (fun () ->
                                invalidOp "A reviewed payment requires its entry.")

                        let removed = payment.Removed |> Option.bind _.After = Some true

                        let group =
                            if removed then
                                "label.review.formerPayment"
                            else
                                "label.review.recordedPayment"

                        let fact key label value =
                            {
                                ReviewChange.Key = part.PartId.ToString("D") + "." + key
                                LabelId = label
                                Before = if removed then value else absent
                                After = if removed then absent else value
                                GroupId = Some group
                                Prominence = Prominence.Primary
                                Mode =
                                    if removed then
                                        ReviewValueMode.Before
                                    else
                                        ReviewValueMode.After
                            }

                        [
                            fact
                                "paymentId"
                                "field.paymentId.label"
                                (PaymentsScreen.identity entry)
                            fact
                                "date"
                                "field.paymentDate.label"
                                (PresentedValue.Date(PaymentEntry.date entry))
                            fact
                                "amount"
                                "field.paidAmount.label"
                                (PresentedValue.money (PaymentEntry.money entry))
                            fact
                                "direction"
                                "field.direction.label"
                                (code PaymentDirection.vocabulary (PaymentEntry.direction entry))
                            fact
                                "reference"
                                "field.reference.label"
                                (PaymentsScreen.reference entry)
                            fact
                                "payee"
                                "field.payee.label"
                                (PaymentsScreen.payee review.PaymentPayees entry)
                            if PaymentsScreen.removedPayee review.PaymentPayees entry then
                                fact
                                    "payeeState"
                                    "field.payee.label"
                                    (PresentedValue.Message "label.removedPayee")
                        ]
                    | _ ->
                        describePart review.References part.PartId description
                        |> fst
                        |> List.map (present None))

        let access =
            review.PeopleAccess
            |> Option.toList
            |> List.collect (fun access ->
                access.Capabilities
                |> List.groupBy _.Scope
                |> List.collect (fun (scope, capabilities) ->
                    let group =
                        match scope with
                        | ReviewedAccessScope.Installation -> "label.review.installationAccess"
                        | ReviewedAccessScope.SelectedCase _ -> "label.review.selectedCaseAccess"
                        | ReviewedAccessScope.OtherCaseAssignments ->
                            "label.review.otherCaseAccess"

                    let key =
                        match scope with
                        | ReviewedAccessScope.SelectedCase id -> group + "." + CaseId.format id
                        | _ -> group

                    let fact key label before after =
                        {
                            ReviewChange.Key = key
                            LabelId = label
                            Before = before
                            After = after
                            GroupId = Some group
                            Prominence = Prominence.Primary
                            Mode =
                                if creation then
                                    ReviewValueMode.After
                                else
                                    ReviewValueMode.Comparison
                        }

                    let available permitted =
                        PresentedValue.Message(
                            if permitted then
                                "label.review.accessAvailable"
                            else
                                "label.review.accessUnavailable"
                        )

                    [
                        match scope with
                        | ReviewedAccessScope.SelectedCase id ->
                            let reference =
                                review.References.Cases
                                |> List.tryFind (fun value -> value.CaseId = id)
                                |> Option.map (fun value ->
                                    PresentedValue.Reference value.Reference)
                                |> Option.defaultValue (
                                    PresentedValue.Identifier(CaseId.format id)
                                )

                            { fact
                                  (key + ".reference")
                                  "field.caseReference.label"
                                  reference
                                  reference with
                                Mode = ReviewValueMode.After
                            }
                        | _ -> ()

                        for capability in capabilities do
                            let token = Capability.token capability.Capability

                            fact
                                (key + "." + token)
                                ("capability." + token + ".label")
                                (available capability.Before)
                                (available capability.After)
                    ]))

        let restrictedGrants =
            review.PeopleAccess
            |> Option.toList
            |> List.collect _.RestrictedGrants
            |> List.mapi (fun index restriction ->
                let key = "restrictedGrant." + string index

                let field name label value =
                    {
                        ReviewChange.Key = key + "." + name
                        LabelId = label
                        Before = absent
                        After = value
                        GroupId = Some "label.review.principalRestrictions"
                        Prominence = Prominence.Primary
                        Mode = ReviewValueMode.After
                    }

                [
                    field
                        "scope"
                        (Vocabulary.messageKey Role.vocabulary restriction.Grant.Role "label")
                        (grantScope review.References restriction.Grant.Scope)
                    field
                        "capabilities"
                        "label.review.restrictedCapabilities"
                        (codes Capability.vocabulary restriction.Capabilities)
                ])
            |> List.concat

        {
            ReviewPresentation.Changes =
                changes
                |> List.filter (fun change ->
                    (change.Before <> change.After || change.GroupId.IsSome)
                    && (not creation
                        || match change.After with
                           | PresentedValue.Absent _ -> false
                           | _ -> true))
                |> fun changes -> changes @ access @ restrictedGrants
            NotEntered = []
        }
