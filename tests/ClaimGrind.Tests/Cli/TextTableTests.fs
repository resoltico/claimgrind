module ClaimGrind.Tests.TextTableTests

open System.IO
open System.Text
open System.Text.Json
open Expecto
open ClaimGrind.Json
open ClaimGrind.Wire
open ClaimGrind.Domain
open ClaimGrind.Presentation
open ClaimGrind.Cli
open ClaimGrind.TestSupport

let private column key label prominence index : EntryDefinition<PresentedValue list> =
    {
        Key = key
        LabelId = label
        Prominence = prominence
        IsMoney = key = "money"
        Read = List.item index
    }

let private options width bold =
    {
        TextTableOptions.Width = width
        BoldHeader = bold
        IsTerminal = true
    }

[<Tests>]
let tests =
    testList
        "typed text table layout"
        [
            testCase
                "redirected tables keep long values and their details on one line per record"
                (fun () ->
                    let names =
                        [
                            "first " + String.replicate 130 "x"
                            "second " + String.replicate 130 "y"
                        ]

                    let column key caption =
                        {
                            Column.Key = key
                            LabelId = caption
                            Prominence = Prominence.Primary
                            IsMoney = false
                            Joins = None
                            TextJoins = None
                        }

                    let identityColumn = column "attachmentId" "field.attachmentId.label"

                    let rows =
                        names
                        |> List.mapi (fun index name ->
                            let identifier = PresentedValue.Identifier("ID-" + string index)

                            {
                                RegionRow.Key = string index
                                Values = [ PresentedValue.Text name; identifier ]
                                Choice = None
                                Detail =
                                    Some
                                        {
                                            Summary = None
                                            Highlights = []
                                            Sections =
                                                [
                                                    ScreenEntries.section
                                                        "label.technicalDetails"
                                                        [
                                                            ScreenEntries.value
                                                                identityColumn.Key
                                                                identityColumn.LabelId
                                                                Prominence.Detail
                                                                identifier
                                                            ScreenEntries.value
                                                                "note"
                                                                "field.reason.label"
                                                                Prominence.Detail
                                                                (PresentedValue.Narrative
                                                                    "line one\nline two")
                                                        ]
                                                ]
                                        }
                                Link = None
                                Actions = []
                                Transfers = []
                                Recommended = None
                                Prominence = None
                            })

                    let screen =
                        Screen.create
                            [
                                ScreenEntries.region
                                    RegionRole.Results
                                    None
                                    (RegionContent.Table
                                        {
                                            Columns =
                                                [
                                                    column
                                                        "attachmentName"
                                                        "field.attachmentName.label"
                                                    identityColumn
                                                ]
                                            Rows = rows
                                            Groups = []
                                            Sections = []
                                            Meter = None
                                        })
                            ]

                    let render details =
                        ViewText.renderWithDetails
                            details
                            { options 24 false with
                                IsTerminal = false
                            }
                            (RenderingContext.forLanguage "en")
                            screen
                        |> String.concat "\n"
                        |> fun text -> text.Split '\n' |> Array.toList

                    let plain = render false
                    let detailed = render true

                    Expect.hasLength
                        plain
                        3
                        "One heading and two complete records despite the small width"

                    Expect.hasLength detailed 3 "Details stay on their respective record lines"
                    Expect.isFalse (plain.Head.Contains "Details") "Details are opt-in"
                    Expect.stringContains detailed.Head "Details" "The extra column has a heading"

                    List.zip names detailed.Tail
                    |> List.iteri (fun index (name, line) ->
                        let identifier = "ID-" + string index
                        Expect.stringContains line name "The full attachment name survives"

                        Expect.stringContains
                            line
                            "line one\\u{000A}line two"
                            "A narrative break stays visible as data"

                        Expect.stringContains line identifier "The ID is preserved"

                        Expect.equal
                            (line.IndexOf identifier)
                            (line.LastIndexOf identifier)
                            "An ID already in the table is not duplicated"))
            testCase "long text and compound headers fit without clipping" (fun () ->
                let columns =
                    [
                        column "references" "label.externalReferences" Prominence.Primary 0
                        column "claimants" "label.claimants" Prominence.Secondary 1
                    ]

                let values =
                    [
                        [
                            PresentedValue.Identifier "POL-2026-1007"
                            PresentedValue.Text "María-José Carreño Quiñones"
                        ]
                    ]

                let header, rows =
                    TextTable.page
                        (RenderingContext.forLanguage "en")
                        (options 31 false)
                        columns
                        values

                Expect.stringContains header "Claimants" "The secondary label is retained"
                Expect.stringContains header "\ninsurer claim" "The compound label wraps"

                Expect.stringContains
                    (String.concat "\n" (rows values))
                    "Quiñones"
                    "The name survives"

                Expect.isFalse ((String.concat "\n" (rows values)).Contains '…') "No ellipsis")
            testCase "a wide table does not clip a long free-text value" (fun () ->
                let columns = [ column "name" "label.claimants" Prominence.Primary 0 ]

                Expect.equal
                    (TextTable.rows
                        (RenderingContext.forLanguage "en")
                        (options 80 false)
                        columns
                        [ [ PresentedValue.Text "María-José Carreño Quiñones" ] ])
                    [ "María-José Carreño Quiñones" ]
                    "The former 24-cell limit did not retain the name")
            testCase "case state joins share the web fixture" (fun () ->
                let columns =
                    [
                        column "state" "label.overview" Prominence.Primary 0
                        column "action" "field.reminderAction.label" Prominence.Secondary 1
                        column "due" "field.reminderDueDate.label" Prominence.Secondary 2
                        column "attention" "label.attention" Prominence.Primary 3
                    ]

                let joins = Map.ofList [ "action", "state"; "due", "state"; "attention", "state" ]

                let fixture =
                    Path.Combine(RepositoryRoot.find (), "tests/fixtures/joined-case-rows.json")

                use document = JsonDocument.Parse(File.ReadAllText fixture)

                let rows =
                    [
                        for row in document.RootElement.EnumerateArray() do
                            [
                                for value in (row.GetProperty "values").EnumerateArray() do
                                    match
                                        Codec.decode
                                            4096
                                            PresentedValueCodecs.value
                                            (Encoding.UTF8.GetBytes(value.GetRawText()))
                                    with
                                    | Ok decoded -> decoded
                                    | Error problem ->
                                        failtestf "Invalid joined fixture: %A" problem
                            ]
                    ]

                let _, render =
                    TextTable.pageIn
                        "UTC"
                        (RenderingContext.forLanguage "en")
                        (options 100 false)
                        joins
                        columns
                        rows

                Expect.equal
                    (render rows)
                    [
                        "Undecided, No pending reminder, Unassigned"
                        "Undecided, Overdue deadline"
                        "Call claimant"
                        "24 Nov 2026"
                    ]
                    "State and attention share one line, absent joins disappear, and action and date follow")
            testCase "case list keeps six columns at the compact boundary" (fun () ->
                let columns =
                    [
                        column "reference" "field.caseReference.label" Prominence.Primary 0
                        column "state" "label.overview" Prominence.Primary 1
                        column "claimants" "label.claimants" Prominence.Primary 2
                        column "policy" "label.externalReferences" Prominence.Secondary 3
                        column "money" "field.claimedAmount.label" Prominence.Secondary 4
                        column "responsible" "field.responsibleActor.label" Prominence.Secondary 5
                        column "attention" "label.attention" Prominence.Secondary 6
                        column "due" "field.reminderDueDate.label" Prominence.Secondary 7
                    ]

                let reference = "CC-0H4B-DMXA-X636-RC69-41"

                let secondReference = "CC-6ZWC-NJFG-4TWN-0AK9-91"

                let row reference attention due =
                    [
                        PresentedValue.Reference(DomainInputs.reference reference)
                        PresentedValue.State(CaseHeadline.Undecided, None)
                        PresentedValue.Text "Дмитрий Шостакович"
                        PresentedValue.Identifier "POL-2026-1028"
                        PresentedValue.money (DomainInputs.money "999999999999999999" "JPY")
                        PresentedValue.Text "Evaluation owner"
                        PresentedValue.Codes("attention", attention)
                        due
                    ]

                let values =
                    [
                        row
                            reference
                            [ "NO_PENDING_REMINDER"; "UNASSIGNED" ]
                            (PresentedValue.Absent "label.notRecorded")
                        row
                            secondReference
                            [ "DEADLINE_OVERDUE" ]
                            (PresentedValue.Date(DomainInputs.date "2026-11-20"))
                    ]

                let joins = Map.ofList [ "attention", "state"; "due", "state" ]

                for language in [ "en"; "de"; "ja"; "ar" ] do
                    let page width =
                        TextTable.pageIn
                            "UTC"
                            (RenderingContext.forLanguage language)
                            (options width false)
                            joins
                            columns
                            values

                    let width, header, render =
                        [ 60..160 ]
                        |> List.tryPick (fun width ->
                            let header, render = page width

                            if header.Contains '|' then
                                Some(width, header, render)
                            else
                                None)
                        |> Option.defaultWith (fun () ->
                            failtestf "The case list never enters a compact grid in %s" language)

                    let previous, _ = page (width - 1)
                    Expect.equal previous "" "One cell less requires complete records"
                    let lines = render values

                    Expect.isTrue
                        ((header.Split '\n' |> Array.toList) @ lines
                         |> List.forall (fun line -> TextTable.width line <= width))
                        "Every physical line fits the declared width"

                    let cells = lines |> List.map (fun line -> line.Split '|')

                    Expect.isTrue
                        (cells |> List.forall (fun line -> line.Length = 6))
                        "Every row line has six cells"

                    let cell index =
                        cells.Head[index].Trim().Trim([| '\u200e'; '\u2068'; '\u2069' |])

                    Expect.equal (cell 0) reference "The reference stays whole"

                    Expect.equal (cell 3) "POL-2026-1028" "The policy identifier stays whole"

                    let amount =
                        if language = "de" then
                            "999.999.999.999.999.999 JPY"
                        else
                            "999,999,999,999,999,999 JPY"

                    Expect.equal (cell 4) amount "The huge JPY amount stays on one line"

                    if language = "de" then
                        let letters (value: string) =
                            System.String.Concat(
                                value |> Seq.filter (System.Char.IsWhiteSpace >> not)
                            )

                        Expect.equal
                            (header.Split '\n'
                             |> Array.head
                             |> fun line -> line.Split '|'
                             |> Array.item 2
                             |> _.Trim())
                            "Anspruchsteller"
                            "The complete compound header fits on one physical line"

                        let secondRow =
                            cells |> List.findIndex (fun fields -> fields[0] = secondReference)

                        let firstState =
                            cells
                            |> List.take secondRow
                            |> List.map (fun line -> letters line[1])
                            |> String.concat ""

                        Expect.equal
                            firstState
                            "OhneEntscheidung,KeinenächsteWiedervorlage,Nichtzugewiesen"
                            "The compact joined list preserves its localized phrases, order and punctuation"

                        let secondState =
                            cells |> List.skip secondRow |> List.map (fun line -> line[1].Trim())

                        Expect.contains secondState "20.11.2026" "The joined date stays whole")
            testCase "reminders keep whole headings and fall back when narrow" (fun () ->
                let columns =
                    [
                        column "due" "field.reminderDueDate.label" Prominence.Primary 0
                        column "action" "field.reminderAction.label" Prominence.Primary 1
                        column "reference" "field.caseReference.label" Prominence.Primary 2
                        column "claimants" "label.claimants" Prominence.Secondary 3
                        column "kind" "field.kind.label" Prominence.Secondary 4
                        column "responsible" "field.responsibleActor.label" Prominence.Secondary 5
                    ]

                let values =
                    [
                        [
                            PresentedValue.Date(DomainInputs.date "2026-11-20")
                            PresentedValue.Text "Reply deadline"
                            PresentedValue.Reference(
                                DomainInputs.reference "CC-0H4B-DMXA-X636-RC69-41"
                            )
                            PresentedValue.Text "Дмитрий Шостакович"
                            PresentedValue.Code("reminderKind", "FOLLOW_UP")
                            PresentedValue.Text "Evaluation owner"
                        ]
                    ]

                for language in [ "en"; "de"; "ja"; "ar" ] do
                    let rendering = RenderingContext.forLanguage language

                    let heading, rows = TextTable.page rendering (options 140 false) columns values

                    Expect.isNonEmpty
                        heading
                        $"The reminder queue retains its heading in {language}"

                    Expect.isTrue
                        (rows values |> List.forall (fun line -> TextTable.width line <= 140))
                        "Reminder lines fit the budget"

                    let narrowWidth = if language = "de" then 80 else 60

                    let records, rows =
                        TextTable.page rendering (options narrowWidth false) columns values

                    Expect.equal records "" "The same reminder still falls back at 60"

                    Expect.contains
                        (rows values)
                        "  CC-0H4B-DMXA-X636-RC69-41"
                        "Records keep the complete reference under its label")
            testCase "German summary retains the 29-cell JPY total at 110 cells" (fun () ->
                let money key label index =
                    { column key label Prominence.Secondary index with
                        IsMoney = true
                    }

                let total currency amount =
                    let currency =
                        Currency.parse currency
                        |> Result.defaultWith (fun error -> failtestf "%A" error)

                    let amount =
                        DecimalTotal.parse amount
                        |> Result.defaultWith (fun error -> failtestf "%A" error)

                    PresentedValue.moneyTotal currency amount

                let columns =
                    [
                        column "currency" "label.reportingCurrency" Prominence.Primary 0
                        money "claimed" "field.claimedAmount.label" 1
                        column "claimedCases" "label.claimedCases" Prominence.Secondary 2
                        money "payable" "field.payableAmount.label" 3
                        column "payableCases" "label.payableCases" Prominence.Secondary 4
                        money "netPaid" "label.netPaid" 5
                        column "netPaidCases" "label.netPaidCases" Prominence.Secondary 6
                    ]

                let values =
                    [
                        [
                            PresentedValue.Code("currency", "JPY")
                            total "JPY" "6000000000000116244"
                            PresentedValue.Count 12L
                            total "JPY" "54000"
                            PresentedValue.Count 3L
                            total "JPY" "32400"
                            PresentedValue.Count 3L
                        ]
                        [
                            PresentedValue.Code("currency", "KWD")
                            total "KWD" "123799.500"
                            PresentedValue.Count 6L
                            total "KWD" "42000.000"
                            PresentedValue.Count 3L
                            total "KWD" "25200.000"
                            PresentedValue.Count 3L
                        ]
                    ]

                let heading, rows =
                    TextTable.page
                        (RenderingContext.forLanguage "de")
                        (options 110 false)
                        columns
                        values

                Expect.isTrue (heading.Contains '|') "The summary switches to the compact grid"
                let rendered = rows values

                Expect.isTrue
                    ((heading.Split '\n' |> Array.toList) @ rendered
                     |> List.forall (fun line -> TextTable.width line <= 110))
                    "Header and currency lines fit the budget"

                Expect.stringContains
                    rendered.Head
                    "6.000.000.000.000.116.244 JPY"
                    "The amount renders whole")
            testCase "CJK labels can wrap between graphemes" (fun () ->
                let columns =
                    [ column "references" "label.externalReferences" Prominence.Primary 0 ]

                let header, _ =
                    TextTable.page (RenderingContext.forLanguage "ja") (options 8 false) columns []

                Expect.equal
                    (header.Replace("\n", ""))
                    "保険証券番号と保険会社の請求参照番号"
                    "The whole source label remains"

                Expect.isTrue (header.Contains '\n') "The label wraps")
            testCase "secondary identifiers remain copyable" (fun () ->
                let columns = [ column "id" "label.before" Prominence.Secondary 0 ]
                let id = "abcdefghijklmnopqrstuvwxyz0123456789"
                let values = [ [ PresentedValue.Identifier id ] ]

                let header, rows =
                    TextTable.page
                        (RenderingContext.forLanguage "en")
                        (options 24 false)
                        columns
                        values

                Expect.equal header "" "A secondary identifier also sets the minimum width"

                Expect.equal
                    (rows values)
                    [ "Before"; "  " + id ]
                    "The complete ID appears below its label")
            testCase "records separate rows even when rendered as a batch" (fun () ->
                let columns = [ column "one" "label.before" Prominence.Primary 0 ]
                let values = [ [ PresentedValue.Text "ONE" ]; [ PresentedValue.Text "TWO" ] ]

                Expect.equal
                    (TextTable.rows
                        (RenderingContext.forLanguage "en")
                        (options 1 false)
                        columns
                        values)
                    [ "Before"; "  ONE"; ""; "Before"; "  TWO" ]
                    "Each record has an indented value and is separated by a blank line")
            testCase "table hides details and records retain every field" (fun () ->
                let columns =
                    [
                        column "primary" "label.action" Prominence.Primary 0
                        column "detail" "label.before" Prominence.Detail 1
                        column "secondary" "label.after" Prominence.Secondary 2
                    ]

                let values =
                    [
                        [
                            PresentedValue.Text "PRIMARY"
                            PresentedValue.Text "DETAIL"
                            PresentedValue.Text "SECOND"
                        ]
                    ]

                Expect.equal
                    (TextTable.rows
                        (RenderingContext.forLanguage "en")
                        (options 20 false)
                        columns
                        values)
                    [ "PRIMARY  SECOND" ]
                    "Detail goes first while Secondary still fits"

                Expect.equal
                    (TextTable.rows
                        (RenderingContext.forLanguage "en")
                        (options 12 false)
                        columns
                        values)
                    [ "Task"; "  PRIMARY"; "Before"; "  DETAIL"; "After"; "  SECOND" ]
                    "Records preserve Primary, Detail and Secondary values")
            testCase "all equally prominent columns survive a narrow terminal" (fun () ->
                let columns =
                    [
                        column "primary" "label.action" Prominence.Primary 0
                        column "first" "label.before" Prominence.Secondary 1
                        column "last" "label.after" Prominence.Secondary 2
                    ]

                let values =
                    [
                        [
                            PresentedValue.Text "PRIMARY"
                            PresentedValue.Text "FIRST"
                            PresentedValue.Text "LAST"
                        ]
                    ]

                let rendering = RenderingContext.forLanguage "en"

                Expect.equal
                    (TextTable.rows rendering (options 20 false) columns values)
                    [ "PRIMARY|FIRST |LAST" ]
                    "Compact columns retain all three cells"

                Expect.equal
                    (TextTable.rows rendering (options 19 false) columns values)
                    [ "Task"; "  PRIMARY"; "Before"; "  FIRST"; "After"; "  LAST" ]
                    "Records preserve both secondary values in declaration order")
            testCase "money is aligned by typed value rather than string shape" (fun () ->
                let columns = [ column "money" "field.claimedAmount.label" Prominence.Primary 0 ]

                let rows =
                    TextTable.rows
                        (RenderingContext.forLanguage "en")
                        (options 50 false)
                        columns
                        [
                            [ PresentedValue.money (DomainInputs.money "1" "EUR") ]
                            [ PresentedValue.money (DomainInputs.money "1000" "EUR") ]
                        ]

                Expect.equal
                    rows
                    [ "    1.00 EUR"; "1,000.00 EUR" ]
                    "A money cell aligns to the width of its visible column"

                Expect.equal
                    (TextTable.rows
                        (RenderingContext.forLanguage "en")
                        (options 50 false)
                        columns
                        [ [ PresentedValue.Text "1.00 EUR" ] ])
                    [ "1.00"; "EUR" ]
                    "Text still wraps at whitespace in a column marked for money")
            testCase "monetary precision is never truncated when a table cannot fit" (fun () ->
                let columns = [ column "money" "field.claimedAmount.label" Prominence.Primary 0 ]

                let value = PresentedValue.money (DomainInputs.money "999999999999999999.99" "EUR")

                let output =
                    TextTable.rows
                        (RenderingContext.forLanguage "en")
                        (options 5 false)
                        columns
                        [ [ value ] ]

                Expect.equal
                    output
                    [ "Claimed amount"; "  999,999,999,999,999,999.99 EUR" ]
                    "Narrow cards preserve every monetary digit for terminal wrapping"

                let wide =
                    TextTable.rows
                        (RenderingContext.forLanguage "en")
                        (options 50 false)
                        columns
                        [ [ value ] ]

                Expect.equal
                    wide
                    [ "999,999,999,999,999,999.99 EUR" ]
                    "The column reserves the actual width of the complete amount")
            testCase
                "redirected Arabic payment identities stay complete at 32 and 100 columns"
                (fun () ->
                    let paymentId = "01a1dffe-778b-7000-8000-000000000003"

                    let columns =
                        [
                            column "payment" "field.paymentId.label" Prominence.Primary 0
                            column "money" "field.paidAmount.label" Prominence.Primary 1
                        ]

                    let values =
                        [
                            [
                                PresentedValue.Identifier paymentId
                                PresentedValue.money (DomainInputs.money "25" "EUR")
                            ]
                        ]

                    for width in [ 32; 100 ] do
                        let heading, rows =
                            TextTable.page
                                (RenderingContext.forLanguage "ar")
                                (options width false)
                                columns
                                values

                        let text = String.concat "\n" (heading :: rows values)

                        Expect.stringContains
                            text
                            paymentId
                            "The former payment ID is copyable in full"

                        Expect.stringContains text "EUR" "The money unit survives"

                        Expect.isFalse
                            (text.Contains(char 27))
                            "Redirected text has no ANSI escape")
            testCase "joined values share their anchor in tables and records" (fun () ->
                let columns =
                    [
                        column "anchor" "label.before" Prominence.Primary 0
                        column "joined" "label.action" Prominence.Secondary 1
                        column "next" "label.after" Prominence.Secondary 2
                    ]

                let joins = Map.ofList [ "joined", "anchor" ]

                let values =
                    [
                        [
                            PresentedValue.Text "FIRST"
                            PresentedValue.Text "JOINED"
                            PresentedValue.Text "LAST"
                        ]
                    ]

                let header, table =
                    TextTable.pageIn
                        "UTC"
                        (RenderingContext.forLanguage "en")
                        (options 40 false)
                        joins
                        columns
                        values

                Expect.equal header "Before  After" "Only visible anchor labels become headers"

                Expect.equal
                    (table values)
                    [ "FIRST   LAST"; "JOINED" ]
                    "The joined value occupies the anchor's next line"

                let header, records =
                    TextTable.pageIn
                        "UTC"
                        (RenderingContext.forLanguage "en")
                        (options 8 false)
                        joins
                        columns
                        values

                Expect.equal header "" "A narrow layout has no truncated table header"

                Expect.equal
                    (records values)
                    [ "Before"; "  FIRST"; "  JOINED"; "After"; "  LAST" ]
                    "The record supplies one label for both joined values")
            testCase "header styling is an explicit boundary policy" (fun () ->
                let columns = [ column "action" "label.action" Prominence.Primary 0 ]

                Expect.equal
                    (TextTable.header
                        (RenderingContext.forLanguage "en")
                        (options 30 false)
                        columns)
                    "Task"
                    "Redirected and NO_COLOR output has no ANSI style"

                Expect.equal
                    (TextTable.header (RenderingContext.forLanguage "en") (options 30 true) columns)
                    "\u001b[1mTask\u001b[0m"
                    "Only the permitted header receives trusted ANSI")
            testCase "RTL cells stay isolated in terminal headers and rows" (fun () ->
                let columns =
                    [
                        column "before" "label.before" Prominence.Primary 0
                        column "after" "label.after" Prominence.Secondary 1
                    ]

                let values = [ [ PresentedValue.Text "زيد"; PresentedValue.Text "سلم" ] ]
                let render = RenderingContext.forLanguage "ar"

                let header, rows =
                    TextTable.page
                        render
                        { options 7 false with
                            IsTerminal = true
                        }
                        columns
                        values

                Expect.equal
                    header
                    "\u200e\u2068قبل\u2069|\u2068بعد\u2069"
                    "Logical column order begins with LRM"

                Expect.equal
                    (rows values)
                    [ "\u200e\u2068زيد\u2069|\u2068سلم\u2069" ]
                    "Each cell has its own direction"

                let redirected, rows =
                    TextTable.page
                        render
                        { options 7 false with
                            IsTerminal = false
                        }
                        columns
                        values

                Expect.equal redirected "قبل  بعد" "Redirected headers are unwrapped and unstyled"

                Expect.equal
                    (rows values)
                    [ "زيد  سلم" ]
                    "Redirected rows stay on one line without bidi markers"

                let bold =
                    { options 7 true with
                        IsTerminal = true
                    }

                let styled, _ = TextTable.page render bold columns values

                Expect.equal
                    styled
                    "\u200e\u001b[1m\u2068قبل\u2069|\u2068بعد\u2069\u001b[0m"
                    "LRM precedes even trusted header styling"

                let narrow =
                    { options 4 false with
                        IsTerminal = true
                    }

                let _, records = TextTable.page render narrow columns values

                Expect.equal
                    (records values)
                    [ "قبل"; "  زيد"; "بعد"; "  سلم" ]
                    "Record output has no table framing")
            testCase "mixed RTL terminal lines isolate content and leave padding outside" (fun () ->
                let columns =
                    [
                        column "before" "label.before" Prominence.Primary 0
                        column "after" "label.after" Prominence.Secondary 1
                    ]

                let values =
                    [
                        [ PresentedValue.Text "علي"; PresentedValue.Identifier "A-12" ]
                        [ PresentedValue.Text "Ann"; PresentedValue.Identifier "B-34" ]
                    ]

                let header, rows =
                    TextTable.page
                        (RenderingContext.forLanguage "en")
                        { options 12 false with
                            IsTerminal = true
                        }
                        columns
                        values

                Expect.equal header "Before|After" "The English header keeps its bytes"

                Expect.equal
                    (rows values)
                    [ "\u200e\u2068علي\u2069   |\u2068A-12\u2069"; "Ann   |B-34" ]
                    "The divider stays in cell seven and the all-LTR row has no marks"

                Expect.equal
                    (TextTable.width (rows values).Head)
                    11
                    "The framing occupies zero terminal cells"

                let source =
                    [ [ PresentedValue.Text "علي\u2068"; PresentedValue.Identifier "A-12" ] ]

                let _, escaped =
                    TextTable.page
                        (RenderingContext.forLanguage "en")
                        { options 100 false with
                            IsTerminal = true
                        }
                        columns
                        source

                let body = (escaped source).Head
                Expect.stringContains body "\\u{2068}" "The input isolate is visibly escaped"

                Expect.equal
                    (body |> Seq.filter ((=) '\u2068') |> Seq.length)
                    2
                    "Only the renderer introduces literal isolates")
            testCase "narrow layouts retain every primary field as a labelled card" (fun () ->
                let columns =
                    [
                        column "one" "label.before" Prominence.Primary 0
                        column "two" "label.after" Prominence.Primary 1
                    ]

                let output =
                    TextTable.rows
                        (RenderingContext.forLanguage "en")
                        (options 5 false)
                        columns
                        [ [ PresentedValue.Text "ONE"; PresentedValue.Text "TWO" ] ]

                Expect.equal
                    output
                    [ "Before"; "  ONE"; "After"; "  TWO" ]
                    "Primary values survive the card fallback"

                Expect.isFalse
                    (output |> List.exists (fun line -> line.Contains '…'))
                    "The record layout preserves complete labels and values")
        ]


