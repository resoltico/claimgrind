namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain

open System

type CaseSummaryFacts =
    {
        Parties: Map<PartyRole, PartyName list>
        PolicyNumber: Identifier option
        InsurerClaimReference: Identifier option
        IncidentDate: CalendarDate option
        IncidentCountry: CountryCode option
    }

type CaseReportGroupingFacts =
    {
        RegisteredOn: CalendarDate
        ReceivedOn: CalendarDate option
        ClosedOn: CalendarDate option
        DaysOpen: int
        Outcome: ClosureOutcome option
    }

type CaseCurrencyContribution =
    {
        Currency: Currency
        Claimed: DecimalTotal option
        Payable: DecimalTotal option
        NetPaid: DecimalTotal option
    }

type CaseNextReminder =
    {
        ReminderId: ReminderId
        Action: ReminderAction
        Due: CalendarDate
        Timing: NextReminderTiming
    }

type CaseSummary =
    {
        CaseId: CaseId
        Reference: CaseReference
        Revision: Revision
        WorkRevision: Revision
        CanAssign: bool
        ChangedAt: DateTimeOffset
        State: CaseState<CaseSummaryFacts>
        Headline: CaseHeadline
        Attention: CaseAttention list
        Stages: CaseStageOutline option
        NextReminder: CaseNextReminder option
        Responsible: ActorRef option
        PendingReminders: int64
        Contributions: CaseCurrencyContribution list
        Grouping: CaseReportGroupingFacts
        PaymentCount: int64
        LatestTransferDate: CalendarDate option
    }

type CaseRef =
    {
        CaseId: CaseId
        CaseReference: CaseReference
    }

type ExactCaseReference =
    {
        CaseId: CaseId
        CaseReference: CaseReference
    }

type CaseSummaryPage =
    {
        Order: CaseListOrder
        Basis: WorkDateBasis
        Items: CaseSummary list
        Offers: InstallationOffer list
        NextCursor: string option
        /// The list changed, as `ListTraversal` defines it. Always false on a first page.
        ListChanged: bool
        ExactReference: ExactCaseReference option
        WrongReferenceCheckDigits: bool
        AuthorizedScopeEmpty: bool
        ViewCounts: CaseViewCount list
    }

type AssigneePage =
    {
        CaseId: CaseId
        WorkRevision: Revision
        Basis: WorkDateBasis
        Items: ActorRef list
        NextCursor: string option
    }

type PartyChoice =
    {
        PartyId: PartyId
        Name: PartyName option
        Role: PartyRole
    }

type PartyChoicePage =
    {
        Basis: WorkDateBasis
        Items: PartyChoice list
        NextCursor: string option
    }
