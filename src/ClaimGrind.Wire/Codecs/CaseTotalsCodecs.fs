namespace ClaimGrind.Wire

open ClaimGrind.ValueFormat
open ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json

module CaseTotalsCodecs =
    open Codec

    let total = ResponseScalars.decimalTotal false
    let signedTotal = ResponseScalars.decimalTotal true

    let private currency =
        ResponseScalars.currency
        |> interpret
            (fun path raw ->
                Currency.parse raw
                |> Result.mapError (fun _ ->
                    {
                        Path = path
                        Reason = ProblemReason.Rejected "Invalid currency."
                    }))
            Currency.format

    let private currencyTotal signed =
        (record (fun amount cases ->
            {
                CurrencyTotal.Amount = amount
                Cases = cases
            })
        : Fields<CurrencyTotal, _>)
        |> field "amount" _.Amount (if signed then signedTotal else total)
        |> field "cases" _.Cases (integer 0L SafeInteger.Maximum)
        |> build
        |> named (if signed then "CurrencyNetTotal" else "CurrencyTotal")

    let private count name vocabulary =
        (record (fun value count ->
            {
                ValueCount.Value = value
                Count = count
            })
        : Fields<ValueCount<_>, _>)
        |> field "value" _.Value (VocabularyCodec.create vocabulary)
        |> field "count" _.Count (integer 0L JsonValue.MaximumInteger)
        |> build
        |> named name

    let private counts =
        (record (fun total lifecycles statuses progress assignment due ->
            {
                CaseWorklistCounts.Assignment = assignment
                NextReminderTiming = due
                Total = total
                Lifecycles = lifecycles
                Statuses = statuses
                Progress = progress
            })
        : Fields<CaseWorklistCounts, _>)
        |> field "total" _.Total (integer 0L JsonValue.MaximumInteger)
        |> field
            "lifecycle"
            _.Lifecycles
            (list Lifecycle.all.Length (count "LifecycleCount" Lifecycle.vocabulary))
        |> field
            "status"
            _.Statuses
            (list
                (Vocabulary.all CaseStatus.vocabulary).Length
                (count "StatusCount" CaseStatus.vocabulary))
        |> field
            "progress"
            _.Progress
            (list
                (Vocabulary.all CaseProgress.vocabulary).Length
                (count "ProgressCount" CaseProgress.vocabulary))
        |> field
            "assignment"
            _.Assignment
            (list
                (Vocabulary.all CaseAssignment.vocabulary).Length
                (count "AssignmentCount" CaseAssignment.vocabulary))
        |> field
            "nextReminderTiming"
            _.NextReminderTiming
            (list
                (Vocabulary.all NextReminderTiming.vocabulary).Length
                (count "NextReminderTimingCount" NextReminderTiming.vocabulary))
        |> build
        |> named "CaseWorklistCounts"

    let private month =
        boundedText 7 7
        |> interpret
            (fun path raw ->
                CaseMonth.parse raw
                |> Result.mapError (fun _ ->
                    {
                        Path = path
                        Reason = ProblemReason.Rejected "Expected a calendar month."
                    }))
            CaseMonth.format

    let private key =
        tagged
            "CaseGroupKey"
            [
                variant
                    "MONTH"
                    CaseGroupKey.Month
                    (function
                    | CaseGroupKey.Month value -> Some value
                    | _ -> None)
                    (record id |> field "value" id month)
                variant
                    "OUTCOME"
                    CaseGroupKey.Outcome
                    (function
                    | CaseGroupKey.Outcome value -> Some value
                    | _ -> None)
                    (record id
                     |> field "value" id (VocabularyCodec.create ClosureOutcome.vocabulary))
                variant
                    "RESPONSIBLE"
                    CaseGroupKey.Responsible
                    (function
                    | CaseGroupKey.Responsible value -> Some value
                    | _ -> None)
                    (record id |> field "value" id ActorCodecs.actorRef)
                variant
                    "DAYS_OPEN"
                    CaseGroupKey.DaysOpen
                    (function
                    | CaseGroupKey.DaysOpen value -> Some value
                    | _ -> None)
                    (record id |> field "value" id (VocabularyCodec.create DaysOpenBand.vocabulary))
                variant
                    "MISSING"
                    CaseGroupKey.Missing
                    (function
                    | CaseGroupKey.Missing value -> Some value
                    | _ -> None)
                    (record id
                     |> field "value" id (VocabularyCodec.create MissingCaseGroup.vocabulary))
            ]

    let private currencies =
        (record (fun currency claimed payable netPaid ->
            {
                CaseCurrencyTotals.Currency = currency
                Claimed = claimed
                Payable = payable
                NetPaid = netPaid
            })
        : Fields<CaseCurrencyTotals, _>)
        |> field "currency" _.Currency currency
        |> field "claimed" _.Claimed (nullable (currencyTotal false))
        |> field "payable" _.Payable (nullable (currencyTotal false))
        |> field "netPaid" _.NetPaid (nullable (currencyTotal true))
        |> build
        |> named "CaseCurrencyTotals"

    let private group =
        (record (fun group count totals ->
            {
                CaseSummaryGroup.Group = group
                Count = count
                Currencies = totals
            })
        : Fields<CaseSummaryGroup, _>)
        |> field "group" _.Group (nullable key)
        |> field "count" _.Count (integer 0L JsonValue.MaximumInteger)
        |> field "currencies" _.Currencies (list Paging.MaximumPageSize currencies)
        |> build
        |> named "CaseSummaryGroup"

    let summary =
        (record (fun counts basis scopeEmpty groupBy groups cursor ->
            {
                CaseWorklistSummary.Basis = basis
                Counts = counts
                AuthorizedScopeEmpty = scopeEmpty
                GroupBy = groupBy
                Groups = groups
                NextCursor = cursor
            })
        : Fields<CaseWorklistSummary, _>)
        |> field "counts" _.Counts counts
        |> field "basis" _.Basis ResponseScalars.workDateBasis
        |> field "authorizedScopeEmpty" _.AuthorizedScopeEmpty boolean
        |> optionalField "groupBy" _.GroupBy (VocabularyCodec.create CaseGrouping.vocabulary)
        |> field "groups" _.Groups (list Paging.MaximumPageSize group)
        |> field
            "nextCursor"
            _.NextCursor
            (nullable (boundedText 1 Paging.MaximumCaseCursorCharacters))
        |> build
        |> named "CaseWorklistSummary"
