namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain

open System.Numerics

type ValueCount<'value> = { Value: 'value; Count: int64 }

type CurrencyTotal = { Amount: DecimalTotal; Cases: int64 }

type CaseCountGroup =
    {
        Responsibility: CaseAssignment option
        NextReminderTiming: NextReminderTiming
        Lifecycle: Lifecycle
        Status: CaseStatus option
        Progress: CaseProgress option
        Count: int64
    }

type CaseWorklistCounts =
    {
        Assignment: ValueCount<CaseAssignment> list
        NextReminderTiming: ValueCount<NextReminderTiming> list
        Total: int64
        Lifecycles: ValueCount<Lifecycle> list
        Statuses: ValueCount<CaseStatus> list
        Progress: ValueCount<CaseProgress> list
    }

[<RequireQualifiedAccess>]
type CaseGroupKey =
    | Month of CaseMonth
    | Outcome of ClosureOutcome
    | Responsible of ActorRef
    | DaysOpen of DaysOpenBand
    | Missing of MissingCaseGroup

module CaseGroupKey =
    let token =
        function
        | CaseGroupKey.Month month -> CaseMonth.format month
        | CaseGroupKey.Outcome outcome -> Vocabulary.token ClosureOutcome.vocabulary outcome
        | CaseGroupKey.Responsible account -> ActorId.format account.ActorId
        | CaseGroupKey.DaysOpen band -> Vocabulary.token DaysOpenBand.vocabulary band
        | CaseGroupKey.Missing group -> Vocabulary.token MissingCaseGroup.vocabulary group

type CaseCurrencyTotals =
    {
        Currency: Currency
        Claimed: CurrencyTotal option
        Payable: CurrencyTotal option
        NetPaid: CurrencyTotal option
    }

type CaseSummaryGroup =
    {
        Group: CaseGroupKey option
        Count: int64
        Currencies: CaseCurrencyTotals list
    }

module CaseSummaryGroup =
    let currencyRows group =
        if group.Currencies.IsEmpty then
            [ None ]
        else
            List.map Some group.Currencies

type CaseWorklistSummary =
    {
        Basis: WorkDateBasis
        Counts: CaseWorklistCounts
        AuthorizedScopeEmpty: bool
        GroupBy: CaseGrouping option
        Groups: CaseSummaryGroup list
        NextCursor: string option
    }

module CaseWorklistSummary =
    let rows summary =
        summary.Groups
        |> List.collect (fun group ->
            CaseSummaryGroup.currencyRows group |> List.map (fun totals -> group, totals))

module CaseWorklistCounts =
    let private counts values select (groups: CaseCountGroup list) =
        values
        |> List.map (fun value ->
            {
                ValueCount.Value = value
                Count =
                    groups
                    |> List.sumBy (fun group ->
                        if select group = Some value then group.Count else 0L)
            })

    let fromGroups (groups: CaseCountGroup list) =
        let total = groups |> List.sumBy (fun group -> BigInteger group.Count)

        if
            total > BigInteger Sequence.Maximum
            || groups |> List.exists (fun group -> group.Count < 0L)
        then
            Error "Invalid case count group."
        else
            Ok
                {
                    Assignment =
                        counts (Vocabulary.all CaseAssignment.vocabulary) _.Responsibility groups
                    NextReminderTiming =
                        counts
                            (Vocabulary.all NextReminderTiming.vocabulary)
                            (fun group -> Some group.NextReminderTiming)
                            groups
                    Total = int64 total
                    Lifecycles =
                        counts
                            (Vocabulary.all Lifecycle.vocabulary)
                            (fun group -> Some group.Lifecycle)
                            groups
                    Statuses = counts (Vocabulary.all CaseStatus.vocabulary) _.Status groups
                    Progress = counts (Vocabulary.all CaseProgress.vocabulary) _.Progress groups
                }
