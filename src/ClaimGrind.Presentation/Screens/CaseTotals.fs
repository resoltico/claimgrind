namespace ClaimGrind.Presentation

open System
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ScreenEntries

module CaseTotalsScreen =
    let private groupValue =
        function
        | CaseGroupKey.Month month -> PresentedValue.Identifier(CaseMonth.format month)
        | CaseGroupKey.Outcome outcome -> code ClosureOutcome.vocabulary outcome
        | CaseGroupKey.Responsible account -> PresentedValue.Actor account
        | CaseGroupKey.DaysOpen band -> code DaysOpenBand.vocabulary band
        | CaseGroupKey.Missing group -> code MissingCaseGroup.vocabulary group

    let private amount (currency: CaseCurrencyTotals option) select =
        currency
        |> Option.bind (fun totals ->
            select totals
            |> Option.map (fun total -> PresentedValue.moneyTotal totals.Currency total.Amount))
        |> Option.defaultValue (PresentedValue.Absent "label.notRecorded")

    let private count (item: CurrencyTotal option) =
        item
        |> Option.map _.Cases
        |> Option.map PresentedValue.Count
        |> Option.defaultValue (PresentedValue.Absent "label.notRecorded")

    type private PresentedCurrency =
        {
            Key: string
            Totals: CaseCurrencyTotals option
        }

    let private currency (row: PresentedCurrency) =
        row.Totals
        |> Option.map (fun totals ->
            PresentedValue.Code("currency", Currency.format totals.Currency))
        |> Option.defaultValue (PresentedValue.Absent "label.notRecorded")

    let private results empty (groups: CaseSummaryGroup list) =
        let currencies group =
            let groupKey =
                group.Group |> Option.map CaseGroupKey.token |> Option.defaultValue ""

            CaseSummaryGroup.currencyRows group
            |> List.map (fun currency ->
                let currencyKey =
                    currency
                    |> Option.map (_.Currency >> Currency.format)
                    |> Option.defaultValue ""

                {
                    Key = groupKey + ":" + currencyKey
                    Totals = currency
                })

        let rows, rowGroups =
            groups
            |> List.map (fun group ->
                let rows = currencies group

                let heading =
                    group.Group
                    |> Option.map (fun key ->
                        {
                            Title = groupValue key
                            Count = group.Count
                            CountKind = "cases"
                            RowKeys = List.map _.Key rows
                        })

                rows, heading)
            |> List.unzip

        let columns =
            [
                column "currency" "label.reportingCurrency" Prominence.Primary false currency
                column "claimed" "field.claimedAmount.label" Prominence.Secondary true (fun row ->
                    amount row.Totals _.Claimed)
                column
                    "claimedCases"
                    "label.claimedCases"
                    Prominence.Secondary
                    false
                    (_.Totals >> Option.bind _.Claimed >> count)
                column "payable" "field.payableAmount.label" Prominence.Secondary true (fun row ->
                    amount row.Totals _.Payable)
                column
                    "payableCases"
                    "label.payableCases"
                    Prominence.Secondary
                    false
                    (_.Totals >> Option.bind _.Payable >> count)
                column "netPaid" "label.netPaid" Prominence.Secondary true (fun row ->
                    amount row.Totals _.NetPaid)
                column
                    "netPaidCases"
                    "label.netPaidCases"
                    Prominence.Secondary
                    false
                    (_.Totals >> Option.bind _.NetPaid >> count)
            ]

        region
            RegionRole.Results
            (Some "label.summaryGroups")
            (RegionContent.Table
                { table _.Key (fun _ -> None) columns (List.concat rows) with
                    Groups = List.choose id rowGroups
                })
        |> withEmpty empty

    let view (reply: CaseWorklistSummary) =
        Screen.create
            [
                region
                    RegionRole.Notice
                    None
                    (RegionContent.Notice
                        [
                            {
                                MessageId = "notice.summaryCurrentFacts"
                                Reason = None
                                Arguments = Map.empty
                                Tone = NoticeTone.Info
                            }
                        ])
                entryRegion
                    RegionRole.Totals
                    None
                    [
                        value
                            "total"
                            "label.cases"
                            Prominence.Primary
                            (PresentedValue.Count reply.Counts.Total)
                    ]
                let empty =
                    if reply.AuthorizedScopeEmpty then
                        "label.noCasesInScope"
                    else
                        "empty.caseGroups"

                let groups = if reply.Counts.Total = 0L then [] else reply.Groups
                results empty groups
            ]

    let document (value: CaseWorklistSummary) =
        HumanDocument.listPage value.Basis (view value) value.NextCursor
