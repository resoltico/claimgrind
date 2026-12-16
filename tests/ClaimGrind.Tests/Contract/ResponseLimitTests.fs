module ClaimGrind.Tests.ResponseLimitTests

open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.TestSupport

open ClaimGrind.Json

open System
open Expecto
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

let private id = Guid.Parse "d0000000-0000-7000-8000-000000000001"
let private reference = String('A', 32)
let private instant = DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero)
let private maximum = 9007199254740991L

let private fields length : CaseFields =
    {
        Handling =
            Handling.Closed
                {
                    Outcome = ClosureOutcome.Settled
                    Note = None
                }
        Registration =
            CaseFixtures.registration (
                ClaimGrind.TestSupport.DomainInputs.registrationWith
                    [
                        BusinessField.PolicyNumber, (String(char 1, length))
                        BusinessField.InsurerClaimReference, (String(char 1, length))
                        BusinessField.ClaimedAmount, ("999999999999999999.999")
                    ]
                    (DomainInputs.registration)
            )
        Finance = FinancialPosition.undecided
    }

let private snapshot length : CaseSnapshot =
    {
        CaseId = CaseFixtures.caseId (System.Guid.Parse "20000000-0000-7000-8000-000000000001")
        Reference = CaseFixtures.reference reference
        Revision = CaseFixtures.revision maximum
        State = CaseState.Voided(fields length)
    }

let private receipt disclosure : OperationReceipt =
    {
        OperationId = (CaseFixtures.operationId (id))
        Position =
            {
                Sequence = CaseFixtures.sequence maximum
                EntryHash =
                    (String('a', 64)
                     |> System.Convert.FromHexString
                     |> EntryHash.ofBytes
                     |> Option.get)
            }
        RecordedAt = instant
        Basis =
            {
                ObservedAt = instant
                BusinessDate = DateOnly.FromDateTime instant.UtcDateTime
                TimeZoneId = "Etc/UTC"
            }
        RecordedBy =
            AuthorityRef.Actor(
                ClaimGrind.TestSupport.DomainInputs.actorReference ((CaseFixtures.actorId (id)))
            )
        Subject =
            ReceiptSubject.Case
                {
                    CaseId =
                        CaseFixtures.caseId (
                            System.Guid.Parse "20000000-0000-7000-8000-000000000001"
                        )
                    Reference = CaseFixtures.reference reference
                    Revision = CaseFixtures.revision maximum
                    Act = (TaskId.ofLiteral "case.amendRegistration")
                    Snapshot = disclosure
                }
    }

let private peopleFixture () =
    let prefix = "https://issuer.example/"

    let principal =
        PrincipalKey.human (prefix + String('+', 2048 - prefix.Length)) (String('"', 255))
        |> Result.defaultWith (string >> failwith)

    let actor: Actor =
        {
            ActorId = (CaseFixtures.actorId (id))
            Principal = principal
            Enabled = false
            Profile = None
        }

    let grant: ScopedGrant =
        {
            Role = Role.PaymentRecorder
            Scope = GrantScope.Case(CaseFixtures.caseId id, CaseFixtures.reference reference)
        }

    actor, grant

let private boundedPeople () =
    let actor, grant = peopleFixture ()

    let actors count =
        Codec.encode
            Api.peopleList.Output
            (RepresentationReply.Data(
                Outcome.Succeeded
                    {
                        Basis = DomainInputs.workBasis
                        Items = List.replicate count (ActorReviewItem.ofActor [] actor)
                        NextCursor = Some(String('A', Cursors.MaximumTokenCharacters))
                    }
            ))

    let grants count =
        Codec.encode
            Api.peopleGrants.Output
            (RepresentationReply.Data(
                Outcome.Succeeded
                    {
                        Revision = Revision.first
                        Basis = DomainInputs.workBasis
                        Actor = ActorReviewItem.ofActor [] actor
                        Offers = []
                        Controls = []
                        ProfileSeed = None
                        CanTerminateSessions = false
                        Items =
                            List.replicate
                                count
                                {
                                    GrantReadModel.Controls = []
                                    Role = grant.Role
                                    Scope = grant.Scope
                                    GrantedAt = DomainInputs.workBasis.ObservedAt
                                    GrantedBy =
                                        AuthorityRef.Actor(
                                            DomainInputs.actorReference actor.ActorId
                                        )
                                }
                        NextCursor = Some(String('A', Cursors.MaximumTokenCharacters))
                    }
            ))

    Expect.isLessThan
        (actors 50).Length
        ClaimGrind.Wire.Limits.MaximumResponseBytes
        "Maximal admitted actor headers fit"

    Expect.isLessThan
        (grants 50).Length
        ClaimGrind.Wire.Limits.MaximumResponseBytes
        "Maximal scoped grants and target header fit"

    Expect.throws (fun () -> actors 51 |> ignore) "Actor overproduction refuses, never truncates"
    Expect.throws (fun () -> grants 51 |> ignore) "Grant overproduction refuses, never truncates"

