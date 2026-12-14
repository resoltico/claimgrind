module ClaimGrind.Tests.TableHeightTests

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Presentation
open ClaimGrind.Cli
open ClaimGrind.TestSupport

// Hand-authored rows shaped like the evaluation seed's people, reminder and summary pages.

let private column key label prominence money index : EntryDefinition<PresentedValue list> =
    {
        Key = key
        LabelId = label
        Prominence = prominence
        IsMoney = money
        Read = List.item index
    }

let private options width =
    {
        TextTableOptions.Width = width
        BoldHeader = false
        IsTerminal = false
    }

let private name text =
    PartyName.parse text |> Result.defaultWith (fun error -> failtestf "%A" error)

let private actor text =
    PresentedValue.Actor
        { DomainInputs.actorReference (
              CaseFixtures.actorId (Guid.Parse "10000000-0000-4000-8000-000000000001")
          ) with
            DisplayName = DisplayName.Named(name text)
        }

type private Layout =
    {
        Sizes: int list
        Header: string list
        Rows: string list
    }

let private layout language width columns values =
    let sizes, heading, render =
        TextTable.planIn
            "UTC"
            (RenderingContext.forLanguage language)
            (options width)
            Map.empty
            columns
            values

    {
        Sizes = sizes
        Header =
            if heading = "" then
                []
            else
                List.ofArray (heading.Split '\n')
        Rows = values |> List.collect render
    }

/// The text of one column on each physical line, cut at terminal cells.
let private columnText (layout: Layout) index (line: string) =
    let separator =
        if layout.Header |> List.exists (fun line -> line.Contains '|') then
            1
        else
            2

    let start = (layout.Sizes |> List.take index |> List.sum) + index * separator
    let finish = start + layout.Sizes[index]
    let mutable cells = 0

    TerminalCells.atoms line
    |> List.choose (fun atom ->
        let first = cells
        cells <- cells + TextTable.width atom
        if first >= start && first < finish then Some atom else None)
    |> String.concat ""
    |> _.Trim()

let private columnLines layout index lines =
    lines |> List.map (columnText layout index) |> List.filter ((<>) "")

let private reminderColumns =
    [
        column "due" "field.reminderDueDate.label" Prominence.Primary false 0
        column "action" "field.reminderAction.label" Prominence.Primary false 1
        column "reference" "field.caseReference.label" Prominence.Primary false 2
        column "claimants" "label.claimants" Prominence.Secondary false 3
        column "kind" "field.kind.label" Prominence.Secondary false 4
        column "responsible" "field.responsibleActor.label" Prominence.Secondary false 5
    ]

let private reminders =
    let claimants =
        [
            "Jānis Bērziņš"
            "Līga Ozoliņa"
            "김민준"
            "X Æ A-12"
            "Дмитрий Шостакович"
            "María-José Carreño Quiñones"
            "Dr. Annegret von Hohenzollern-Sigmaringen-Braunfels"
            "山田 太郎"
            "محمد عبد الرحمن"
            "O'Connor & Sons Ltd."
        ]

    [
        for index, claimant in List.indexed claimants do
            let action, kind =
                match index % 3 with
                | 0 -> "Call claimant", "FOLLOW_UP"
                | 1 -> "Reply deadline", "DEADLINE"
                | _ -> "Review file", "FOLLOW_UP"

            [
                PresentedValue.Date(DomainInputs.date $"2026-11-{20 + index}")
                PresentedValue.Text action
                PresentedValue.Reference(DomainInputs.reference "CC-24FV-EPGF-3A83-JBPW-41")
                PresentedValue.partyNames [ name claimant ]
                PresentedValue.Code("reminderKind", kind)
                actor (if index % 2 = 0 then "Anna Handler" else "Evaluation owner")
            ]
    ]

let private peopleColumns =
    [
        column "actor" "field.profile.displayName.label" Prominence.Primary false 0
        column "state" "label.accountState" Prominence.Primary false 1
        column "roles" "field.role.label" Prominence.Secondary false 2
        column "responsibleCases" "label.responsibleCases" Prominence.Secondary false 3
        column "contact" "field.profile.contact.label" Prominence.Secondary false 4
    ]

let private people =
    [
        "Evaluation owner", [ "OWNER"; "CASE_HANDLER"; "PAYMENT_RECORDER"; "DATA_STEWARD" ], 16L
        "Anna Handler", [ "CASE_REGISTRAR"; "CASE_HANDLER" ], 9L
        "Boris Payments", [ "PAYMENT_RECORDER" ], 0L
        "陳 審計 Auditor", [ "AUDITOR" ], 0L
        "Dora Steward", [ "DATA_STEWARD" ], 0L
        "Frank Owner2", [ "OWNER" ], 0L
        "Robot service", [ "CASE_REGISTRAR"; "CASE_HANDLER"; "PAYMENT_RECORDER" ], 0L
        "旧アカウント 01a250ae", [ "CASE_HANDLER"; "AUDITOR" ], 0L
    ]
    |> List.map (fun (displayName, roles, cases) ->
        [
            actor displayName
            PresentedValue.Code("accountState", "ACTIVE")
            PresentedValue.Codes("role", roles)
            PresentedValue.Count cases
            PresentedValue.Absent "label.notRecorded"
        ])

