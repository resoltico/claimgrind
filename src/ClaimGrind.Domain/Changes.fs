namespace ClaimGrind.Domain

open System
open ClaimGrind.Domain.Changes

type LifecycleChange =
    {
        Before: Lifecycle option
        After: Lifecycle
    }

type ValueChange<'value> =
    {
        Before: 'value option
        After: 'value option
    }

type ReminderDifference =
    {
        ReminderId: ReminderId
        Action: ValueChange<ReminderAction> option
        Due: ValueChange<CalendarDate> option
        Kind: ValueChange<ReminderKind> option
        DoneOn: ValueChange<CalendarDate> option
        State: ValueChange<ReminderState> option
    }

type CaseFieldDifference =
    {
        FieldName: BusinessField
        Before: CaseFieldValue option
        After: CaseFieldValue option
    }

[<RequireQualifiedAccess>]
type PaymentDifference =
    | Recorded of PaymentEntry
    | Removed of PaymentEntry

module PaymentDifference =
    let entry =
        function
        | PaymentDifference.Recorded entry
        | PaymentDifference.Removed entry -> entry

/// A missing endpoint means that currency had no current transfers.
type BalanceDifference =
    {
        Currency: Currency
        Net: ValueChange<DecimalTotal>
    }

module BalanceDifference =
    [<Literal>]
    let MaximumPerEffect = 2

    let create currency (net: ValueChange<DecimalTotal>) =
        if net.Before = net.After then
            Error "A balance difference requires unequal endpoints."
        else
            Ok { Currency = currency; Net = net }

    let between before after =
        let currencies =
            Set.union (before |> Map.keys |> Set.ofSeq) (after |> Map.keys |> Set.ofSeq)

        currencies
        |> Set.toList
        |> List.choose (fun currency ->
            create
                currency
                {
                    Before = Map.tryFind currency before
                    After = Map.tryFind currency after
                }
            |> Result.toOption)

/// Typed review facts retain their authoritative values independently of presentation snapshots.
type CaseReviewChanges =
    {
        Lifecycle: LifecycleChange option
        Fields: CaseFieldDifference list
        Payments: PaymentDifference list
        Balances: BalanceDifference list
    }

type CaseMoneyDifference =
    {
        FieldName: BusinessField
        Change: ValueChange<Money>
    }

[<RequireQualifiedAccess>]
type TimelineChange =
    | CaseField of CaseFieldDifference
    | CaseMoney of CaseMoneyDifference
    | Lifecycle of LifecycleChange
    | Disposition of CaseDisposition
    | Responsibility of ValueChange<ActorRef>
    | HandlingSummary of ValueChange<HandlingSummary>
    | Reminder of ReminderDifference
    | Payment of PaymentDifference
    | Balances of BalanceDifference list
    | Note of removed: bool * NoteId * NoteText option
    | Attachment of withdrawn: bool * AttachmentId * AttachmentDisplay option
    | Party of PartyId * ValueChange<PartyContent>

/// A concise recorded event, not an instruction to perform an act.
[<RequireQualifiedAccess>]
type TimelineEvent =
    | PartChanged of PartKind
    | NoteRecorded of removed: bool
    | ResponsibilityAssigned of ActorRef
    | ResponsibilityCleared of ActorRef
    | WorkRecorded
    | HandlingSummaryAdded
    | HandlingSummaryChanged
    | HandlingSummaryCleared
    | ReminderPlanned of action: ReminderAction * due: CalendarDate
    | ReminderChanged of ReminderAction
    | ReminderCompleted of ReminderAction
    | ReminderCancelled of ReminderAction
    | ReminderReopened of action: ReminderAction * due: CalendarDate
    | ReminderCompletedAndPlanned of
        completedAction: ReminderAction *
        nextReminder: ReminderAction *
        nextDue: CalendarDate

[<RequireQualifiedAccess>]
type TimelineFacet =
    | Action
    | Due
    | State
    | Kind
    | DoneOn

module TimelineFacet =
    let vocabulary =
        Vocabulary.ofUnion<TimelineFacet> "timelineFacet" TokenCasing.ScreamingSnake None

    let all = Vocabulary.all vocabulary
    let token = Vocabulary.token vocabulary

[<RequireQualifiedAccess>]
type TimelineHighlight =
    | Change of index: int
    | Reminder of index: int * facets: TimelineFacet list

[<RequireQualifiedAccess>]
type ActivitySubjectKind =
    | ActOnly
    | Attachment
    | Payment
    | Decision
    | Reminder
    | Party
    | Note

[<RequireQualifiedAccess>]
type ActivitySubject =
    | Attachment of AttachmentName
    | Payment of Money * PaymentDirection
    | Decision of Money
    | Reminder of ReminderAction * CalendarDate
    | Party of PartyRole * PartyName option
    | NoteExcerpt of string

type TimelineOverview =
    {
        Event: TimelineEvent
        ActivitySubject: ActivitySubject option
        Highlights: TimelineHighlight list
    }

type TimelineDisclosure =
    {
        Items: TimelineChange list
        Overview: TimelineOverview
    }

