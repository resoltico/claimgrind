namespace ClaimGrind.Wire

open ClaimGrind.ValueFormat
open ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json

module internal ReadRowCodecs =
    open Codec
    open ResponseScalars

    let private parsed parse format codec =
        codec
        |> interpret
            (fun path value ->
                parse value
                |> Result.mapError (fun _ ->
                    {
                        Path = path
                        Reason = ProblemReason.Rejected "value outside its wire grammar"
                    }))
            format

    let workView =
        (record
            (fun
                revision
                changedAt
                recordedBy
                summary
                summaryChangedAt
                summaryRecordedBy
                nextReminder
                pending
                overdue
                needsNextReminder
                canUpdateSummary
                canAssign
                canCreateReminder
                responsible
                followUp
                due
                basis ->
                {
                    CaseWorkView.Revision = revision
                    ChangedAt = changedAt
                    RecordedBy = recordedBy
                    Summary = summary
                    SummaryChangedAt = summaryChangedAt
                    SummaryRecordedBy = summaryRecordedBy
                    NextReminder = nextReminder
                    PendingReminders = pending
                    OverdueReminders = overdue
                    NeedsNextReminder = needsNextReminder
                    CanUpdateSummary = canUpdateSummary
                    CanAssign = canAssign
                    CanCreateReminder = canCreateReminder
                    Responsible = responsible
                    NextReminderDate = followUp
                    NextReminderTiming = due
                    Basis = basis
                })
        : Fields<CaseWorkView, _>)
        |> field "revision" _.Revision revision
        |> field "changedAt" _.ChangedAt (nullable instant)
        |> field "recordedBy" _.RecordedBy (nullable ActorCodecs.actorRef)
        |> field "summary" _.Summary (nullable handlingSummary)
        |> field "summaryChangedAt" _.SummaryChangedAt (nullable instant)
        |> field "summaryRecordedBy" _.SummaryRecordedBy (nullable ActorCodecs.actorRef)
        |> field "nextReminder" _.NextReminder (nullable reminderAction)
        |> field "pendingReminders" _.PendingReminders (integer 0L SafeInteger.Maximum)
        |> field "overdueReminders" _.OverdueReminders (integer 0L SafeInteger.Maximum)
        |> field "needsNextReminder" _.NeedsNextReminder boolean
        |> field "canUpdateSummary" _.CanUpdateSummary boolean
        |> field "canAssign" _.CanAssign boolean
        |> field "canCreateReminder" _.CanCreateReminder boolean
        |> field "responsible" _.Responsible (nullable ActorCodecs.actorRef)
        |> field "nextReminderDate" _.NextReminderDate (nullable calendarDate)
        |> field
            "nextReminderTiming"
            _.NextReminderTiming
            (VocabularyCodec.create NextReminderTiming.vocabulary)
        |> field "basis" _.Basis workDateBasis
        |> build
        |> named "CaseWorkView"

    let private partySummary =
        Vocabulary.all PartyRole.vocabulary
        |> List.map (fun role ->
            role, PartyRole.token role, true, list PartyContent.MaximumCurrent partyName)
        |> fieldMapWithPresence

    let private facts =
        let identifier =
            parsed Identifier.parse Identifier.format (boundedText 1 Identifier.MaximumCharacters)

        (record (fun parties policyNumber insurerClaimReference incidentDate incidentCountry ->
            {
                CaseSummaryFacts.Parties = parties
                PolicyNumber = policyNumber
                InsurerClaimReference = insurerClaimReference
                IncidentDate = incidentDate
                IncidentCountry = incidentCountry
            }))
        |> field "parties" (fun (facts: CaseSummaryFacts) -> facts.Parties) partySummary
        |> field "policyNumber" _.PolicyNumber (nullable identifier)
        |> field "insurerClaimReference" _.InsurerClaimReference (nullable identifier)
        |> field "incidentDate" _.IncidentDate (nullable calendarDate)
        |> field "incidentCountry" _.IncidentCountry (nullable countryCode)

    let private grouping =
        (record (fun registered received closed days outcome ->
            {
                CaseReportGroupingFacts.RegisteredOn = registered
                ReceivedOn = received
                ClosedOn = closed
                DaysOpen = days
                Outcome = outcome
            }))
        |> field "registeredOn" _.RegisteredOn calendarDate
        |> field "receivedOn" _.ReceivedOn (nullable calendarDate)
        |> field "closedOn" _.ClosedOn (nullable calendarDate)
        |> field "daysOpen" _.DaysOpen (integer -3652058L 3652058L |> map int int64)
        |> field "outcome" _.Outcome (nullable (VocabularyCodec.create ClosureOutcome.vocabulary))
        |> build
        |> named "CaseReportGroupingFacts"

    let private contribution =
        (record (fun currency claimed payable net ->
            if claimed = None && payable = None && net = None then
                Error "A currency contribution requires an amount."
            else
                Ok
                    {
                        CaseCurrencyContribution.Currency = currency
                        Claimed = claimed
                        Payable = payable
                        NetPaid = net
                    }))
        |> field "currency" _.Currency currencyCode
        |> field "claimed" _.Claimed (nullable (decimalTotal false))
        |> field "payable" _.Payable (nullable (decimalTotal false))
        |> field "netPaid" _.NetPaid (nullable (decimalTotal true))
        |> buildResult Problem.rejected
        |> named "CaseCurrencyContribution"

    let private contributions =
        list CodeVocabularies.currencies.Length contribution
        |> interpret
            (fun path items ->
                if
                    items |> List.pairwise |> List.forall (fun (a, b) -> a.Currency < b.Currency)
                then
                    Ok items
                else
                    Error
                        {
                            Path = path
                            Reason =
                                ProblemReason.Rejected
                                    "Contribution currencies must be in strict order."
                        })
            id

    let private caseNextReminder =
        (record (fun id action due timing ->
            {
                CaseNextReminder.ReminderId = id
                Action = action
                Due = due
                Timing = timing
            })
        : Fields<CaseNextReminder, _>)
        |> field "reminderId" _.ReminderId reminderId
        |> field "action" _.Action reminderAction
        |> field "due" _.Due calendarDate
        |> field
            "timing"
            _.Timing
            (VocabularyCodec.select
                ((<>) NextReminderTiming.Unscheduled)
                NextReminderTiming.vocabulary)
        |> build
        |> named "CaseNextReminder"

    let caseSummary =
        (record
            (fun
                id
                reference
                revision
                workRevision
                canAssign
                changedAt
                state
                headline
                attention
                next
                responsible
                pending
                stages
                money
                reportGrouping
                paymentCount
                latestTransferDate ->
                {
                    CaseSummary.CaseId = id
                    Reference = reference
                    Revision = revision
                    WorkRevision = workRevision
                    CanAssign = canAssign
                    ChangedAt = changedAt
                    State = state
                    Headline = headline
                    Attention = attention
                    NextReminder = next
                    Responsible = responsible
                    PendingReminders = pending
                    Stages = stages
                    Contributions = money
                    Grouping = reportGrouping
                    PaymentCount = paymentCount
                    LatestTransferDate = latestTransferDate
                })
        : Fields<CaseSummary, _>)
        |> field "caseId" _.CaseId caseId
        |> field "caseReference" _.Reference caseReference
        |> field "revision" _.Revision positiveRevision
        |> field "workRevision" _.WorkRevision revision
        |> field "canAssign" _.CanAssign boolean
        |> field "changedAt" _.ChangedAt instant
        |> field "state" _.State (CaseStateCodecs.state "CaseSummaryState" facts)
        |> field "headline" _.Headline (VocabularyCodec.create CaseHeadline.vocabulary)
        |> field
            "attention"
            _.Attention
            (list CaseAttention.all.Length (VocabularyCodec.create CaseAttention.vocabulary))
        |> field "nextReminder" _.NextReminder (nullable caseNextReminder)
        |> field "responsible" _.Responsible (nullable ActorCodecs.actorRef)
        |> field "pendingReminders" _.PendingReminders (integer 0L SafeInteger.Maximum)
        |> field "stages" _.Stages (nullable CaseStageCodecs.outline)
        |> field "contributions" _.Contributions contributions
        |> field "grouping" _.Grouping grouping
        |> field "paymentCount" _.PaymentCount (integer 0L SafeInteger.Maximum)
        |> field "latestTransferDate" _.LatestTransferDate (nullable calendarDate)
        |> build
        |> named "CaseSummary"
