module ClaimGrind.Tests.TimelineCommandTests

open ClaimGrind.CommandLine

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Presentation
open ClaimGrind.Json
open ClaimGrind.Cli
open ClaimGrind.TestSupport

[<Tests>]
let optionalLimit =
    testCase "timeline admits omitted limits and materializes the shared default" (fun () ->
        let raw =
            Encoding.UTF8.GetBytes """{"target":{"kind":"REFERENCE","caseReference":"R-1"}}"""

        let decoded = Codec.decode 4096 Api.caseTimeline.Input raw |> CaseBuilders.accepted
        Expect.equal decoded.Limit 50 "Omission keeps the public default"

        let canonical =
            Codec.encode Api.caseTimeline.Input decoded |> Encoding.UTF8.GetString

        Expect.stringContains
            canonical
            "\"limit\":50"
            "CLI and browser assembly share explicit canonical paging")

let private actor =
    {
        ActorId = CaseFixtures.actorId CliReplyFixtures.id
        DisplayName = DisplayName.Named(DomainInputs.name "Timeline author")
        PrincipalKind = PrincipalKind.Human
        Availability = ActorAvailability.Available
    }

let private entry revision =
    {
        CaseTimelineEntry.OperationId =
            CaseFixtures.operationId (Guid.Parse "10000000-0000-7000-8000-000000000009")
        Position = EffectPosition.create (CaseFixtures.sequence revision) 0 |> Option.get
        OperationHash = CliReplyFixtures.receipt.Position.EntryHash
        Subject =
            Some
                {
                    PartKind = PartKind.Case
                    PartId = CaseId.value CliReplyFixtures.snapshot.CaseId
                    Revision = CaseFixtures.revision revision
                    Task = TaskId.ofLiteral "case.close"
                }
        RecordedAt = DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero)
        RecordedBy = actor
        Changes = TimelineChanges.Withheld
    }

let private page revision next =
    {
        CaseTimelinePage.Disclosure = HistoryDisclosure.Full
        AttachmentDisclosure = Sequence.zero
        Basis = DomainInputs.workBasis
        CaseId = CliReplyFixtures.snapshot.CaseId
        Reference = CliReplyFixtures.snapshot.Reference
        Items = [ entry revision ]
        NextCursor = next
    }

let private run arguments (replies: Outcome<CaseTimelinePage> list) =
    let prepared =
        Grammar.prepare
            (fun () -> "unused")
            ([ "case"; "timeline"; "CC-5NRH-CGNQ-4TR4-80B2-30" ] @ arguments)
        |> CaseBuilders.accepted

    let calls = ResizeArray<Invocation>()
    let pending = Collections.Generic.Queue<Outcome<CaseTimelinePage>>(replies)
    use output = new MemoryStream()
    use errors = new MemoryStream()

    let io =
        {
            Exchange =
                fun frame (_: CancellationToken) ->
                    calls.Add frame

                    CliReply.result
                        frame
                        (Api.caseTimeline.Output.Write(
                            let outcome = pending.Dequeue()

                            match Frames.representation frame with
                            | Representation.Human ->
                                let request =
                                    Api.caseTimeline.Input.Read "$" (Frames.input frame)
                                    |> CaseBuilders.accepted

                                HumanReplies.read
                                    (TimelineScreen.document request.AfterCursor)
                                    outcome
                                |> RepresentationReply.Human
                            | Representation.Data -> RepresentationReply.Data outcome
                        ))
                    |> CaseBuilders.accepted
                    |> Task.FromResult
            Deliver =
                fun frame reply ->
                    let bytes =
                        if prepared.Format = VerbFormat.Json then
                            reply.Bytes
                        else
                            ReplyText.bytesForWithDetails
                                prepared.Details
                                prepared.Rendering
                                (Some frame)
                                reply.Frame

                    output.Write bytes
                    output.WriteByte(byte '\n')
            Output = fun bytes -> output.Write(bytes: byte array)
            Errors = fun bytes -> errors.Write(bytes: byte array)
        }

    let code =
        PageCommand.run io prepared CancellationToken.None
        |> fun task -> task.GetAwaiter().GetResult()

    code,
    Encoding.UTF8.GetString(output.ToArray()),
    Encoding.UTF8.GetString(errors.ToArray()),
    List.ofSeq calls

