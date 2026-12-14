module ClaimGrind.Tests.CoreEntryTests

open System.IO
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.Cli
open ClaimGrind.TestSupport

// X3: the core decides which entries and empty states appear; interfaces render what they receive.

let private data
    (endpoint: Endpoint<'request, RepresentationReply<HumanReadReply, Outcome<'reply>>>)
    =
    match ResponseExamples.defaultReply endpoint with
    | RepresentationReply.Data(Outcome.Succeeded reply) -> reply
    | _ -> failtest "The independent response example needs a successful read"

let private options =
    {
        TextTableOptions.Width = 100
        BoldHeader = false
        IsTerminal = false
    }

let private text language screen =
    ViewText.renderWithDetails false options (RenderingContext.forLanguage language) screen

let private entryValues (screen: Screen) =
    screen.Regions
    |> List.collect (fun region ->
        match region.Content with
        | RegionContent.Entries entries -> entries
        | RegionContent.Table table -> table.Sections |> List.collect _.Entries
        | _ -> [])

let private isAbsent (entry: Entry) =
    match entry.Value with
    | PresentedValue.Absent _ -> true
    | _ -> false

let private withRegistration members =
    let input =
        RegistrationInput.create members
        |> Result.defaultWith (fun error -> failtestf "%A" error)

    let reading = ResponseExamples.caseRead

    { reading with
        Snapshot =
            { reading.Snapshot with
                State =
                    reading.Snapshot.State
                    |> CaseState.map (fun facts ->
                        { facts with
                            Registration = DomainInputs.admittedRegistration input
                        })
            }
    }

[<Tests>]
let tests =
    testList
        "core-decided entries"
        [
            testCase "an undecided case declares its empty decision and payments" (fun () ->
                let screen = CaseScreen.view ResponseExamples.caseRead

                let payments =
                    screen.Regions |> List.find (fun region -> region.Role = RegionRole.Payments)

                Expect.equal
                    payments.EmptyId
                    (Some "label.noPayments")
                    "The payments region declares its empty message"

                match payments.Content with
                | RegionContent.Table table ->
                    Expect.isEmpty table.Rows "No payment rows"

                    let decision =
                        table.Sections
                        |> List.find (fun section -> section.TitleId = "group.decision.label")

                    Expect.isEmpty decision.Entries "Unrecorded decision values are left out"

                    Expect.equal
                        decision.EmptyMessageId
                        (Some "empty.paymentDecision")
                        "The empty decision section carries its message"
                | _ -> failtest "The payments region is a table"

                Expect.isFalse
                    (entryValues screen |> List.exists isAbsent)
                    "No entry carries an absent value")
            testCase "withheld and erased details stay as disclosure statements" (fun () ->
                let entries =
                    [
                        ScreenEntries.value
                            "withheld"
                            "label.details"
                            Prominence.Primary
                            (PresentedValue.Absent "label.detailsWithheld")
                        ScreenEntries.value
                            "erased"
                            "label.details"
                            Prominence.Primary
                            (PresentedValue.Absent "lifecycle.ERASED.label")
                        ScreenEntries.value
                            "missing"
                            "label.details"
                            Prominence.Primary
                            ScreenEntries.absent
                        ScreenEntries.value
                            "unassigned"
                            "label.details"
                            Prominence.Primary
                            (PresentedValue.Absent "view.UNASSIGNED.label")
                    ]

                Expect.equal
                    (ScreenEntries.recorded entries |> List.map _.Key)
                    [ "withheld"; "erased" ]
                    "Only values that are not there are left out")
            testCase
                "the CLI prints the core's empty messages and no bare payment header"
                (fun () ->
                    let lines = text "en" (CaseScreen.view ResponseExamples.caseRead)
                    Expect.contains lines "No payment decision yet" "The section empty message"

                    Expect.contains
                        lines
                        "No payment entries recorded."
                        "The table region empty message"

                    Expect.isFalse
                        (lines |> List.exists (fun line -> line.StartsWith "Payment date"))
                        "An empty table prints no column header"

                    for hidden in
                        [ "Payment decision date:"; "Payable amount:"; "Decision basis:" ] do
                        Expect.isFalse
                            (lines |> List.exists (fun line -> line.StartsWith hidden))
                            $"{hidden} is not printed as Not recorded")
            testCase "a case with every claim fact absent keeps only recorded facts" (fun () ->
                let screen = CaseScreen.view (withRegistration [])

                let facts =
                    screen.Regions
                    |> List.filter (fun region -> region.Role = RegionRole.Facts)
                    |> List.collect (fun region ->
                        match region.Content with
                        | RegionContent.Entries entries -> entries
                        | _ -> [])

                Expect.isNonEmpty facts "The case status remains a recorded fact"
                Expect.isFalse (facts |> List.exists isAbsent) "No absent claim fact is emitted"

                Expect.isFalse
                    (facts |> List.exists (fun entry -> entry.Key = "policyNumber"))
                    "The unrecorded policy number is left out"

                let lines = text "en" screen

                Expect.isFalse
                    (lines |> List.exists (fun line -> line.Contains "Not recorded"))
                    "The CLI prints no Not recorded entry")
            testCase
                "correction before-values keep absent facts as explicit Absent entries"
                (fun () ->
                    let registration =
                        CaseScreen.caseFacts (withRegistration []).Snapshot
                        |> List.find (fun section -> section.TitleId = "group.registration.label")

                    Expect.exists
                        registration.Entries
                        (fun entry -> entry.Key = "policyNumber" && isAbsent entry)
                        "The correction's current values name the unrecorded policy number")
            testCase "the payments page declares its empty payments message" (fun () ->
                let screen = PaymentsScreen.page (data Api.casePayments)

                let payments =
                    screen.Regions |> List.find (fun region -> region.Role = RegionRole.Payments)

                Expect.equal
                    payments.EmptyId
                    (Some "label.noPayments")
                    "The page region declares its message"

                let lines = text "en" screen

                Expect.contains
                    lines
                    "No payment entries recorded."
                    "The CLI prints it without a header"

                Expect.contains
                    lines
                    "No payment decision yet"
                    "The decision section prints its message")
            testCase "the published contract has no recorded flag" (fun () ->
                let openApi =
                    File.ReadAllText(
                        Path.Combine(RepositoryRoot.find (), "contracts/openapi.json")
                    )

                Expect.isFalse
                    (openApi.Contains "\"recorded\"")
                    "OpenAPI declares no recorded property")
        ]
