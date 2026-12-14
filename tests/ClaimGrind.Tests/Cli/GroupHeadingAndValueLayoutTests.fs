module ClaimGrind.Tests.GroupHeadingAndValueLayoutTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.Json
open ClaimGrind.Cli
open ClaimGrind.TestSupport

let private options =
    {
        TextTableOptions.Width = 100
        BoldHeader = false
        IsTerminal = false
    }

let private groupedScreen countKind count =
    let row key =
        {
            Link = None
            Actions = []
            RegionRow.Key = key
            Choice = None
            Transfers = []
            Recommended = None
            Prominence = None
            Values = [ PresentedValue.Text key ]
            Detail = None
        }

    Screen.create
        [
            {
                Link = None
                Actions = []
                Role = RegionRole.Results
                TitleId = None
                EmptyId = None
                Count = None
                Content =
                    RegionContent.Table
                        {
                            Columns =
                                [
                                    {
                                        Key = "value"
                                        LabelId = "label.details"
                                        Prominence = Prominence.Primary
                                        IsMoney = false
                                        Joins = None
                                        TextJoins = None
                                    }
                                ]
                            Rows = [ row "a"; row "b" ]
                            Groups =
                                [
                                    {
                                        Title = PresentedValue.Identifier "G"
                                        Count = count
                                        CountKind = countKind
                                        RowKeys = [ "a"; "b" ]
                                    }
                                ]
                            Sections = []
                            Meter = None
                        }
            }
        ]

let private headingLine language countKind count =
    ViewText.renderWithDetails
        false
        options
        (RenderingContext.forLanguage language)
        (groupedScreen countKind count)
    |> List.collect (fun (line: string) -> line.Split '\n' |> List.ofArray)
    |> List.filter (fun line -> line.Contains "G")
    |> List.exactlyOne

// X4: hand-written counted headings for counts 1, 2, 3, 11 and 100 in every supported language.
let private expectedHeadings =
    [
        "en",
        "reminders",
        [
            "G · 1 reminder"
            "G · 2 reminders"
            "G · 3 reminders"
            "G · 11 reminders"
            "G · 100 reminders"
        ]
        "en",
        "links",
        [
            "G · 1 related case"
            "G · 2 related cases"
            "G · 3 related cases"
            "G · 11 related cases"
            "G · 100 related cases"
        ]
        "de",
        "reminders",
        [
            "G · 1 Wiedervorlage"
            "G · 2 Wiedervorlagen"
            "G · 3 Wiedervorlagen"
            "G · 11 Wiedervorlagen"
            "G · 100 Wiedervorlagen"
        ]
        "de",
        "links",
        [
            "G · 1 verknüpfter Fall"
            "G · 2 verknüpfte Fälle"
            "G · 3 verknüpfte Fälle"
            "G · 11 verknüpfte Fälle"
            "G · 100 verknüpfte Fälle"
        ]
        "es",
        "reminders",
        [
            "G · 1 recordatorio"
            "G · 2 recordatorios"
            "G · 3 recordatorios"
            "G · 11 recordatorios"
            "G · 100 recordatorios"
        ]
        "es",
        "links",
        [
            "G · 1 expediente relacionado"
            "G · 2 expedientes relacionados"
            "G · 3 expedientes relacionados"
            "G · 11 expedientes relacionados"
            "G · 100 expedientes relacionados"
        ]
        "lv",
        "reminders",
        [
            "G · 1 atgādinājums"
            "G · 2 atgādinājumi"
            "G · 3 atgādinājumi"
            "G · 11 atgādinājumu"
            "G · 100 atgādinājumu"
        ]
        "lv",
        "links",
        [
            "G · 1 saistītā lieta"
            "G · 2 saistītās lietas"
            "G · 3 saistītās lietas"
            "G · 11 saistīto lietu"
            "G · 100 saistīto lietu"
        ]
        "ar",
        "reminders",
        [ "G، 1 تذكير"; "G، 2 تذكيران"; "G، 3 تذكيرات"; "G، 11 تذكيرًا"; "G، 100 تذكير" ]
        "ar",
        "links",
        [
            "G، 1 ملف مرتبط"
            "G، 2 ملفان مرتبطان"
            "G، 3 ملفات مرتبطة"
            "G، 11 ملفًا مرتبطًا"
            "G، 100 ملف مرتبط"
        ]
        "ja",
        "reminders",
        [
            "G · リマインダー 1 件"
            "G · リマインダー 2 件"
            "G · リマインダー 3 件"
            "G · リマインダー 11 件"
            "G · リマインダー 100 件"
        ]
        "ja",
        "links",
        [
            "G · 関連案件 1 件"
            "G · 関連案件 2 件"
            "G · 関連案件 3 件"
            "G · 関連案件 11 件"
            "G · 関連案件 100 件"
        ]
        "ko", "reminders", [ "G · 알림 1건"; "G · 알림 2건"; "G · 알림 3건"; "G · 알림 11건"; "G · 알림 100건" ]
        "ko",
        "links",
        [
            "G · 관련 청구 건 1건"
            "G · 관련 청구 건 2건"
            "G · 관련 청구 건 3건"
            "G · 관련 청구 건 11건"
            "G · 관련 청구 건 100건"
        ]
        "zh-Hans",
        "reminders",
        [ "G · 1 条提醒"; "G · 2 条提醒"; "G · 3 条提醒"; "G · 11 条提醒"; "G · 100 条提醒" ]
        "zh-Hans",
        "links",
        [ "G · 1 件关联案件"; "G · 2 件关联案件"; "G · 3 件关联案件"; "G · 11 件关联案件"; "G · 100 件关联案件" ]
        "zh-Hant",
        "reminders",
        [ "G · 1 則提醒"; "G · 2 則提醒"; "G · 3 則提醒"; "G · 11 則提醒"; "G · 100 則提醒" ]
        "zh-Hant",
        "links",
        [ "G · 1 件相關案件"; "G · 2 件相關案件"; "G · 3 件相關案件"; "G · 11 件相關案件"; "G · 100 件相關案件" ]
    ]

