namespace ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

/// A query constructor owns both its endpoint and its typed input.
[<RequireQualifiedAccess>]
type Link =
    | Context
    | CaseGet of CaseGetRequest
    | CaseAssignees of CaseLookupRequest
    | CaseParties of CaseLookupRequest
    | CaseList of CaseListRequest
    | CaseSummary of CaseSummaryRequest
    | CaseTimeline of CaseTimelineRequest
    | CaseAttachments of CaseGetRequest
    | CaseNotes of CaseNotesRequest
    | CasePayments of CasePaymentsRequest
    | ReminderList of ReminderListRequest
    | ReminderGet of ReminderGetRequest
    | WorkViews
    | OperationGet of OperationLookup
    | OperationLookupForm
    | PeopleList of ActorListRequest
    | PeopleGrants of GrantsRequest
    | PeopleHistory of PeopleHistoryRequest
    | PeopleRequests of PageRequest
    | DisclosureTrail of DisclosureTrailRequest

module Link =
    let endpoint =
        function
        | Link.Context -> QueryTaskId.Context
        | Link.CaseGet _ -> QueryTaskId.CaseGet
        | Link.CaseAssignees _ -> QueryTaskId.CaseAssignees
        | Link.CaseParties _ -> QueryTaskId.CaseParties
        | Link.CaseList _ -> QueryTaskId.CaseList
        | Link.CaseSummary _ -> QueryTaskId.CaseSummary
        | Link.CaseTimeline _ -> QueryTaskId.CaseTimeline
        | Link.CaseAttachments _ -> QueryTaskId.CaseAttachments
        | Link.CaseNotes _ -> QueryTaskId.CaseNotes
        | Link.CasePayments _ -> QueryTaskId.CasePayments
        | Link.ReminderList _ -> QueryTaskId.ReminderList
        | Link.ReminderGet _ -> QueryTaskId.ReminderGet
        | Link.WorkViews -> QueryTaskId.WorkViews
        | Link.OperationGet _
        | Link.OperationLookupForm -> QueryTaskId.OperationGet
        | Link.PeopleList _ -> QueryTaskId.PeopleList
        | Link.PeopleGrants _ -> QueryTaskId.PeopleGrants
        | Link.PeopleHistory _ -> QueryTaskId.PeopleHistory
        | Link.PeopleRequests _ -> QueryTaskId.PeopleRequests
        | Link.DisclosureTrail _ -> QueryTaskId.DisclosureTrail

    let caseById id =
        Link.CaseGet { Target = CaseSelector.Id id }

    let remindersForCase target =
        Link.ReminderList
            {
                ConsistentSnapshot = None
                View = None
                Target = Some target
                State = Some ReminderStateSelection.Any
                Kind = None
                DeadlineOutcome = None
                Due = None
                Assignment = None
                Text = None
                AfterCursor = None
                Limit = Paging.DefaultPageSize
                IncludeInactive = Some true
            }

    let person id =
        Link.PeopleGrants
            {
                ActorId = ActorId.value id
                AfterCursor = None
                Limit = Paging.DefaultPageSize
            }

    let caseList view =
        Link.CaseList
            {
                ConsistentSnapshot = None
                Page =
                    {
                        AfterCursor = None
                        Limit = Paging.DefaultPageSize
                    }
                Filter =
                    { CaseListFilter.empty<string> with
                        View = view
                    }
            }

    let reminderList view =
        Link.ReminderList
            {
                ConsistentSnapshot = None
                View = Some view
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
            }

[<RequireQualifiedAccess>]
type LinkRelation =
    | OpenCase
    | FollowUp
    | Attachments
    | View

module LinkRelation =
    let vocabulary =
        Vocabulary.ofUnion<LinkRelation> "linkRelation" TokenCasing.ScreamingSnake None

type NamedLink =
    {
        Relation: LinkRelation
        LabelId: string
        Link: Link
    }

module NamedLink =
    let create label relation link =
        {
            NamedLink.Relation = relation
            LabelId = label
            Link = link
        }