[<Tests>]
let terminalCells =
    testList
        "terminal cell width"
        [
            testCase
                "CJK emoji and combining clusters use independently known cell counts"
                (fun () ->
                    for text, expected in
                        [
                            "山田太郎🚗", 10
                            "山", 2
                            "🚗", 2
                            "👩‍👩‍👦", 2
                            "👍🏽", 2
                            "🇱🇻", 2
                            "1️⃣", 2
                            "ā", 1
                            "عادل", 4
                        ] do
                        Expect.equal
                            (TextTable.width text)
                            expected
                            "Cell counts are literal expectations, not self-measurement")
            testCase "German reminder captions stay whole at the compact boundary" (fun () ->
                let columns =
                    [
                        column "due" "field.reminderDueDate.label" Prominence.Primary 0
                        column "owner" "field.responsibleActor.label" Prominence.Secondary 1
                    ]

                let values =
                    [
                        [
                            PresentedValue.Identifier "POL-2026-1014"
                            PresentedValue.Text "Evaluation owner"
                        ]
                    ]

                let page size =
                    TextTable.page
                        (RenderingContext.forLanguage "de")
                        (options size false)
                        columns
                        values

                let header, render = page 27

                Expect.equal
                    header
                    "Fälligkeitsdatum|Zuständige\n                |Person"
                    "The compact grid fits whole words"

                Expect.equal
                    (render values)
                    [ "POL-2026-1014   |Evaluation"; "                |owner" ]
                    "No value splits inside a word"

                let header, render = page 26
                Expect.equal header "" "The records begin below the whole-word minimum"

                Expect.equal
                    (render values)
                    [
                        "Fälligkeitsdatum"
                        "  POL-2026-1014"
                        "Zuständige Person"
                        "  Evaluation owner"
                    ]
                    "All values survive fallback")
            testCase "Japanese punctuation and names retain their legal breaks" (fun () ->
                let columns = [ column "name" "label.claimants" Prominence.Primary 0 ]

                let party =
                    PartyName.parse "山田 太郎"
                    |> Result.defaultWith (fun error -> failtestf "%A" error)

                let render width rows =
                    let heading, render =
                        TextTable.page
                            (RenderingContext.forLanguage "ja")
                            (options width false)
                            columns
                            rows

                    heading, render rows

                let caption = [ [ PresentedValue.Text "「リマインダー、次" ] ]

                Expect.equal
                    (render 16 caption)
                    ("請求者", [ "「リマインダー、"; "次" ])
                    "Brackets and the ideographic comma attach to the whole katakana run"

                Expect.equal
                    (render 15 caption)
                    ("", [ "請求者"; "  「リマインダー、次" ])
                    "A katakana run that cannot fit sends the table to records"

                Expect.equal
                    (render
                        6
                        [ [ PresentedValue.Party party ]; [ PresentedValue.PartyNames "山田; 山田" ] ])
                    ("請求者", [ "山田"; "太郎"; "山田;"; "山田" ])
                    "Names split at the space and after the separator")
            testCase "a long name uses its hyphens before grapheme breaks" (fun () ->
                let columns = [ column "name" "label.before" Prominence.Primary 0 ]
                let name = "Hohenzollern-Sigmaringen-Braunfels"

                let party =
                    PartyName.parse name |> Result.defaultWith (fun error -> failtestf "%A" error)

                let rows = [ [ PresentedValue.Party party ] ]

                let _, render =
                    TextTable.page
                        (RenderingContext.forLanguage "en")
                        (options 13 false)
                        columns
                        rows

                Expect.equal
                    (render rows)
                    [ "Hohenzollern-"; "Sigmaringen-"; "Braunfels" ]
                    "The long token needs only its existing hyphens")
            testCase "preferred breaks distinguish hyphens from other punctuation" (fun () ->
                for mode in
                    [
                        TerminalLineBreak.Mode.Caption
                        TerminalLineBreak.Mode.FreeText
                        TerminalLineBreak.Mode.Name
                    ] do
                    for text, expected in
                        [
                            "María-José", [ "María-"; "José" ]
                            "María‐José", [ "María‐"; "José" ]
                            "María‑José", [ "María‑José" ]
                            "María José", [ "María"; "José" ]
                        ] do
                        Expect.equal
                            (TerminalLineBreak.units mode text |> List.map _.Text)
                            expected
                            text

                for mode, expected in
                    [
                        TerminalLineBreak.Mode.Caption, [ "María|"; "José" ]
                        TerminalLineBreak.Mode.FreeText, [ "María|"; "José" ]
                        TerminalLineBreak.Mode.Name, [ "María|José" ]
                    ] do
                    Expect.equal
                        (TerminalLineBreak.units mode "María|José" |> List.map _.Text)
                        expected
                        "Only names limit preferred breaks to whitespace and hyphens")
            testCase "an overlong token breaks only when its whole segment cannot fit" (fun () ->
                let columns = [ column "name" "label.before" Prominence.Primary 0 ]
                let rows = [ [ PresentedValue.Text "abc-abcdefghijklmnopqrstuvwxyz" ] ]

                let render width =
                    TextTable.rows
                        (RenderingContext.forLanguage "en")
                        (options width false)
                        columns
                        rows

                Expect.equal
                    (render 26)
                    [ "abc-"; "abcdefghijklmnopqrstuvwxyz" ]
                    "Use the hyphen and keep the remaining token whole"

                Expect.equal
                    (render 25)
                    [ "abc-"; "abcdefghijklmnopqrstuvwxy"; "z" ]
                    "The oversized segment needs a grapheme break after the hyphen")
            testCase "entry values align in cells after their attached colon" (fun () ->
                let entries =
                    [ "label.notesCount"; "label.netPaid" ]
                    |> List.map (fun id ->
                        {
                            Key = id
                            LabelId = id
                            Prominence = Prominence.Primary
                            Value = PresentedValue.Count 1L
                        })

                for language, expected in
                    [
                        "ja", [ "メモ:     1"; "純支払額: 1" ]
                        "ar", [ "الملاحظات:    1"; "صافي المدفوع: 1" ]
                    ] do
                    Expect.equal
                        (TextDescriptorValue.entries
                            (RenderingContext.forLanguage language)
                            entries)
                        expected
                        "Align at the widest label in terminal cells"

                    let screen =
                        Screen.create [ ScreenEntries.entryRegion RegionRole.Facts None entries ]

                    Expect.equal
                        (ViewText.renderWithDetails
                            false
                            (options 80 false)
                            (RenderingContext.forLanguage language)
                            screen)
                        expected
                        "Plain entry regions use the same alignment")
            testCase "wrapping keeps wide clusters and escaped controls atomic" (fun () ->
                let columns = [ column "name" "label.before" Prominence.Primary 0 ]
                let prefix = String.replicate 8 "山"
                let sample = prefix + "👩‍👩‍👦 āabcdefghijklmnop" + string (char 27) + "xyz\\Q"

                let rows =
                    TextTable.rows
                        (RenderingContext.forLanguage "en")
                        (options 10 false)
                        columns
                        [ [ PresentedValue.Text sample ] ]

                Expect.equal
                    rows
                    [
                        "山山山山山"
                        "山山山👩‍👩‍👦"
                        "āabcdefghi"
                        "jklmnop"
                        "\\u{001B}xy"
                        "z\\\\Q"
                        "[Contains"
                        "U+200D,"
                        "U+1B]"
                    ]
                    "The CJK graphemes, family emoji, accent, control escape and doubled backslash stay whole")
            testCase
                "compact wrapping keeps terminal escapes and literal dividers intact"
                (fun () ->
                    let columns =
                        [
                            column "caption" "label.before" Prominence.Primary 0
                            column "id" "label.after" Prominence.Secondary 1
                        ]

                    let values =
                        [
                            [
                                PresentedValue.Text("alpha" + string (char 27) + "bravo | charlie")
                                PresentedValue.Identifier "A-1234567"
                            ]
                        ]

                    let header, render =
                        TextTable.page
                            (RenderingContext.forLanguage "en")
                            (options 28 false)
                            columns
                            values

                    Expect.equal
                        header
                        "Before            |After"
                        "The compact divider occupies one cell"

                    let rows = render values
                    let output = String.concat "\n" rows
                    Expect.stringContains output "\\u{001B}" "The escaped control stays whole"

                    Expect.isTrue
                        (rows |> List.exists (fun line -> line[..17].Contains '|'))
                        "The literal pipe stays in the first cell"

                    Expect.stringContains
                        output
                        "charlie"
                        "The text after the literal pipe survives wrapping"

                    Expect.stringContains output "A-1234567" "The identifier remains copyable"

                    Expect.isFalse
                        (output.Contains(char 27))
                        "No literal escape reaches the terminal"

                    Expect.isTrue
                        (rows |> List.forall (fun line -> TextTable.width line <= 28))
                        "The budget covers every atom")
            testCase
                "mixed wide and narrow names align the next column in every language"
                (fun () ->
                    let columns =
                        [
                            column "name" "label.before" Prominence.Primary 0
                            column "next" "label.after" Prominence.Primary 1
                        ]

                    let rows =
                        [
                            [ PresentedValue.Text "山田太郎🚗"; PresentedValue.Text "END" ]
                            [ PresentedValue.Text "Ann"; PresentedValue.Text "END" ]
                        ]

                    for language in [ "en"; "lv"; "ar" ] do
                        Expect.equal
                            (TextTable.rows
                                (RenderingContext.forLanguage language)
                                (options 100 false)
                                columns
                                rows)
                            [ "山田太郎🚗  END"; "Ann         END" ]
                            "Literal rows place END at terminal cell thirteen for both names")
            testCase
                "East Asian dates stay Gregorian and exact money retains all decimals"
                (fun () ->
                    for language, expected in
                        [
                            "ko", "2026. 11. 6."
                            "ja", "2026/11/06"
                            "zh-Hans", "2026年11月6日"
                            "zh-Hant", "2026年11月6日"
                        ] do
                        Expect.equal
                            (ReplyTextFormat.calendarDate
                                (RenderingContext.forLanguage language)
                                (System.DateOnly(2026, 11, 6)))
                            expected
                            "Culture-appropriate Gregorian order"

                        Expect.equal
                            (ReplyTextFormat.money
                                (RenderingContext.forLanguage language)
                                (DomainInputs.money "12345.67" "EUR"))
                            "12,345.67 EUR"
                            "Canonical fractional text is exact"

                    for language in [ "de"; "es" ] do
                        Expect.equal
                            (ReplyTextFormat.money
                                (RenderingContext.forLanguage language)
                                (DomainInputs.money "12345.67" "EUR"))
                            "12.345,67 EUR"
                            "Grouping does not change the amount"

                    Expect.equal (TextTable.width "담당자") 6 "Hangul occupies two cells per syllable")
        ]
