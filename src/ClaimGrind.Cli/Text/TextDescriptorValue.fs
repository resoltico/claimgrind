namespace ClaimGrind.Cli

open System
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

/// Text escaping and locale formatting are interface responsibilities; every value kind is explicit.
module internal TextDescriptorValue =
    let private code (rendering: RenderingContext) vocabulary token =
        let key = PresentationKeys.code vocabulary token

        if vocabulary = "country" then
            ReplyTextFormat.country rendering token
            |> Some
            |> ReplyTextFormat.displayed rendering
        elif vocabulary = "currency" then
            ReplyTextFormat.displayed rendering (Some token)
        else
            ReplyTextFormat.label rendering key

    let private codes (rendering: RenderingContext) vocabulary =
        function
        | [] -> "—"
        | tokens -> tokens |> List.map (code rendering vocabulary) |> ReplyTextFormat.list rendering

    let private text (rendering: RenderingContext) value =
        ReplyTextFormat.displayed rendering (Some value)

    // This exhaustive semantic-value table keeps every renderer case visible without a fallback.
    let renderIn timeZone (rendering: RenderingContext) =
        function
        | PresentedValue.Money value ->
            ReplyTextFormat.moneyWithScale rendering value.Value value.DisplayScale
        | PresentedValue.MoneyTotal value ->
            ReplyTextFormat.moneyTotalWithScale
                rendering
                value.Currency
                value.Value
                value.DisplayScale
        // Dates and instants can contain direction marks from the declared display pattern.
        | PresentedValue.Date value -> ReplyTextFormat.date rendering value
        | PresentedValue.DateWithCode(value, (vocabulary, token)) ->
            String.concat
                " · "
                [ ReplyTextFormat.date rendering value; code rendering vocabulary token ]
        | PresentedValue.Instant value -> ReplyTextFormat.instantIn rendering timeZone value
        | PresentedValue.PreciseInstant value ->
            ReplyTextFormat.instantWithSeconds rendering timeZone value
        | PresentedValue.Party value -> PartyName.format value |> text rendering
        | PresentedValue.PartyNames value
        | PresentedValue.Text value -> text rendering value
        | PresentedValue.Narrative value -> ReplyTextFormat.narrative rendering (Some value)
        | PresentedValue.Message key -> ReplyTextFormat.label rendering key
        | PresentedValue.Code(vocabulary, token) -> code rendering vocabulary token
        | PresentedValue.Codes(vocabulary, tokens) -> codes rendering vocabulary tokens
        | PresentedValue.Actor value -> ReplyTextFormat.actorName rendering value |> text rendering
        | PresentedValue.State(value, detail) ->
            let state = ReplyTextFormat.term rendering CaseHeadline.vocabulary value

            match detail with
            | None -> state
            | Some(vocabulary, token) ->
                MessageCatalogs.render
                    rendering.Language
                    "headline.withDetail"
                    (Map.ofList [ "state", state; "detail", code rendering vocabulary token ])
        | PresentedValue.Count value -> ReplyTextFormat.number rendering value
        | PresentedValue.Reference value -> CaseReference.format value |> text rendering
        | PresentedValue.Identifier value -> text rendering value
        | PresentedValue.Absent reason -> ReplyTextFormat.label rendering reason
        | PresentedValue.AbsentBalance currency ->
            MessageCatalogs.render
                rendering.Language
                PresentedValue.absentBalanceMessageId
                (Map.ofList [ "currency", Currency.format currency ])

    let render (rendering: RenderingContext) value = renderIn "UTC" rendering value

    let argument (rendering: RenderingContext) =
        function
        | PresentedValue.Codes(vocabulary, tokens) ->
            tokens
            |> List.map (code rendering vocabulary)
            |> ReplyTextFormat.disjunction rendering
        | value -> render rendering value

    /// Tables keep admitted paragraph breaks visible as data inside a single cell.
    let cellIn timeZone (rendering: RenderingContext) =
        function
        | PresentedValue.Narrative value -> ReplyTextFormat.displayed rendering (Some value)
        | value -> renderIn timeZone rendering value

    let cell (rendering: RenderingContext) value = cellIn "UTC" rendering value

    let entry (rendering: RenderingContext) (entry: Entry) =
        ReplyTextFormat.line rendering entry.LabelId (render rendering entry.Value)

    let private entriesWith renderValue (rendering: RenderingContext) (values: Entry list) =
        let labels =
            values |> List.map (fun entry -> ReplyTextFormat.label rendering entry.LabelId)

        let width = TerminalCells.width
        let maximum = labels |> List.map width |> List.fold max 0

        List.map2
            (fun label entry ->
                label
                + ":"
                + String(' ', maximum - width label + 1)
                + TerminalCells.hang (maximum + 2) (renderValue entry.Value))
            labels
            values

    let entriesIn timeZone rendering values =
        entriesWith (renderIn timeZone rendering) rendering values

    let entries (rendering: RenderingContext) values = entriesIn "UTC" rendering values

    /// A section without entries shows its declared empty message, or nothing.
    let private sectionsWith renderEntries (rendering: RenderingContext) values =
        values
        |> List.collect (fun (section: Section) ->
            let title =
                if
                    section.Entries |> List.exists (fun entry -> entry.LabelId = section.TitleId)
                then
                    []
                else
                    [ ReplyTextFormat.label rendering section.TitleId ]

            match section.Entries, section.EmptyMessageId with
            | [], None -> []
            | [], Some empty -> title @ [ ReplyTextFormat.label rendering empty ]
            | entries, _ -> title @ renderEntries entries)

    let sectionsIn timeZone rendering values =
        sectionsWith (entriesIn timeZone rendering) rendering values

    let inlineSectionsIn timeZone rendering values =
        let renderValue = renderIn timeZone rendering >> TerminalText.oneLine
        sectionsWith (entriesWith renderValue rendering) rendering values

    let sections (rendering: RenderingContext) values = sectionsIn "UTC" rendering values