let private summaryColumns =
    [
        column "currency" "label.reportingCurrency" Prominence.Primary false 0
        column "claimed" "field.claimedAmount.label" Prominence.Secondary true 1
        column "claimedCases" "label.claimedCases" Prominence.Secondary false 2
        column "payable" "field.payableAmount.label" Prominence.Secondary true 3
        column "payableCases" "label.payableCases" Prominence.Secondary false 4
        column "netPaid" "label.netPaid" Prominence.Secondary true 5
        column "netPaidCases" "label.netPaidCases" Prominence.Secondary false 6
    ]

let private summary =
    let total currency amount =
        PresentedValue.moneyTotal
            (Currency.parse currency
             |> Result.defaultWith (fun error -> failtestf "%A" error))
            (DecimalTotal.parse amount
             |> Result.defaultWith (fun error -> failtestf "%A" error))

    [
        "EUR", "32513.00", 1L, "26000.00", 1L, "26000.00", 1L
        "JPY", "22500", 1L, "18000", 1L, "18000", 1L
        "EUR", "68843.10", 12L, "22000.00", 2L, "12405.00", 3L
        "JPY", "6000000000000093744", 11L, "36000", 2L, "14400", 2L
        "KWD", "123799.500", 6L, "42000.000", 3L, "25200.000", 3L
        "USD", "106292.56", 11L, "34000.00", 2L, "26800.00", 2L
    ]
    |> List.map (fun (currency, claimed, claimedCases, payable, payableCases, paid, paidCases) ->
        [
            PresentedValue.Code("currency", currency)
            total currency claimed
            PresentedValue.Count claimedCases
            total currency payable
            PresentedValue.Count payableCases
            total currency paid
            PresentedValue.Count paidCases
        ])

// Shaped like `people grants` in the native acceptance walkthrough.
let private grantColumns =
    [
        column "role" "field.role.label" Prominence.Primary false 0
        column "scope" "input.scope.label" Prominence.Primary false 1
        column "reference" "field.caseReference.label" Prominence.Primary false 2
        column "grantedAt" "label.grantedAt" Prominence.Secondary false 3
        column "grantedBy" "label.grantedBy" Prominence.Secondary false 4
    ]

let private grants =
    [
        for role, scope, reference in
            [
                "Case handler",
                "One case",
                PresentedValue.Reference(DomainInputs.reference "CC-24FV-EPGF-3A83-JBPW-41")
                "Case reader", "All cases", PresentedValue.Absent "label.notRecorded"
            ] do
            [
                PresentedValue.Text role
                PresentedValue.Text scope
                reference
                PresentedValue.Instant(DateTimeOffset.Parse "2026-12-07T16:05:00Z")
                actor "Published fixture owner"
            ]
    ]

let private totalLines layout =
    layout.Header.Length + layout.Rows.Length