[<Tests>]
let headings =
    testList
        "counted row group headings"
        [
            testCase
                "every supported language counts reminders and related cases in group headings"
                (fun () ->
                    Expect.equal
                        (expectedHeadings
                         |> List.map (fun (language, _, _) -> language)
                         |> Set.ofList)
                        (Set.ofList LocalizationPolicy.languages)
                        "The expectations cover every supported language"

                    for language, kind, expected in expectedHeadings do
                        Expect.equal
                            ([ 1L; 2L; 3L; 11L; 100L ]
                             |> List.map (fun count -> (headingLine language kind count).TrimEnd()))
                            expected
                            $"{language} {kind} headings use counted wording")
        ]

// X5: continuation lines of a multi-line value start at the value column.
let private receiptText language =
    let receipt = ResponseExamples.receipt

    let receipt =
        match receipt.Subject with
        | ReceiptSubject.Case item ->
            match item.Snapshot with
            | SnapshotDisclosure.Disclosed shown ->
                let state =
                    shown.State
                    |> LiveCase.toState
                    |> CaseState.map (fun fields ->
                        { fields with
                            Registration =
                                Registration.withDescription
                                    (IncidentDescription.parse
                                        "Pipe burst.\nSecond line.\n\nAfter a blank line."
                                     |> Result.toOption)
                                    fields.Registration
                        })
                    |> LiveCase.ofState
                    |> Option.get

                { receipt with
                    Subject =
                        ReceiptSubject.Case
                            { item with
                                Act = TaskId.ofLiteral "case.amendRegistration"
                                Snapshot =
                                    SnapshotDisclosure.Disclosed
                                        { shown with
                                            State = state
                                            RecordedFields =
                                                [
                                                    BusinessField.IncidentDescription
                                                    BusinessField.PolicyNumber
                                                ]
                                        }
                            }
                }
            | _ -> failtest "Disclosed fixture"
        | _ -> failtest "Case fixture"

    let document = HumanReceiptDocument.ofCore receipt

    ViewText.renderDocument false (RenderingContext.forLanguage language) document
    |> List.collect (fun (line: string) -> line.Split '\n' |> List.ofArray)

[<Tests>]
let hanging =
    testList
        "hanging multi-line values"
        [
            for language, label in [ "en", "Incident description:"; "ja", "事故の説明:" ] do
                testCase
                    $"{language} receipt continues a description under its value column"
                    (fun () ->
                        let lines = receiptText language
                        let first = lines |> List.findIndex (fun line -> line.StartsWith label)
                        // Hand count: CJK ideographs and kana occupy two terminal cells, ASCII one.
                        let column =
                            lines[first].Substring(0, lines[first].IndexOf "Pipe burst.")
                            |> Seq.sumBy (fun character -> if character >= '\u2E80' then 2 else 1)

                        Expect.isGreaterThan column label.Length "The value starts after its label"

                        Expect.equal
                            lines[first + 1 .. first + 3]
                            [
                                System.String(' ', column) + "Second line."
                                ""
                                System.String(' ', column) + "After a blank line."
                            ]
                            "Continuation lines hang at the value column and blank lines stay empty")
            testCase "records indent every continuation line of a value" (fun () ->
                Expect.equal
                    (TerminalCells.hang 2 "one\ntwo\n\nthree")
                    "one\n  two\n\n  three"
                    "Continuation lines start at the record value indent")
        ]

// X6: help, usage lines and usage errors name an operand once.
[<Tests>]
let operands =
    testList
        "operand display names"
        [
            for language in [ "en"; "ja" ] do
                for command, operand in
                    [
                        [ "case"; "get" ], "CASE-REFERENCE"
                        [ "case"; "notes" ], "CASE-REFERENCE"
                        [ "attachment"; "download" ], "ATTACHMENT-ID"
                    ] do
                    testCase
                        $"""{language} {String.concat " " command} help names {operand} like its usage line"""
                        (fun () ->
                            let help =
                                Discovery.commandHelp
                                    (RenderingContext.forLanguage language)
                                    command
                                |> Option.get

                            let lines = help.Split '\n'

                            Expect.stringContains
                                lines[2]
                                $"[--] CASE-REFERENCE)"
                                "The usage line names the case operand"

                            Expect.isTrue
                                (lines
                                 |> Array.exists (fun line -> line.StartsWith(operand + " — ")))
                                "Help describes the operand under the usage-line name"

                            Expect.isFalse
                                (help.Contains(operand.Replace("-", "")))
                                "No second spelling of the operand appears")
        ]