let private timelineLimit () =
    let required =
        function
        | Ok value -> value
        | Error problem -> failtestf "Budget fixture must be representable: %A" problem

    let person number character =
        {
            ActorId =
                CaseFixtures.actorId (
                    ClaimGrind.TestSupport.OperationIds.numberedAt
                        (DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero))
                        number
                )
            DisplayName =
                DisplayName.Named(
                    PartyName.parse (String(character, PartyName.MaximumBytes)) |> required
                )
            PrincipalKind = PrincipalKind.Human
            Availability = ActorAvailability.Available
        }

    let changes =
        [
            TimelineChange.Responsibility
                {
                    Before = Some(person 2 (char 2))
                    After = Some(person 3 (char 3))
                }
            TimelineChange.HandlingSummary
                {
                    Before =
                        Some(
                            HandlingSummary.parse (String(char 4, HandlingSummary.MaximumBytes))
                            |> required
                        )
                    After =
                        Some(
                            HandlingSummary.parse (String(char 5, HandlingSummary.MaximumBytes))
                            |> required
                        )
                }
        ]

    let entry =
        {
            CaseTimelineEntry.OperationId = CaseFixtures.operationId id
            Position =
                EffectPosition.create (receipt SnapshotDisclosure.Withheld).Position.Sequence 0
                |> Option.get
            OperationHash = (receipt SnapshotDisclosure.Withheld).Position.EntryHash
            Subject =
                Some
                    {
                        PartKind = PartKind.Work
                        PartId = id
                        Revision = CaseFixtures.revision maximum
                        Task = TaskId.ofLiteral "work.update"
                    }
            RecordedAt = instant
            RecordedBy = person 1 (char 1)
            Changes =
                TimelineChanges.Disclosed
                    {
                        Items = changes
                        Overview =
                            {
                                Event = TimelineEvent.ResponsibilityAssigned(person 3 (char 3))
                                ActivitySubject = None
                                Highlights = [ TimelineHighlight.Change 1 ]
                            }
                    }
        }

    let bytes =
        Codec.encode
            Api.caseTimeline.Output
            (RepresentationReply.Data(
                Outcome.Succeeded
                    {
                        CaseTimelinePage.Disclosure = HistoryDisclosure.Full
                        AttachmentDisclosure = Sequence.zero
                        Basis = DomainInputs.workBasis
                        CaseId = CaseFixtures.caseId id
                        Reference = CaseFixtures.reference reference
                        Items = List.replicate Paging.MaximumTimelinePageSize entry
                        NextCursor = Some(String('A', Cursors.MaximumTokenCharacters))
                    }
            ))

    Expect.isLessThan
        bytes.Length
        Limits.MaximumResponseBytes
        "The complete reply with its view fits the 4 MiB transport cap."

    Expect.isOk
        (Codec.decode Limits.MaximumResponseBytes Api.caseTimeline.Output bytes)
        "The actual maximal page decodes under the public limit"

    let conflict =
        Refusal.RevisionConflict(
            RevisionConflictInfo.at (CaseFixtures.revision maximum)
            |> RevisionConflictInfo.explain (
                ConflictChanges.Page
                    {
                        Basis = ClaimGrind.TestSupport.DomainInputs.workBasis
                        Disclosure = HistoryDisclosure.Full
                        Entries = List.replicate Paging.MaximumTimelinePageSize entry
                        NextCursor = Some(String('A', Cursors.MaximumTokenCharacters))
                    }
            )
        )

    let conflictBytes =
        CliReplies.encodeData
            Api.operationExecute
            {
                ExecuteReply.OperationId = id
                Outcome = ExecuteResult.Rejected conflict
            }

    Expect.isLessThan
        conflictBytes.Length
        Limits.MaximumResponseBytes
        "Full-detail initial conflict pages preserve the same response cap."

    Expect.isOk
        (Codec.decode Limits.MaximumResponseBytes Api.operationExecute.Output conflictBytes)
        "The complete conflict view decodes within the unchanged response cap."

