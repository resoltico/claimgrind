namespace ClaimGrind.Presentation

open System.Globalization
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ScreenEntries

module DisclosureTrailScreen =
    let private identifier format value =
        value |> format |> PresentedValue.Identifier

    let private exportField render value (item: RecordedDisclosure) =
        item.Event.Export |> Option.map value |> optional render

    let private selection (value: DisclosureExportSelection) =
        [
            $"filtered={string value.Filtered |> fun flag -> flag.ToLowerInvariant()}"
            $"paged={string value.Paged |> fun flag -> flag.ToLowerInvariant()}"
            yield! value.Order |> Option.map (CaseListOrder.token >> (+) "order=") |> Option.toList
            yield!
                value.Grouping
                |> Option.map (Vocabulary.token CaseGrouping.vocabulary >> (+) "grouping=")
                |> Option.toList
        ]
        |> String.concat "\n"
        |> PresentedValue.Narrative

    let private pageField render get (item: RecordedDisclosure) =
        item.Event.Page |> Option.map get |> optional render

    let private subjects format values =
        values |> List.map format |> String.concat "\n" |> PresentedValue.Narrative

    let private columns accounts cases =
        [
            column
                "recordedAt"
                "label.recordedAt"
                Prominence.Primary
                false
                (fun (item: RecordedDisclosure) -> PresentedValue.Instant item.RecordedAt)
            column "actorId" "label.account" Prominence.Primary false (fun item ->
                Map.tryFind item.Event.ActorId accounts
                |> Option.map PresentedValue.Actor
                |> Option.defaultWith (fun () -> identifier ActorId.format item.Event.ActorId))
            column "kind" "input.disclosureKind.label" Prominence.Primary false (fun item ->
                code DisclosureKind.vocabulary item.Event.Kind)
            column "caseId" "subject.CASE.label" Prominence.Secondary false (fun item ->
                optional
                    (fun id ->
                        Map.tryFind id cases
                        |> Option.map (identifier CaseReference.format)
                        |> Option.defaultWith (fun () -> identifier CaseId.format id))
                    item.Event.CaseId)
            column "attachmentId" "field.attachmentId.label" Prominence.Secondary false (fun item ->
                optional (identifier AttachmentId.format) item.Event.AttachmentId)
            column "outcome" "label.disclosureOutcome" Prominence.Secondary false (fun item ->
                code DisclosureOutcome.vocabulary item.Event.Outcome)
            column
                "rowCount"
                "label.disclosureRowCount"
                Prominence.Secondary
                false
                (pageField (int64 >> PresentedValue.Count) _.RowCount)
            column
                "cases"
                "label.disclosedCases"
                Prominence.Secondary
                false
                (pageField (List.length >> int64 >> PresentedValue.Count) _.Cases)
            column
                "people"
                "label.disclosedPeople"
                Prominence.Secondary
                false
                (pageField (List.length >> int64 >> PresentedValue.Count) _.People)
            column
                "exportQuery"
                "label.disclosureExportQuery"
                Prominence.Secondary
                false
                (exportField (DisclosureExportQuery.token >> PresentedValue.Identifier) _.Query)
            column
                "exportSelection"
                "label.disclosureExportSelection"
                Prominence.Secondary
                false
                (exportField selection _.Selection)
            column
                "exportRowCount"
                "label.disclosureExportRowCount"
                Prominence.Secondary
                false
                (exportField (int64 >> PresentedValue.Count) _.RowCount)
        ]

    let view (value: DisclosureTrailPage) =
        let accounts =
            value.ActingAccounts
            |> List.map (fun account -> account.ActorId, account)
            |> Map.ofList

        let cases =
            value.ReadableCases
            |> List.map (fun item -> item.CaseId, item.CaseReference)
            |> Map.ofList

        let columns = columns accounts cases

        let detail =
            [
                column "actorId" "input.actorId.label" Prominence.Detail false (fun item ->
                    identifier ActorId.format item.Event.ActorId)
                column "caseId" "input.caseId.label" Prominence.Detail false (fun item ->
                    optional (identifier CaseId.format) item.Event.CaseId)
                yield!
                    columns
                    |> List.filter (fun column ->
                        match column.Key with
                        | "attachmentId"
                        | "exportQuery"
                        | "exportSelection"
                        | "exportRowCount" -> true
                        | _ -> false)
            ]

        let disclosed item =
            [
                match item.Event.Page with
                | Some page ->
                    if not page.Cases.IsEmpty then
                        yield
                            ScreenEntries.value
                                "cases"
                                "label.disclosedCases"
                                Prominence.Detail
                                (subjects CaseId.format page.Cases)

                    if not page.People.IsEmpty then
                        yield
                            ScreenEntries.value
                                "people"
                                "label.disclosedPeople"
                                Prominence.Detail
                                (subjects ActorId.format page.People)
                | None -> ()
            ]

        let describe item =
            let fields =
                entries detail item
                |> List.filter (fun entry ->
                    match entry.Value with
                    | PresentedValue.Absent _ -> false
                    | _ -> true)

            Some
                {
                    Summary = None
                    Highlights = []
                    Sections = [ section "label.technicalDetails" (fields @ disclosed item) ]
                }

        let rows =
            table
                (fun (item: RecordedDisclosure) -> item.Id.ToString(CultureInfo.InvariantCulture))
                describe
                columns
                value.Items

        Screen.create
            [
                region RegionRole.Results None (RegionContent.Table rows)
                |> withEmpty "empty.disclosureTrail"
            ]

    let document (value: DisclosureTrailPage) =
        HumanDocument.listPage value.Basis (view value) value.NextCursor
