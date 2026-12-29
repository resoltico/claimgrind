namespace ClaimGrind.Presentation

open System
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ScreenEntries

module CaseListScreen =
    let caseSummaryColumns =
        [
            {
                Key = "caseReference"
                LabelId = FieldPresentation.labelId BusinessField.CaseReference
                Prominence = Prominence.Primary
                IsMoney = false
                Read = fun (row: CaseSummary) -> PresentedValue.Reference row.Reference
            }
            {
                Key = "headline"
                LabelId = "label.overview"
                Prominence = Prominence.Primary
                IsMoney = false
                Read =
                    fun row ->
                        let outcome = row.Grouping.Outcome
                        headline row.Headline outcome
            }
            for role, key, label in
                [
                    PartyRole.Claimant, "claimants", "label.claimants"
                    PartyRole.Insurer, "insurers", "label.insurers"
                ] do
                let prominence =
                    if role = PartyRole.Claimant then
                        Prominence.Secondary
                    else
                        Prominence.Detail

                column key label prominence false (fun row ->
                    match CaseState.fields row.State with
                    | None -> PresentedValue.Absent "lifecycle.ERASED.label"
                    | Some fields ->
                        fields.Parties |> Map.tryFind role |> Option.defaultValue [] |> partyNames)

            for field, read in
                [
                    BusinessField.PolicyNumber,
                    (fun (facts: CaseSummaryFacts) -> facts.PolicyNumber)
                    BusinessField.InsurerClaimReference, _.InsurerClaimReference
                ] do
                let prominence =
                    if field = BusinessField.PolicyNumber then
                        Prominence.Primary
                    else
                        Prominence.Secondary

                column
                    (BusinessField.key field)
                    (FieldPresentation.labelId field)
                    prominence
                    false
                    (fun row ->
                        CaseState.fields row.State
                        |> Option.bind read
                        |> optional (Identifier.format >> PresentedValue.Identifier))
            for field, prominence, measure in
                [
                    BusinessField.ClaimedAmount,
                    Prominence.Primary,
                    fun (value: CaseCurrencyContribution) -> value.Claimed
                    BusinessField.PayableAmount, Prominence.Detail, fun value -> value.Payable
                ] do
                column
                    (BusinessField.key field)
                    (FieldPresentation.labelId field)
                    prominence
                    true
                    (fun row ->
                        if CaseState.lifecycle row.State = Lifecycle.Erased then
                            PresentedValue.Absent "lifecycle.ERASED.label"
                        else
                            row.Contributions
                            |> List.tryPick (fun value ->
                                measure value
                                |> Option.map (PresentedValue.moneyTotal value.Currency))
                            |> optional id)
            column
                "latestTransferDate"
                "label.latestTransferDate"
                Prominence.Detail
                false
                (fun row -> row.LatestTransferDate |> optional PresentedValue.Date)
            {
                Key = "responsible"
                LabelId = FieldPresentation.labelId BusinessField.ResponsibleActor
                Prominence = Prominence.Primary
                IsMoney = false
                Read =
                    fun (row: CaseSummary) ->
                        row.Responsible
                        |> Option.map PresentedValue.Actor
                        |> Option.defaultValue (PresentedValue.Absent "view.UNASSIGNED.label")
            }
            {
                Key = "nextReminder"
                LabelId = "field.reminderAction.label"
                Prominence = Prominence.Secondary
                IsMoney = false
                Read =
                    fun row ->
                        row.NextReminder
                        |> Option.map (fun next ->
                            PresentedValue.Text(ReminderAction.format next.Action))
                        |> Option.defaultValue (
                            PresentedValue.Absent "view.NO_PENDING_REMINDER.label"
                        )
            }
            column "nextDue" "field.reminderDueDate.label" Prominence.Secondary false (fun row ->
                row.NextReminder |> Option.map _.Due |> optional PresentedValue.Date)
            {
                Key = "changedAt"
                LabelId = "label.changedAt"
                Prominence = Prominence.Detail
                IsMoney = false
                Read = fun row -> PresentedValue.Instant row.ChangedAt
            }
        ]

    let caseSummary row =
        [
            {
                TitleId = "subject.CASE.label"
                EmptyMessageId = None
                Entries = entries caseSummaryColumns row
            }
        ]

    let private resultRows emptyId rows =
        let attention =
            column "attention" "label.attention" Prominence.Primary false (fun (row: CaseSummary) ->
                row.Attention
                |> List.filter ((<>) CaseAttention.Unassigned)
                |> codes CaseAttention.vocabulary)

        let visible, details =
            caseSummaryColumns
            |> List.partition (fun column -> column.Prominence <> Prominence.Detail)

        let data =
            tableWithControls
                (fun (row: CaseSummary) -> CaseId.format row.CaseId)
                (fun _ -> None)
                (visible @ [ attention ] @ details)
                (fun row ->
                    let actions =
                        if row.CanAssign then
                            let seeds =
                                row.Responsible
                                |> Option.map (fun actor ->
                                    Map.ofList
                                        [
                                            TaskAffordances.field BusinessField.ResponsibleActor,
                                            TaskAffordances.text (ActorId.format actor.ActorId)
                                        ])
                                |> Option.defaultValue Map.empty

                            [
                                TaskAffordances.work
                                    row.CaseId
                                    row.WorkRevision
                                    seeds
                                    [ TaskAffordances.field BusinessField.ResponsibleActor ]
                            ]
                        else
                            []

                    Some(Link.caseById row.CaseId), actions)
                rows

        let columns =
            data.Columns
            |> List.map (fun column ->
                { column with
                    LabelId =
                        match column.Key with
                        | "policyNumber" -> "label.externalReferences"
                        | "nextReminder" -> "caseOrder.NEXT_REMINDER.label"
                        | _ -> column.LabelId
                    Joins =
                        match column.Key with
                        | "attention"
                        | "nextReminder"
                        | "nextDue" -> Some "headline"
                        | "insurerClaimReference" -> Some "policyNumber"
                        | _ -> None
                    TextJoins =
                        match column.Key with
                        | "nextReminder" -> Some None
                        | "nextDue" -> Some(Some "nextReminder")
                        | _ -> None
                })

        Screen.create
            [
                region RegionRole.Results None (RegionContent.Table { data with Columns = columns })
                |> withEmpty emptyId
            ]

    let rows items = resultRows "label.noCasesForView" items

    let view (reply: CaseSummaryPage) =
        let screen =
            if reply.AuthorizedScopeEmpty then
                resultRows "label.noCasesInScope" reply.Items
            else
                rows reply.Items

        let order =
            value
                "order"
                "input.order.label"
                Prominence.Secondary
                (code CaseListOrder.vocabulary reply.Order)

        let screen =
            Screen.withRegions
                (screen.Regions @ [ entryRegion RegionRole.Facts None [ order ] ])
                screen
            |> withListChange reply.ListChanged

        let screen =
            match reply.ExactReference with
            | None -> screen
            | Some exact ->
                let facts =
                    [
                        value
                            "exactReference"
                            "field.caseReference.label"
                            Prominence.Primary
                            (PresentedValue.Reference exact.CaseReference)
                    ]

                Screen.withRegions
                    (screen.Regions
                     @ [ entryRegion RegionRole.Facts (Some "label.exactReference") facts ])
                    screen

        if reply.WrongReferenceCheckDigits then
            let notice =
                region
                    RegionRole.Notice
                    None
                    (RegionContent.Notice
                        [
                            {
                                MessageId = "notice.caseReferenceCheckDigits"
                                Reason = None
                                Arguments = Map.empty
                                Tone = NoticeTone.Info
                            }
                        ])

            Screen.withRegions (screen.Regions @ [ notice ]) screen
        else
            screen

    let document filter (value: CaseSummaryPage) =
        let screen =
            view value
            |> WorkViewsScreen.queueCounts
                { WorkViewsRequest.overview with
                    Cases = Some filter
                }
                {
                    Basis = value.Basis
                    CaseViews = value.ViewCounts
                    ReminderViews = []
                }

        let links =
            value.ExactReference
            |> Option.map (fun value ->
                NamedLink.create
                    "field.caseReference.label"
                    LinkRelation.OpenCase
                    (Link.caseById value.CaseId))
            |> Option.toList

        HumanDocument.snapshot
            value.Basis
            screen
            DocumentSubject.List
            (value.Offers |> List.map (TaskAffordances.installationOffer None))
            links
            value.NextCursor
            HumanDisclosure.Current
            None