module TimelineDisclosure =
    let private reminderFacet (difference: ReminderDifference) =
        function
        | TimelineFacet.Action -> difference.Action.IsSome
        | TimelineFacet.Due -> difference.Due.IsSome
        | TimelineFacet.State -> difference.State.IsSome
        | TimelineFacet.Kind -> difference.Kind.IsSome
        | TimelineFacet.DoneOn -> difference.DoneOn.IsSome

    let private rank =
        function
        | TimelineFacet.Action -> 0
        | TimelineFacet.Due -> 1
        | TimelineFacet.State -> 2
        | TimelineFacet.Kind -> 3
        | TimelineFacet.DoneOn -> 4

    /// Canonical selectors are a bounded mechanical projection, never a second source of business values.
    let resolve (disclosure: TimelineDisclosure) =
        let index =
            function
            | TimelineHighlight.Change index
            | TimelineHighlight.Reminder(index, _) -> index

        let selectors = disclosure.Overview.Highlights

        let ordered =
            selectors
            |> List.pairwise
            |> List.forall (fun (before, after) -> index before < index after)

        let rec collect accumulated =
            function
            | [] -> Ok(List.rev accumulated)
            | selector :: rest ->
                match
                    selector,
                    (if index selector < 0 then
                         None
                     else
                         List.tryItem (index selector) disclosure.Items)
                with
                | TimelineHighlight.Change _, Some(TimelineChange.Reminder _) ->
                    Error "A reminder highlight requires explicit facets."
                | TimelineHighlight.Change _, Some value -> collect (value :: accumulated) rest
                | TimelineHighlight.Reminder(_, facets), Some(TimelineChange.Reminder difference) when
                    not facets.IsEmpty
                    && (facets
                        |> List.pairwise
                        |> List.forall (fun (before, after) -> rank before < rank after))
                    && (facets |> List.forall (reminderFacet difference))
                    ->
                    let value =
                        TimelineChange.Reminder
                            { difference with
                                Action =
                                    if List.contains TimelineFacet.Action facets then
                                        difference.Action
                                    else
                                        None
                                Due =
                                    if List.contains TimelineFacet.Due facets then
                                        difference.Due
                                    else
                                        None
                                State =
                                    if List.contains TimelineFacet.State facets then
                                        difference.State
                                    else
                                        None
                                Kind =
                                    if List.contains TimelineFacet.Kind facets then
                                        difference.Kind
                                    else
                                        None
                                DoneOn =
                                    if List.contains TimelineFacet.DoneOn facets then
                                        difference.DoneOn
                                    else
                                        None
                            }

                    collect (value :: accumulated) rest
                | _ ->
                    Error
                        "A timeline highlight must select an existing value and canonical nonempty facets."

        if not ordered then
            Error "Timeline highlight indexes must be strictly increasing."
        else
            collect [] selectors

    let create items (overview: TimelineOverview) =
        let disclosure: TimelineDisclosure = { Items = items; Overview = overview }
        resolve disclosure |> Result.map (fun _ -> disclosure)

[<RequireQualifiedAccess>]
type TimelineChanges =
    | Disclosed of TimelineDisclosure
    | Withheld
    | Erased

type TimelineSubject =
    {
        Task: TaskId
        PartKind: PartKind
        PartId: Guid
        Revision: Revision
    }

type CaseTimelineEntry =
    {
        OperationId: OperationId
        Position: EffectPosition
        OperationHash: EntryHash
        Subject: TimelineSubject option
        RecordedAt: DateTimeOffset
        RecordedBy: ActorRef
        Changes: TimelineChanges
    }

[<RequireQualifiedAccess>]
type ChangeEntity =
    | Case
    | Work
    | Reminder of ReminderId
    | Party of PartyId

module ChangeEntity =
    let partKind =
        function
        | ChangeEntity.Case -> PartKind.Case
        | ChangeEntity.Work -> PartKind.Work
        | ChangeEntity.Reminder _ -> PartKind.Reminder
        | ChangeEntity.Party _ -> PartKind.Party

    let partId caseId =
        function
        | ChangeEntity.Case
        | ChangeEntity.Work -> CaseId.value caseId
        | ChangeEntity.Reminder id -> ReminderId.value id
        | ChangeEntity.Party id -> PartyId.value id

/// A conflict continuation retains the observed upper revision, even if later changes are accepted.
type ChangeRange =
    {
        Entity: ChangeEntity
        ExpectedRevision: Revision
        ActualRevision: Revision
    }

/// The database snapshot and installation zone define due state, never the display clock.
type WorkDateBasis =
    {
        ObservedAt: DateTimeOffset
        BusinessDate: DateOnly
        TimeZoneId: string
    }

/// A conflict's change page records the snapshot basis it was read at, so clients present its
/// instants in the installation zone.
type ChangePage =
    {
        Basis: WorkDateBasis
        Disclosure: HistoryDisclosure
        Entries: CaseTimelineEntry list
        NextCursor: string option
    }

[<RequireQualifiedAccess>]
type ConflictChanges =
    | Withheld
    | Page of ChangePage

type RevisionConflictInfo =
    private
        {
            CurrentRevision: Revision
            History: ConflictChanges option
            ReadableCase: CaseId option
        }

    member this.ActualRevision = this.CurrentRevision
    member this.Changes = this.History
    member this.ReadCaseId = this.ReadableCase

module RevisionConflictInfo =
    [<Literal>]
    let MaximumChanges = 50

    /// Pure decisions identify the revision; the authorized application snapshot supplies history.
    let at revision =
        {
            CurrentRevision = revision
            History = None
            ReadableCase = None
        }

    let offerCaseRead caseId conflict = { conflict with ReadableCase = caseId }

    let explain changes conflict =
        match changes with
        | ConflictChanges.Page page when page.Entries.Length > MaximumChanges ->
            invalidArg (nameof changes) "A conflict page exceeds its admission budget."
        | _ -> { conflict with History = Some changes }
