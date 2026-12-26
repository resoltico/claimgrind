namespace ClaimGrind.Application.Contracts

open System
open ClaimGrind.Domain

/// Read/review scopes publish the resolved retained identity, independently of authored selectors.
[<RequireQualifiedAccess>]
type GrantScope =
    | Installation
    | Case of CaseId * CaseReference

type ScopedGrant = Grant<GrantScope>

type PageRequest =
    {
        AfterCursor: string option
        Limit: int
    }

type GrantsRequest =
    {
        ActorId: Guid
        AfterCursor: string option
        Limit: int
    }

type PeopleHistoryRequest =
    {
        TargetActorId: Guid option
        AfterCursor: string option
        Limit: int
    }

type AccessRequestsRequest =
    {
        AfterCursor: string option
        Limit: int
        Traversal: ListTraversal option
    }

type CaseGetRequest = { Target: CaseSelector }

type OperationLookup = { OperationId: Guid }


type CaseListRequest =
    {
        Page: PageRequest
        Filter: CaseListFilter<string>
        Traversal: ListTraversal option
    }

type CaseSummarySelection =
    {
        Filter: CaseListFilter<string>
        GroupBy: CaseGrouping option
    }

type CaseSummaryRequest =
    {
        Selection: CaseSummarySelection
        Page: PageRequest
    }

module CaseSummaryRequest =
    let ungrouped filter =
        {
            Selection = { Filter = filter; GroupBy = None }
            Page =
                {
                    AfterCursor = None
                    Limit = Paging.DefaultPageSize
                }
        }

type CaseLookupRequest =
    {
        Target: CaseSelector
        AfterCursor: string option
        Limit: int
    }


type CaseNotesRequest =
    {
        Target: CaseSelector
        AfterCursor: string option
        Limit: int
    }

type ReminderListRequest =
    {
        View: ReminderView option
        Target: CaseSelector option
        State: ReminderStateSelection option
        Kind: ReminderKindSelection option
        DeadlineOutcome: DeadlineOutcome option
        Due: ReminderDue option
        Assignment: CaseAssignment option
        Text: string option
        AfterCursor: string option
        Limit: int
        IncludeInactive: bool option
        Traversal: ListTraversal option
    }

module ReminderListRequest =
    let empty =
        {
            View = None
            Target = None
            State = None
            Kind = None
            DeadlineOutcome = None
            Due = None
            Assignment = None
            Text = None
            AfterCursor = None
            Limit = Paging.DefaultPageSize
            IncludeInactive = None
            Traversal = None
        }

type WorkViewsRequest =
    {
        Cases: CaseListFilter<string> option
        Reminders: ReminderListRequest option
    }

module WorkViewsRequest =
    let overview = { Cases = None; Reminders = None }

type ReminderGetRequest =
    {
        Target: CaseSelector
        ReminderId: Guid
    }

/// Current profile names only; cursor and predicate bind the same admitted filter.
type ActorListRequest =
    {
        Role: Role option
        AfterCursor: string option
        Limit: int
        Text: string option
    }

type CasePaymentsRequest =
    {
        Target: CaseSelector
        AfterCursor: string option
        Limit: int
    }
