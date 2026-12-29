namespace ClaimGrind.Domain

open System

[<RequireQualifiedAccess>]
type HistoryAccess =
    | None
    | Summary
    | Full

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module HistoryAccess =
    let vocabulary =
        Vocabulary.ofUnion<HistoryAccess> "historyAccess" TokenCasing.ScreamingSnake None

/// The access/lifecycle snapshot used to disclose a timeline page, including an empty page.
[<RequireQualifiedAccess>]
type HistoryDisclosure =
    | Full
    | Summary
    | Erased

module HistoryDisclosure =
    let vocabulary =
        Vocabulary.ofUnion<HistoryDisclosure> "historyDisclosure" TokenCasing.ScreamingSnake None

    let ofAccess erased full =
        if erased then HistoryDisclosure.Erased
        elif full then HistoryDisclosure.Full
        else HistoryDisclosure.Summary

[<RequireQualifiedAccess>]
type CaseAssignment =
    | AssignedToMe
    | Unassigned

module CaseAssignment =
    let vocabulary =
        Vocabulary.ofUnion<CaseAssignment> "assignment" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

    let plan =
        function
        | CaseAssignment.AssignedToMe -> WorkSelection.Fact WorkPredicate.AssignedToRequester
        | CaseAssignment.Unassigned ->
            WorkSelection.All
                [
                    WorkSelection.Not(WorkSelection.Fact(WorkPredicate.Lifecycle Lifecycle.Erased))
                    WorkSelection.Fact WorkPredicate.Unassigned
                ]

[<RequireQualifiedAccess>]
type NextReminderTiming =
    | Overdue
    | Today
    | Upcoming
    | Unscheduled
    | Inactive

module NextReminderTiming =
    let vocabulary =
        Vocabulary.ofUnion<NextReminderTiming> "nextReminderTiming" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

    let plan value =
        let active timing =
            WorkSelection.All [ WorkSelection.activeOpen; WorkSelection.Fact timing ]

        match value with
        | NextReminderTiming.Inactive -> WorkSelection.Not WorkSelection.activeOpen
        | NextReminderTiming.Overdue -> active (WorkPredicate.NextDue ReminderDue.Overdue)
        | NextReminderTiming.Today -> active (WorkPredicate.NextDue ReminderDue.Today)
        | NextReminderTiming.Upcoming -> active (WorkPredicate.NextDue ReminderDue.Upcoming)
        | NextReminderTiming.Unscheduled -> active WorkPredicate.NoNextDue

    let at (today: DateOnly) lifecycle status (nextDue: CalendarDate option) =
        Vocabulary.all vocabulary
        |> List.find (fun value -> WorkSelection.timing today lifecycle status nextDue (plan value))

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module CaseListOrder =
    let vocabulary =
        Vocabulary.ofUnion<CaseListOrder> "caseOrder" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ListTraversal =
    let vocabulary =
        Vocabulary.ofUnion<ListTraversal> "listTraversal" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary

    let effective = Option.defaultValue ListTraversal.EndOnChange

[<Struct>]
type CaseSearchText = private CaseSearchText of string

module CaseSearchText =
    [<Literal>]
    let MaximumCharacters = 100

    /// The most stored texts one search request confirms. A query longer than the indexed pieces
    /// may have many candidates that do not contain it; a request examines at most this many and
    /// answers with the matches it found and a continuation, so no request does unbounded work.
    [<Literal>]
    let ConfirmationBudget = 2048

    /// The most cases in list order one search request walks to find candidates, so a query whose
    /// pieces are common is answered from a bounded stretch of the list, with a continuation.
    [<Literal>]
    let ExaminationBudget = 16384

    let maximumBytes = PartyName.MaximumBytes
    let formattingRanges = ScalarText.formattingRanges

    let value (CaseSearchText value) = value

    let parse raw =
        ScalarText.parse (Some maximumBytes) MaximumCharacters raw
        |> Result.bind (ScalarText.admit MaximumCharacters)
        |> Result.map (TextSearch.normalize >> CaseSearchText)

/// Literal current-name lookup shares the established NFKC/invariant-lower search meaning.
[<Struct>]
type DirectorySearchText = private DirectorySearchText of string

module DirectorySearchText =
    let MaximumCharacters = PartyName.MaximumCharacters
    let value (DirectorySearchText value) = value

    let parse raw =
        PartyName.parse raw
        |> Result.bind PartyName.admit
        |> Result.map (PartyName.format >> TextSearch.normalize >> DirectorySearchText)

    let matches query name =
        TextSearch.normalize name
        |> fun name -> name.Contains(value query, System.StringComparison.Ordinal)

