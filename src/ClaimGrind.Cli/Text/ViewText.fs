namespace ClaimGrind.Cli

open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

module internal ViewText =
    let private message (rendering: RenderingContext) (message: PresentedMessage) =
        message.Arguments
        |> Map.map (fun _ value -> TextDescriptorValue.argument rendering value)
        |> MessageCatalogs.render rendering.Language message.MessageId

    let private renderWithHeader
        timeZone
        showEmpty
        includeHeader
        includeDetails
        options
        rendering
        showTableHeader
        (screen: Screen)
        =
        let text = TextDescriptorValue.renderIn timeZone rendering
        let sections = TextDescriptorValue.sectionsIn timeZone rendering
        let label = ReplyTextFormat.label rendering
        let format = MessageCatalogs.render rendering.Language

        let countText = ReplyTextFormat.sectionCount rendering

        let groupHeading (group: RegionRowGroup) =
            let count = countText group.CountKind group.Count

            format
                (PluralCategory.messageId rendering.Language "label.rowGroupWithCount" group.Count)
                (Map.ofList [ "group", text group.Title; "count", count ])

        let table position empty (table: RegionTable) =
            let definitions =
                table.Columns
                |> List.mapi (fun index column ->
                    {
                        EntryDefinition.Key = column.Key
                        LabelId = column.LabelId
                        Prominence = column.Prominence
                        IsMoney = column.IsMoney
                        Read = fun row -> List.item index row
                    })

            let joins =
                table.Columns
                |> List.choose (fun column ->
                    Column.textJoin column |> Option.map (fun anchor -> column.Key, anchor))
                |> Map.ofList

            let displayed =
                table.Columns
                |> List.indexed
                |> List.choose (fun (index, column) ->
                    if column.Prominence = Prominence.Detail then
                        None
                    else
                        Some(column.Key, (index, column.LabelId)))
                |> Map.ofList

            let uniqueSection (row: RegionRow) (section: Section) =
                let entries =
                    section.Entries
                    |> List.filter (fun entry ->
                        match Map.tryFind entry.Key displayed with
                        | Some(index, caption) ->
                            caption <> entry.LabelId || List.item index row.Values <> entry.Value
                        | None -> true)

                if entries.IsEmpty && section.EmptyMessageId.IsNone then
                    None
                else
                    Some { section with Entries = entries }

            let rowSections =
                if options.IsTerminal then
                    sections
                else
                    TextDescriptorValue.inlineSectionsIn timeZone rendering

            let detailLines (row: RegionRow) =
                match row.Detail with
                | None -> []
                | Some detail ->
                    (detail.Summary |> Option.map (message rendering) |> Option.toList)
                    @ rowSections detail.Highlights
                    @ (if includeDetails then
                           detail.Sections |> List.choose (uniqueSection row) |> rowSections
                       else
                           [])

            let details =
                table.Rows |> List.map (fun row -> row.Key, detailLines row) |> Map.ofList

            let hasDetails = details |> Map.exists (fun _ lines -> not lines.IsEmpty)

            let plan =
                if options.IsTerminal && includeDetails && hasDetails then
                    TextTable.planRecordsIn
                else
                    TextTable.planIn

            let widths, header, render =
                plan timeZone rendering options joins definitions (table.Rows |> List.map _.Values)

            let inlineDetails = not options.IsTerminal && hasDetails

            let header =
                if inlineDetails then
                    header + "  " + label "label.details"
                else
                    header

            let rows (values: RegionRow list) =
                values
                |> List.mapi (fun index row ->
                    let extra = details[row.Key]

                    let lines =
                        if inlineDetails then
                            let detail = extra |> String.concat " · " |> TerminalText.oneLine
                            [ String.concat "  " (render row.Values @ [ detail ]) |> _.TrimEnd() ]
                        else
                            render row.Values @ extra

                    if header = "" && index > 0 then "" :: lines else lines)
                |> List.concat

            (if table.Meter.IsSome then sections table.Sections else [])
            @ (table.Meter
               |> Option.map (fun meter -> message rendering meter.Description)
               |> Option.toList)
            @ (if
                   showTableHeader position (widths, header)
                   && header <> ""
                   && not table.Rows.IsEmpty
               then
                   [ header ]
               else
                   [])
            @ (if table.Rows.IsEmpty then
                   empty
               elif table.Groups.IsEmpty then
                   (if header = "" && not includeHeader && not table.Rows.IsEmpty then
                        [ "" ]
                    else
                        [])
                   @ rows table.Rows
               else
                   table.Groups
                   |> List.collect (fun group ->
                       let selected =
                           group.RowKeys
                           |> List.map (fun key ->
                               table.Rows |> List.find (fun row -> row.Key = key))

                       [ groupHeading group ]
                       @ (if header = "" then [ "" ] else [])
                       @ rows selected))
            @ (if table.Meter.IsNone then sections table.Sections else [])

        let render position region =
            let heading =
                if includeHeader then
                    region.TitleId
                    |> Option.filter (fun title ->
                        match region.Content with
                        | RegionContent.Table table ->
                            table.Sections
                            |> List.collect _.Entries
                            |> List.exists (fun entry -> label entry.LabelId = label title)
                            |> not
                        | _ -> true)
                    |> Option.map label
                    |> Option.toList
                else
                    []

            let count =
                if includeHeader then
                    region.Count
                    |> Option.filter (fun value -> value.Quantity > 0L)
                    |> Option.map (fun value -> countText value.CountKind value.Quantity)
                    |> Option.toList
                else
                    []

            let body =
                match region.Content with
                | RegionContent.Entries entries ->
                    if includeHeader || (includeDetails && region.Role = RegionRole.Details) then
                        TextDescriptorValue.entriesIn timeZone rendering entries
                    else
                        []
                | RegionContent.Table data when
                    region.EmptyId.IsSome
                    && data.Rows.IsEmpty
                    && data.Sections.IsEmpty
                    && data.Meter.IsNone
                    ->
                    []
                | RegionContent.Table data ->
                    let empty =
                        if showEmpty then
                            region.EmptyId |> Option.map label |> Option.toList
                        else
                            []

                    table position empty data
                | RegionContent.Stages data ->
                    data.Steps
                    |> List.map (fun step ->
                        let title =
                            Vocabulary.messageKey CaseStageKind.vocabulary step.Stage "label"
                            |> label

                        let details =
                            [
                                yield!
                                    step.Date
                                    |> Option.map (PresentedValue.Date >> text)
                                    |> Option.toList
                                yield! step.StageValue |> Option.map text |> Option.toList
                            ]

                        (if step.Reached then "[x] " else "[ ] ")
                        + title
                        + (if details.IsEmpty then
                               ""
                           else
                               ": " + String.concat " · " details))
                | RegionContent.Codes(vocabulary, tokens) ->
                    if tokens.IsEmpty then
                        []
                    else
                        [
                            tokens
                            |> List.map (fun token -> text (PresentedValue.Code(vocabulary, token)))
                            |> ReplyTextFormat.list rendering
                        ]
                | RegionContent.Notice notices ->
                    notices
                    |> List.collect (fun notice ->
                        [ format notice.MessageId (Map.map (fun _ -> text) notice.Arguments) ]
                        @ (notice.Reason |> Option.map text |> Option.toList))
                | RegionContent.Timeline entries ->
                    entries
                    |> List.collect (fun entry ->
                        [
                            message rendering entry.Summary
                            yield! entry.Target |> Option.map text |> Option.toList
                            text entry.Who + " · " + text (PresentedValue.Instant entry.When)
                        ]
                        @ sections entry.Highlights
                        @ (if entry.ChangedFields.IsEmpty then
                               []
                           else
                               [
                                   entry.ChangedFields
                                   |> List.map label
                                   |> ReplyTextFormat.list rendering
                               ])
                        @ (if includeDetails then
                               (entry.Changes
                                |> List.collect (fun change ->
                                    [
                                        label change.LabelId
                                        label "label.before" + ": " + text change.Before
                                        label "label.after" + ": " + text change.After
                                    ]))
                               @ sections entry.Details
                           else
                               []))

            if body.IsEmpty then
                if includeHeader && showEmpty then
                    count @ (region.EmptyId |> Option.map label |> Option.toList)
                else
                    []
            else
                heading @ count @ body

        screen.Regions
        |> List.indexed
        |> List.collect (fun (position, region) ->
            if
                includeDetails
                || (region.Role <> RegionRole.Details && region.Role <> RegionRole.ViewCounts)
            then
                render position region
            else
                [])

    let renderWithDetails includeDetails options (rendering: RenderingContext) screen =
        renderWithHeader "UTC" true true includeDetails options rendering (fun _ _ -> true) screen

    let renderRowsWithDetails includeDetails options (rendering: RenderingContext) screen =
        renderWithHeader "UTC" true false includeDetails options rendering (fun _ _ -> false) screen

    let renderWith options (rendering: RenderingContext) screen =
        renderWithDetails false options rendering screen

    let renderRowsWith options (rendering: RenderingContext) screen =
        renderRowsWithDetails false options rendering screen

    let renderSelected includeDetails (rendering: RenderingContext) screen =
        renderWithDetails includeDetails (TextTable.environment ()) rendering screen

    /// Renders instants in the supplied installation zone instead of UTC.
    let renderSelectedIn timeZone includeDetails (rendering: RenderingContext) screen =
        renderWithHeader
            timeZone
            true
            true
            includeDetails
            (TextTable.environment ())
            rendering
            (fun _ _ -> true)
            screen

    let render (rendering: RenderingContext) screen = renderSelected false rendering screen

    let private renderDocumentCore
        showEmpty
        options
        includeHeader
        includeDetails
        rendering
        showTableHeader
        (document: HumanDocument)
        =
        let zone =
            match document.Basis with
            | ObservationBasis.Snapshot basis -> basis.TimeZoneId
            | ObservationBasis.Unavailable -> "UTC"

        let screen =
            document.Screen.Regions
            |> List.filter (fun region -> region.Role <> RegionRole.Context)
            |> fun regions -> Screen.withRegions regions document.Screen

        let body =
            renderWithHeader
                zone
                showEmpty
                includeHeader
                includeDetails
                options
                rendering
                showTableHeader
                screen

        let recommendation =
            screen.Regions
            |> List.filter (fun region -> region.Role = RegionRole.Recommendation)
            |> List.collect _.Actions
            |> List.truncate 1

        let actions =
            if rendering.IncludeActions then
                let lines key actions links =
                    ((actions |> List.collect (ControlHints.commandLines rendering))
                     @ (links |> List.map ControlHints.link))
                    |> List.map (fun line -> line, key)

                let numbered index actions link =
                    lines (string (index + 1)) actions (Option.toList link)

                let onDocument = lines "1" document.Actions (document.Links |> List.map _.Link)

                let onScreen =
                    screen.Regions
                    |> List.collect (fun region ->
                        let rows =
                            match region.Content with
                            | RegionContent.Table table ->
                                table.Rows
                                |> List.mapi (fun index row ->
                                    let key =
                                        row.Values
                                        |> List.tryPick (function
                                            | PresentedValue.Reference reference ->
                                                Some(CaseReference.format reference)
                                            | _ -> None)
                                        |> Option.defaultValue (string (index + 1))

                                    lines key row.Actions (Option.toList row.Link))
                                |> List.concat
                            | RegionContent.Timeline entries ->
                                entries
                                |> List.mapi (fun index row -> numbered index row.Actions row.Link)
                                |> List.concat
                            | RegionContent.Stages stages ->
                                stages.Steps
                                |> List.mapi (fun index row -> numbered index row.Actions row.Link)
                                |> List.concat
                            | _ -> []

                        lines "1" region.Actions (Option.toList region.Link) @ rows)

                onScreen @ onDocument
                |> List.distinctBy fst
                |> List.map (fun (line, key) -> line + " # " + key)
            else
                recommendation |> List.collect (ControlHints.action rendering)

        let observation =
            match document.Subject, document.Basis with
            | (DocumentSubject.List | DocumentSubject.Person _), ObservationBasis.Snapshot basis when
                not (
                    screen.Regions
                    |> List.exists (fun region ->
                        match region.Content with
                        | RegionContent.Entries entries ->
                            entries |> List.exists (fun entry -> entry.Key = "observedAt")
                        | _ -> false)
                )
                ->
                [
                    [
                        ReplyTextFormat.line
                            rendering
                            "label.businessDate"
                            (ReplyTextFormat.calendarDate rendering basis.BusinessDate)
                        ReplyTextFormat.line rendering "label.timeZone" basis.TimeZoneId
                        ReplyTextFormat.line
                            rendering
                            "label.observedAt"
                            (ReplyTextFormat.instantIn rendering zone basis.ObservedAt)
                    ]
                    |> String.concat " · "
                ]
            | _ -> []

        body @ actions @ observation

    let renderDocumentPage options includeHeader includeDetails rendering showTableHeader document =
        renderDocumentCore
            true
            options
            includeHeader
            includeDetails
            rendering
            showTableHeader
            document

    let renderActionableRefusal includeDetails rendering document =
        renderDocumentCore
            false
            (TextTable.environment ())
            true
            includeDetails
            rendering
            (fun _ _ -> true)
            document

    let renderDocument includeDetails (rendering: RenderingContext) document =
        renderDocumentPage
            (TextTable.environment ())
            true
            includeDetails
            rendering
            (fun _ _ -> true)
            document