[<Tests>]
let tests =
    testList
        "canonical timeline CLI"
        [
            testCase
                "retains generic operation evidence when detached Activity has no subject"
                (fun () ->
                    let recorded = { entry 1L with Subject = None }

                    let history =
                        { page 1L None with
                            Items = [ recorded ]
                        }

                    let textCode, text, _, _ = run [ "--details" ] [ Outcome.Succeeded history ]
                    Expect.equal textCode 0 "The history remains readable"

                    Expect.stringContains
                        text
                        "Recorded change"
                        "Human text presents generic evidence"

                    Expect.isFalse
                        (text.Contains "Remove related case")
                        "Human text omits the relationship action"

                    let jsonCode, json, _, _ =
                        run [ "--format"; "json" ] [ Outcome.Succeeded history ]

                    Expect.equal jsonCode 0 "The machine history remains readable"

                    Expect.stringContains
                        json
                        "\"subject\":null"
                        "DATA has no relationship subject"

                    Expect.stringContains
                        json
                        (OperationId.format recorded.OperationId)
                        "Both outputs retain the source operation"

                    Expect.isFalse (json.Contains "link.remove") "DATA omits the relationship task")
            testCase "each timeline entity keeps its authoritative act vocabulary" (fun () ->
                let revision = CaseFixtures.revision 1L

                let reminderId =
                    ReminderId.ofOperationId (CaseFixtures.operationId CliReplyFixtures.id)

                let subjects =
                    [
                        PartKind.Case, CaseId.value CliReplyFixtures.snapshot.CaseId, "case.close"
                        PartKind.Work, CaseId.value CliReplyFixtures.snapshot.CaseId, "work.update"
                        PartKind.Reminder, ReminderId.value reminderId, "reminder.create"
                    ]

                for kind, id, token in subjects do
                    let item =
                        { entry 1L with
                            Subject =
                                Some
                                    {
                                        PartKind = kind
                                        PartId = id
                                        Revision = revision
                                        Task = TaskId.ofLiteral token
                                    }
                        }

                    let act =
                        TimelineScreen.timelineEntry item
                        |> List.head
                        |> _.Entries
                        |> List.find (fun entry -> entry.Key = "act")

                    Expect.equal
                        act.Value
                        (PresentedValue.Message("task." + token + ".activity"))
                        "Work and reminder metadata cannot be relabelled as financial acts"

                    for language in LocalizationPolicy.languages do
                        let text =
                            ViewText.render
                                (RenderingContext.forLanguage language)
                                (TimelineScreen.rows true [ item ])
                            |> String.concat "\n"

                        Expect.stringContains
                            text
                            (ReplyTextFormat.label
                                (RenderingContext.forLanguage language)
                                ("task." + token + ".activity"))
                            "Actual per-entity labels render in all supported languages")
            testCase "retired history and activity verbs and API endpoints refuse" (fun () ->
                for verb in [ "history"; "activity" ] do
                    match
                        Grammar.prepare
                            (fun () -> "unused")
                            [ "case"; verb; "CC-5NRH-CGNQ-4TR4-80B2-30" ]
                    with
                    | Error [ UsageError.UnknownCommand(_, suggestions) ] ->
                        Expect.isFalse
                            (List.contains ("case " + verb) suggestions)
                            "Retired commands are never suggested as supported alternatives"
                    | other ->
                        failtestf
                            "Retired verb must be unknown: %A"
                            (Result.map (fun _ -> ()) other)

                    for endpoint in [ "case.history"; "case.activity" ] do
                        Expect.isNone
                            (Api.tryFind endpoint)
                            "Retired endpoints are absent from the API"

                Expect.equal
                    (ExitCode.value ExitCode.Usage)
                    64
                    "The executable usage exit code remains sixty-four"

                for operation in CommandGrammar.operations do
                    Expect.isFalse
                        (List.contains
                            (String.concat " " (CommandGrammar.words operation))
                            [ "case history"; "case activity" ])
                        "One command inventory excludes both retired verbs")
            testCase "global verb help lists only supported human commands" (fun () ->
                let help =
                    ContractDiscovery.helpTopic
                        (RenderingContext.forLanguage "en")
                        (CliTopic.Help HelpTopic.Verbs)

                Expect.stringContains
                    help
                    "claimgrind case timeline"
                    "The canonical timeline command is discoverable"

                for verb in [ "history"; "activity" ] do
                    Expect.isFalse
                        (help.Contains("claimgrind case " + verb))
                        "Retired commands are absent from the global verb list")
            testCase "timeline text pagination keeps technical entries behind details" (fun () ->
                for details in [ false; true ] do
                    let arguments = [ "--all" ] @ (if details then [ "--details" ] else [])

                    let code, text, errors, calls =
                        run
                            arguments
                            [
                                Outcome.Succeeded(page 2L (Some "second"))
                                Outcome.Succeeded(page 1L None)
                            ]

                    Expect.equal code 0 "Both timeline pages render successfully"
                    Expect.equal errors "" "No paging errors"
                    Expect.equal calls.Length 2 "The real page traversal follows the continuation"

                    Expect.stringContains
                        text
                        "Timeline author"
                        "Human attribution remains visible"

                    let operationId = OperationId.format (entry 1L).OperationId

                    Expect.equal
                        (text.Contains operationId)
                        details
                        "Technical operation identity is opt-in on every timeline page"

                    if details then
                        Expect.equal
                            (text.Split(operationId).Length - 1)
                            2
                            "The distinct operation identity appears once in each event’s details")
            testCase
                "all pages keep target filter and limit and emit exact JSON page frames"
                (fun () ->
                    let code, text, errors, calls =
                        run
                            [ "--all"; "--format"; "json"; "--filter"; "work"; "--limit"; "1" ]
                            [
                                Outcome.Succeeded(page 2L (Some "continuation"))
                                Outcome.Succeeded(page 1L None)
                            ]

                    Expect.equal code 0 "Traversal succeeds"
                    Expect.equal errors "" "No traversal errors"
                    Expect.equal calls.Length 2 "One exchange per core timeline page"

                    let requests =
                        calls
                        |> List.map (fun frame ->
                            Frames.value Api.caseTimeline frame |> Option.get)

                    Expect.equal
                        (requests |> List.map _.AfterCursor)
                        [ None; Some "continuation" ]
                        "Only the cursor advances"

                    for request in requests do
                        Expect.equal
                            request.Target
                            (CaseSelector.Reference "CC-5NRH-CGNQ-4TR4-80B2-30")
                            "Target is unchanged"

                        Expect.equal
                            request.Filter
                            (Some TimelineFilter.Work)
                            "The selected core filter is unchanged"

                        Expect.equal request.Limit 1 "Page size is unchanged"

                    let lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    Expect.equal lines.Length 2 "JSON is one exact result frame per page"

                    for line in lines do
                        Expect.isOk
                            (Frames.decode (Encoding.UTF8.GetBytes line))
                            "Each emitted page remains a structured reply frame")
            testCase
                "typed text renders the supplied event table and explicit disclosure states"
                (fun () ->
                    let changes =
                        [
                            TimelineChange.CaseField
                                {
                                    FieldName = BusinessField.Status
                                    Before = Some(CaseFieldValue.Status CaseStatus.Opened)
                                    After = Some(CaseFieldValue.Status CaseStatus.Closed)
                                }
                            TimelineChange.CaseMoney
                                {
                                    FieldName = BusinessField.PayableAmount
                                    Change =
                                        {
                                            Before = Some(DomainInputs.money "123456789.12" "EUR")
                                            After = Some(DomainInputs.money "0" "USD")
                                        }
                                }
                            TimelineChange.Lifecycle
                                {
                                    Before = Some Lifecycle.Active
                                    After = Lifecycle.Voided
                                }
                            TimelineChange.Responsibility { Before = Some actor; After = None }
                            TimelineChange.HandlingSummary
                                {
                                    Before = None
                                    After =
                                        Some(
                                            HandlingSummary.parse "First\nsecond"
                                            |> CaseBuilders.accepted
                                        )
                                }
                            TimelineChange.Reminder
                                {
                                    ReminderId =
                                        ReminderId.create CliReplyFixtures.id |> Option.get
                                    Action = None
                                    Due =
                                        Some
                                            {
                                                Before = Some(DomainInputs.date "2026-11-03")
                                                After = Some(DomainInputs.date "2026-11-04")
                                            }
                                    Kind = None
                                    DoneOn =
                                        Some
                                            {
                                                Before = None
                                                After = Some(DomainInputs.date "2026-11-04")
                                            }
                                    State =
                                        Some
                                            {
                                                Before = Some ReminderState.Pending
                                                After = Some ReminderState.Completed
                                            }
                                }
                        ]

                    let disclosed =
                        { entry 2L with
                            Changes =
                                TimelineChanges.Disclosed
                                    {
                                        Items = changes
                                        Overview =
                                            {
                                                Event = TimelineEvent.PartChanged PartKind.Case
                                                ActivitySubject = None
                                                Highlights = []
                                            }
                                    }
                        }

                    for language in [ "en"; "lv"; "ar" ] do
                        let value =
                            { page 2L None with
                                Items =
                                    [
                                        disclosed
                                        entry 1L
                                        { entry 1L with
                                            Changes = TimelineChanges.Erased
                                        }
                                    ]
                            }

                        let code, text, _, _ =
                            run [ "--language"; language; "--details" ] [ Outcome.Succeeded value ]

                        Expect.equal code 0 "Typed timeline text succeeds"

                        Expect.stringContains
                            text
                            (ReplyTextFormat.moneyWithScale
                                (RenderingContext.forLanguage language)
                                (DomainInputs.money "123456789.12" "EUR")
                                2)
                            "Exact old money survives the endpoint wire view."

                        Expect.stringContains
                            text
                            (ReplyTextFormat.moneyWithScale
                                (RenderingContext.forLanguage language)
                                (DomainInputs.money "0" "USD")
                                2)
                            "Exact new money survives."

                        Expect.stringContains
                            text
                            (ReplyTextFormat.date
                                (RenderingContext.forLanguage language)
                                (DomainInputs.date "2026-11-03"))
                            "Old date survives."

                        Expect.stringContains
                            text
                            (ReplyTextFormat.date
                                (RenderingContext.forLanguage language)
                                (DomainInputs.date "2026-11-04"))
                            "New date survives."

                        Expect.stringContains
                            text
                            "First\nsecond"
                            "Narrative paragraphs survive generic rendering."

                        Expect.stringContains
                            text
                            "Timeline author"
                            "Attribution is supplied by the table."

                        Expect.stringContains
                            text
                            (ReplyTextFormat.label
                                (RenderingContext.forLanguage language)
                                "task.case.close.activity")
                            "The supplied act is localized."

                        Expect.stringContains
                            text
                            (ReplyTextFormat.label
                                (RenderingContext.forLanguage language)
                                "label.changesWithheld")
                            "Withheld changes have an explicit localized state"

                        Expect.stringContains
                            text
                            (ReplyTextFormat.label
                                (RenderingContext.forLanguage language)
                                "label.changesErased")
                            "Erased changes are distinguished"

                        Expect.isFalse
                            (text.Contains "{\"" || text.Contains "\"kind\"")
                            "Text does not fall back to a JSON object")
            testCase
                "single page and refused traversal stop without inventing a continuation"
                (fun () ->
                    let code, _, _, calls =
                        run
                            [ "--format"; "json" ]
                            [
                                Outcome.Succeeded(page 2L (Some "continuation"))
                                Outcome.Succeeded(page 1L None)
                            ]

                    Expect.equal code 0 "Single page succeeds"
                    Expect.equal calls.Length 1 "Without --all the next cursor is not followed"

                    let code, _, _, calls =
                        run
                            [ "--all"; "--format"; "json" ]
                            [
                                Outcome.Succeeded(page 2L (Some "continuation"))
                                Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable)
                            ]

                    Expect.equal code (ExitCode.value ExitCode.Rejected) "A refusal is preserved"
                    Expect.equal calls.Length 2 "A refused continuation ends traversal")
        ]
