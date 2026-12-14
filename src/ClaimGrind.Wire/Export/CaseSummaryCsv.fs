namespace ClaimGrind.Wire.Export

open System.Globalization
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

module CaseSummaryCsv =
    let header =
        Csv.row
            [
                "group"
                "casesInGroup"
                "currency"
                "claimed"
                "claimedCases"
                "payable"
                "payableCases"
                "netPaid"
                "netPaidCases"
            ]

    let private count (value: int64) =
        value.ToString(CultureInfo.InvariantCulture)

    let private money (value: CurrencyTotal option) =
        match value with
        | Some value -> [ CsvValue.ExactTotal value.Amount; CsvValue.Text(count value.Cases) ]
        | None -> [ CsvValue.Text ""; CsvValue.Text "" ]

    let rowCount summary =
        CaseWorklistSummary.rows summary |> List.length

    let chunks summary =
        CaseWorklistSummary.rows summary
        |> Seq.map (fun (group, amount) ->
            let labels =
                [
                    group.Group |> Option.map CaseGroupKey.token |> Option.defaultValue "ALL_CASES"
                    count group.Count
                    amount |> Option.map (_.Currency >> Currency.format) |> Option.defaultValue ""
                ]
                |> List.map CsvValue.Text

            labels
            @ money (amount |> Option.bind _.Claimed)
            @ money (amount |> Option.bind _.Payable)
            @ money (amount |> Option.bind _.NetPaid)
            |> Csv.typedRow)

    let rows summary =
        chunks summary |> Seq.toArray |> Array.concat