type CaseListFilter<'text> =
    {
        Lifecycles: Lifecycle list
        Statuses: CaseStatus list
        Progress: CaseProgress list
        Text: 'text option
        Order: CaseListOrder option
        View: CaseView option
        ResponsibleActor: ActorId option
        Assignment: CaseAssignment option
        NextReminderTiming: NextReminderTiming option
        Dates: Map<CaseDateFilter, CalendarDate>
    }

[<RequireQualifiedAccess>]
type CaseSelectionIssue =
    | Text of Violation
    | ReversedRange of CaseDateFilter

module CaseListFilter =
    let effectiveOrder (filter: CaseListFilter<'text>) =
        filter.Order
        |> Option.defaultWith (fun () ->
            filter.View |> Option.defaultValue CaseView.All |> CaseView.defaultOrder)

    /// Independent supplied filters intersect; members of one filter are alternatives.
    let selection (filter: CaseListFilter<'text>) =
        let alternatives fact values =
            if List.isEmpty values then
                WorkSelection.All []
            else
                values |> List.map (fact >> WorkSelection.Fact) |> WorkSelection.Any

        WorkSelection.All
            [
                alternatives WorkPredicate.Lifecycle filter.Lifecycles
                alternatives WorkPredicate.Status filter.Statuses
                alternatives WorkPredicate.Progress filter.Progress
                filter.View
                |> Option.map CaseView.plan
                |> Option.defaultValue (WorkSelection.All [])
                filter.Assignment
                |> Option.map CaseAssignment.plan
                |> Option.defaultValue (WorkSelection.All [])
                filter.NextReminderTiming
                |> Option.map NextReminderTiming.plan
                |> Option.defaultValue (WorkSelection.All [])
                WorkSelection.Fact(WorkPredicate.Responsible filter.ResponsibleActor)
                for item in CaseDateFilter.all do
                    WorkSelection.Fact(WorkPredicate.CaseDate(item, Map.tryFind item filter.Dates))
            ]

    let create lifecycles statuses progress text order =
        {
            Lifecycles = lifecycles
            Statuses = statuses
            Progress = progress
            Text = text
            Order = order
            View = None
            ResponsibleActor = None
            Assignment = None
            NextReminderTiming = None
            Dates = Map.empty
        }

    let empty<'text> : CaseListFilter<'text> = create [] [] [] None None

    /// The person responsibility count and its offered list selection share this domain meaning.
    let activeOpen<'text> : CaseListFilter<'text> =
        let lifecycle, status = CaseState.actionable
        create [ lifecycle ] [ status ] [] None None

    let admit (input: CaseListFilter<string>) =
        let text =
            match input.Text with
            | None -> Ok None
            | Some raw ->
                CaseSearchText.parse raw
                |> Result.map Some
                |> Result.mapError CaseSelectionIssue.Text

        let reversed =
            CaseDateFilter.ranges
            |> List.tryPick (fun (lower, upper) ->
                match Map.tryFind lower input.Dates, Map.tryFind upper input.Dates with
                | Some start, Some finish when start > finish -> Some upper
                | _ -> None)

        text
        |> Result.bind (fun text ->
            match reversed with
            | Some upper -> Error(CaseSelectionIssue.ReversedRange upper)
            | None -> Ok text)
        |> Result.map (fun text ->
            create
                (input.Lifecycles |> List.distinct |> List.sort)
                (input.Statuses |> List.distinct |> List.sort)
                (input.Progress |> List.distinct |> List.sort)
                text
                input.Order
            |> fun filter ->
                { filter with
                    View = input.View
                    ResponsibleActor = input.ResponsibleActor
                    Assignment = input.Assignment
                    NextReminderTiming = input.NextReminderTiming
                    Dates = input.Dates
                })

    let matches (filter: CaseListFilter<CaseSearchText>) lifecycle status progress text =
        let allows choices candidate =
            List.isEmpty choices
            || (candidate |> Option.exists (fun value -> List.contains value choices))

        allows filter.Lifecycles (Some lifecycle)
        && allows filter.Statuses status
        && allows filter.Progress progress
        && (filter.Text
            |> Option.forall (fun query ->
                text
                |> Option.exists (fun (text: string) ->
                    text.Contains(CaseSearchText.value query, StringComparison.Ordinal))))