[<Tests>]
let tests =
    testList
        "height-minimising table widths"
        [
            testCase "a short role stays whole when widening it costs no page line" (fun () ->
                for width in [ 95..100 ] do
                    let page = layout "en" width grantColumns grants
                    Expect.isNonEmpty page.Header $"The grants table remains a grid at {width}"

                    Expect.equal
                        (columnLines page 0 page.Rows)
                        [ "Case handler"; "Case reader" ]
                        $"Each role is one line at {width}")
            testCase "Japanese people keep contact words whole at 80 columns" (fun () ->
                let page = layout "ja" 80 peopleColumns people
                Expect.isNonEmpty page.Header "The people list remains a grid at 80"

                Expect.equal
                    (columnLines page 4 page.Header)
                    [ "連絡先" ]
                    "The contact heading stays on one line"

                Expect.equal
                    (columnLines page 4 page.Rows |> List.distinct)
                    [ "未記録" ]
                    "Every not-recorded contact stays on one line"

                // Every column's natural width exceeds 4 cells in this fixture.
                Expect.isTrue
                    (page.Sizes |> List.forall (fun size -> size >= 4))
                    $"No column is narrower than 4 cells: {page.Sizes}")
            testCase "Japanese summary keeps its currency heading whole at 100 columns" (fun () ->
                let page = layout "ja" 100 summaryColumns summary

                Expect.equal
                    (columnLines page 0 page.Header)
                    [ "通貨" ]
                    "The currency heading is one word"

                for index in [ 2; 4; 6 ] do
                    let heading = columnLines page index page.Header

                    Expect.stringEnds
                        (String.concat "" heading)
                        "がある案件"
                        "The counted heading survives"

                    Expect.isLessThanOrEqual
                        heading.Length
                        2
                        $"Heading {index} takes at most two lines")
            testCase "Japanese reminders keep katakana words whole at 120 columns" (fun () ->
                let page = layout "ja" 120 reminderColumns reminders
                Expect.isNonEmpty page.Header "The reminder list remains a grid at 120"

                Expect.isTrue
                    (columnLines page 4 page.Header |> List.exists _.Contains("リマインダー"))
                    "The katakana heading word stays whole"

                Expect.contains
                    (columnLines page 4 page.Rows)
                    "フォローアップ"
                    "The follow-up kind stays whole"

                Expect.isFalse
                    (page.Rows
                     |> List.exists (fun line -> line.Contains "フォローアッ " || line.EndsWith "フォローアッ"))
                    "No line ends inside the katakana run")
            testCase "Chinese reminders keep the follow-up word whole at 100 columns" (fun () ->
                let page = layout "zh-Hans" 100 reminderColumns reminders
                Expect.isNonEmpty page.Header "The reminder list remains a grid at 100"

                Expect.contains
                    (columnLines page 4 page.Rows)
                    "跟进"
                    "The two-character word stays together"

                Expect.isLessThanOrEqual
                    (columnLines page 4 page.Header).Length
                    2
                    "The reminder-kind heading takes at most two lines")
            testCase
                "a katakana run that cannot fit a caption column sends the table to records"
                (fun () ->
                    let page =
                        layout
                            "ja"
                            13
                            [ column "kind" "field.kind.label" Prominence.Primary false 0 ]
                            [ [ PresentedValue.Code("reminderKind", "FOLLOW_UP") ] ]

                    Expect.isEmpty page.Sizes "The column cannot hold the 14-cell run"
                    Expect.contains page.Rows "  フォローアップ" "Records keep the whole run")
            testCase "katakana runs come from the pinned Unicode script data" (fun () ->
                let isRun (scalar: int) =
                    TerminalUnicode.properties scalar &&& TerminalUnicode.Property.KatakanaRun
                    <> TerminalUnicode.Property.None

                for scalar, expected in
                    [
                        0x30A2, true // ア
                        0x30A1, true // small ァ
                        0x31F0, true // small ㇰ
                        0xFF76, true // half-width ｶ
                        0x30FC, true // prolonged sound mark (Common script)
                        0x30FB, true // middle dot (Common script)
                        0x30A0, false // double hyphen (Common script)
                        0xFF70, false // half-width prolonged sound mark (Common script)
                        0x3042, false // あ
                        0x6F22, false // 漢
                        0x0041, false
                    ] do
                    Expect.equal (isRun scalar) expected $"U+{scalar:X4}"

                Expect.equal
                    (TerminalLineBreak.units TerminalLineBreak.Mode.Caption "フォロー・アップの種類"
                     |> List.map _.Text)
                    [ "フォロー・アップ"; "の"; "種"; "類" ]
                    "Han and Hiragana keep grapheme breaks; the run and its middle dot stay whole"

                let long = String.replicate 13 "カ"

                Expect.equal
                    (TerminalLineBreak.units TerminalLineBreak.Mode.FreeText long
                     |> List.collect (fun part -> part.Fallback |> List.map _.Text))
                    (List.replicate 13 "カ")
                    "A free-text run over 24 cells keeps V1's grapheme fallback"

                Expect.isEmpty
                    (TerminalLineBreak.units TerminalLineBreak.Mode.Caption long
                     |> List.collect _.Fallback)
                    "A caption never breaks inside a run")
            testCase
                "English and German pages are no taller than the farthest-from-natural widths"
                (fun () ->
                    // Totals measured with the same rows and wording using the allocator from f29649749.
                    for language, width, columns, values, before in
                        [
                            "en", 80, reminderColumns, reminders, 120
                            "en", 100, reminderColumns, reminders, 23
                            "de", 80, reminderColumns, reminders, 120
                            "de", 100, reminderColumns, reminders, 26
                            "en", 80, peopleColumns, people, 26
                            "en", 100, peopleColumns, people, 18
                            "de", 80, peopleColumns, people, 21
                            "de", 100, peopleColumns, people, 19
                            "en", 80, summaryColumns, summary, 84
                            "en", 100, summaryColumns, summary, 10
                            "de", 80, summaryColumns, summary, 84
                            "de", 100, summaryColumns, summary, 84
                        ] do
                        let page = layout language width columns values

                        Expect.isLessThanOrEqual
                            (totalLines page)
                            before
                            $"{language} at {width}: {page.Sizes}")
        ]