let private reminderTimelineLimit () =
    let required =
        function
        | Ok value -> value
        | Error problem -> failtestf "Budget fixture refused: %A" problem

    let actor =
        {
            ActorRef.ActorId = CaseFixtures.actorId id
            DisplayName =
                DisplayName.Named(
                    PartyName.parse (String(char 1, PartyName.MaximumBytes)) |> required
                )
            PrincipalKind = PrincipalKind.Human
            Availability = ActorAvailability.Available
        }

    let oldAction =
        ReminderAction.parse (String(char 2, ReminderAction.MaximumBytes)) |> required

    let nextReminder =
        ReminderAction.parse (String(char 3, ReminderAction.MaximumBytes)) |> required

    let first = ReminderId.ofOperationId (CaseFixtures.operationId id)

    let next =
        ReminderId.ofOperationId (
            CaseFixtures.operationId (Guid.Parse "d0000000-0000-7000-8000-000000000001")
        )

    let due = CaseFixtures.date "2026-11-05"

    let updated =
        TimelineChange.Reminder
            {
                ReminderId = first
                Action =
                    Some
                        {
                            Before = Some oldAction
                            After = Some nextReminder
                        }
                Due = Some { Before = Some due; After = Some due }
                Kind = None
                DoneOn = None
                State = None
            }

    let completed =
        TimelineChange.Reminder
            {
                ReminderId = first
                Action = None
                Due = None
                Kind = None
                DoneOn = None
                State =
                    Some
                        {
                            Before = Some ReminderState.Pending
                            After = Some ReminderState.Completed
                        }
            }

    let planned =
        TimelineChange.Reminder
            {
                ReminderId = next
                Action =
                    Some
                        {
                            Before = None
                            After = Some nextReminder
                        }
                Due = Some { Before = None; After = Some due }
                Kind = None
                DoneOn = None
                State =
                    Some
                        {
                            Before = None
                            After = Some ReminderState.Pending
                        }
            }

    for kind, event, changes, highlights, _ in
        [
            (TaskId.ofLiteral "reminder.update"),
            TimelineEvent.ReminderChanged nextReminder,
            [ updated ],
            [ TimelineHighlight.Reminder(0, [ TimelineFacet.Action; TimelineFacet.Due ]) ],
            None
            (TaskId.ofLiteral "reminder.completeAndPlanNext"),
            TimelineEvent.ReminderCompletedAndPlanned(oldAction, nextReminder, due),
            [ completed; planned ],
            [],
            Some(next, Revision.first)
        ] do
        let entry =
            {
                CaseTimelineEntry.OperationId = CaseFixtures.operationId id
                Position =
                    EffectPosition.create (receipt SnapshotDisclosure.Withheld).Position.Sequence 0
                    |> Option.get
                OperationHash = (receipt SnapshotDisclosure.Withheld).Position.EntryHash
                Subject =
                    Some
                        {
                            PartKind = PartKind.Reminder
                            PartId = ReminderId.value first
                            Revision = Revision.first
                            Task = kind
                        }
                RecordedAt = instant
                RecordedBy = actor
                Changes =
                    TimelineDisclosure.create
                        changes
                        {
                            Event = event
                            ActivitySubject = None
                            Highlights = highlights
                        }
                    |> required
                    |> TimelineChanges.Disclosed
            }

        let reply =
            Outcome.Succeeded
                {
                    CaseTimelinePage.Disclosure = HistoryDisclosure.Full
                    AttachmentDisclosure = Sequence.zero
                    Basis = DomainInputs.workBasis
                    CaseId = CaseFixtures.caseId id
                    Reference = CaseFixtures.reference reference
                    Items = List.replicate Paging.MaximumTimelinePageSize entry
                    NextCursor = None
                }

        let bytes = Codec.encode Api.caseTimeline.Output (RepresentationReply.Data reply)

        Expect.isLessThan
            bytes.Length
            Limits.MaximumResponseBytes
            "The complete reminder timeline reply with its view fits the transport cap."

        Expect.isOk
            (Codec.decode Limits.MaximumResponseBytes Api.caseTimeline.Output bytes)
            "Both maximal fifty-entry reminder pages decode"

let private attachmentListLimit () =
    let required =
        function
        | Some value -> value
        | None -> failtest "The attachment fixture must be representable."

    let name = AttachmentName.parse (String('Å', 58) + ".png") |> required

    let delivery =
        AttachmentIntent.create
            name
            26_214_400L
            (AttachmentDigest.parse (String('f', 64)) |> required)
        |> required

    let recorder =
        {
            ActorRef.ActorId = CaseFixtures.actorId id
            DisplayName =
                DisplayName.Named(
                    PartyName.parse (String(char 1, PartyName.MaximumBytes))
                    |> Result.defaultWith (fun _ -> failtest "The recorder must be representable.")
                )
            PrincipalKind = PrincipalKind.Human
            Availability = ActorAvailability.Available
        }

    let page count =
        {
            AttachmentPage.Basis = DomainInputs.workBasis
            CaseId = CaseFixtures.caseId id
            CaseReference = CaseFixtures.reference reference
            Disclosure = CaseFixtures.sequence maximum
            CanAdd = true
            // Overestimate the row cost with a full filename, repeated escaped recorder, both
            // transfer controls, and same-name IDs. Each row uses the maximum file-length digits.
            Items =
                List.init count (fun index ->
                    {
                        AttachmentRow.AttachmentId =
                            Guid.Parse(sprintf "a0000000-0000-7000-8000-%012d" index)
                            |> AttachmentId.create
                            |> required
                        Delivery = delivery
                        RecordedAt = instant
                        RecordedBy = recorder
                        CanWithdraw = true
                        CanPreview = true
                    })
        }

    let encode count =
        let document = AttachmentsScreen.document (page count)

        Codec.encode
            Api.caseAttachments.Output
            (RepresentationReply.Human
                {
                    Outcome = HumanReadOutcome.Succeeded document
                })

    let bytes = encode 100

    Expect.isLessThan
        bytes.Length
        Limits.MaximumResponseBytes
        "The complete attachment table fits the existing response byte ceiling."

    match Codec.decode Limits.MaximumResponseBytes Api.caseAttachments.Output bytes with
    | Ok(RepresentationReply.Human {
                                       Outcome = HumanReadOutcome.Succeeded document
                                   }) ->
        let table =
            document.Screen.Regions
            |> List.pick (fun region ->
                match region.Role, region.Content with
                | RegionRole.Attachments, RegionContent.Table table -> Some table
                | _ -> None)

        Expect.hasLength table.Rows 100 "The complete page round-trips without truncation"
        Expect.isEmpty table.Groups "The attachment table is ungrouped"
    | other -> failtestf "Expected a complete HUMAN attachment list: %A" other

    Expect.throws (fun () -> encode 101 |> ignore) "Attachment table overproduction refuses"

    let encodeOrdinary count =
        let attachment =
            (AttachmentsScreen.document (page count)).Screen.Regions
            |> List.find (fun region -> region.Role = RegionRole.Attachments)

        Screen.create
            [
                { attachment with
                    Role = RegionRole.Results
                }
            ]
        |> Codec.encode ScreenCodecs.screen

    let ordinary = encodeOrdinary 50

    Expect.isOk
        (Codec.decode Limits.MaximumResponseBytes ScreenCodecs.screen ordinary)
        "An ordinary fifty-row table still round-trips"

    Expect.throws (fun () -> encodeOrdinary 51 |> ignore) "Ordinary table overproduction refuses"


[<Tests>]
let tests =
    testList
        "bounded response codecs"
        [
            testCase "people headers and grants have actual bounded codecs" boundedPeople
            testCase
                "the complete HUMAN attachment quota fits the response limit"
                attachmentListLimit
            testCase "maximal full timeline page and view fit the response limit" timelineLimit
            testCase
                "fifty maximal reminder event contexts fit alongside full differences"
                reminderTimelineLimit
        ]
