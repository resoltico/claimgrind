namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain

[<RequireQualifiedAccess>]
type EndpointKind =
    | Query
    | Command
    | Binary

[<RequireQualifiedAccess>]
type AttachmentRead =
    | Download
    | Preview

module AttachmentRead =
    let vocabulary =
        Vocabulary.ofUnion<AttachmentRead> "attachmentRead" TokenCasing.ScreamingSnake None

    let all = [ AttachmentRead.Download; AttachmentRead.Preview ]

    let offered previewCandidate =
        if previewCandidate then
            all
        else
            [ AttachmentRead.Download ]

/// These are use-case bounds, shared by transport admission and command acquisition.
type EndpointPage =
    {
        DefaultLimit: int
        MaximumLimit: int
        MaximumCursorCharacters: int
    }

type EndpointDeclaration =
    {
        Id: string
        Kind: EndpointKind
        Inputs: TaskInputDeclaration list
        Page: EndpointPage option
        Csv: bool
        /// Whether a person must approve it by signing in again. A change says so by its command.
        RequiresApproval: bool
    }

    member this.Paged = this.Page.IsSome
    member this.LabelId = "endpoint." + this.Id + ".label"
    member this.MeaningId = "endpoint." + this.Id + ".meaning"

module EndpointDeclarations =
    let private required input =
        TaskInputDeclaration.create TaskInputMode.Required input

    let private optional input =
        TaskInputDeclaration.create TaskInputMode.Optional input

    let private target input = TaskInputId.Target input
    let private field input = target (InputTarget.Field input)
    let private caseTarget = required (field BusinessField.CaseReference)

    let private page =
        [ optional (target InputTarget.Cursor); optional (target InputTarget.Limit) ]

    let private principal =
        [
            InputTarget.PrincipalKind
            InputTarget.PrincipalIssuer
            InputTarget.PrincipalSubject
        ]
        |> List.map (target >> required)

    let private worklist =
        [
            TaskInputId.Lifecycle
            TaskInputId.Status
            TaskInputId.Progress
            TaskInputId.CaseView
            TaskInputId.ResponsibleActorFilter
            TaskInputId.Assignment
            TaskInputId.NextReminderTiming
            TaskInputId.Order
            target InputTarget.Text
            yield! CaseDateFilter.all |> List.map TaskInputId.CaseDate
        ]
        |> List.map (fun input ->
            { optional input with
                Multiple =
                    List.contains
                        input
                        [ TaskInputId.Lifecycle; TaskInputId.Status; TaskInputId.Progress ]
            })

    let private paging cursor maximum fallback =
        Some
            {
                DefaultLimit = fallback
                MaximumLimit = maximum
                MaximumCursorCharacters = cursor
            }

    let private ordinaryPage =
        paging Paging.MaximumActorCursorCharacters Paging.MaximumPageSize Paging.DefaultPageSize

    let private query id inputs page csv =
        {
            Id = QueryTaskId.key id
            Kind = EndpointKind.Query
            Inputs =
                inputs
                |> List.map (fun input ->
                    { input with
                        Source = InputSource.Authored
                    })
            Page = page
            Csv = csv
            RequiresApproval = QueryTaskId.requiresApproval id
        }

    let queries =
        [
            query QueryTaskId.CaseGet [ caseTarget ] None false
            query QueryTaskId.CaseAssignees (caseTarget :: page) ordinaryPage false
            query QueryTaskId.CaseParties (caseTarget :: page) ordinaryPage false
            query
                QueryTaskId.CaseList
                (worklist @ [ optional TaskInputId.Traversal ] @ page)
                (paging
                    Paging.MaximumCaseCursorCharacters
                    Paging.MaximumPageSize
                    Paging.DefaultPageSize)
                true
            query
                QueryTaskId.CaseSummary
                (worklist @ [ optional TaskInputId.GroupBy ] @ page)
                (paging
                    Paging.MaximumCaseCursorCharacters
                    Paging.MaximumPageSize
                    Paging.DefaultPageSize)
                true
            query
                QueryTaskId.CaseTimeline
                (caseTarget :: optional TaskInputId.TimelineFilter :: page)
                (paging
                    Paging.MaximumTimelineCursorCharacters
                    Paging.MaximumPageSize
                    Paging.DefaultPageSize)
                true
            query QueryTaskId.CaseAttachments [ caseTarget ] None false
            query
                QueryTaskId.CaseNotes
                (caseTarget :: page)
                (paging
                    Paging.MaximumActorCursorCharacters
                    NotePaging.MaximumLimit
                    NotePaging.DefaultLimit)
                false
            query
                QueryTaskId.CasePayments
                (caseTarget :: page)
                (paging
                    Paging.MaximumActorCursorCharacters
                    PaymentPaging.MaximumLimit
                    PaymentPaging.DefaultLimit)
                false
            query
                QueryTaskId.ReminderList
                ([
                    optional TaskInputId.ReminderView
                    optional (field BusinessField.CaseReference)
                    optional TaskInputId.ReminderState
                    optional TaskInputId.ReminderDue
                    optional TaskInputId.ReminderKindFilter
                    optional TaskInputId.DeadlineOutcomeFilter
                    optional TaskInputId.Assignment
                    optional (target InputTarget.Text)
                    optional TaskInputId.Traversal
                    optional TaskInputId.IncludeInactive
                 ]
                 @ page)
                (paging
                    Paging.MaximumCaseCursorCharacters
                    Paging.MaximumPageSize
                    Paging.DefaultPageSize)
                true
            query
                QueryTaskId.ReminderGet
                [ caseTarget; required (target InputTarget.ReminderId) ]
                None
                false
            query
                QueryTaskId.WorkViews
                [ optional TaskInputId.CountCases; optional TaskInputId.CountReminders ]
                None
                false
            query QueryTaskId.OperationGet [ required (target InputTarget.OperationId) ] None false
            query
                QueryTaskId.PeopleList
                ([
                    optional (target InputTarget.DirectorySearch)
                    optional TaskInputId.RoleFilter
                 ]
                 @ page)
                ordinaryPage
                false
            query QueryTaskId.PeopleGrants (required TaskInputId.ActorId :: page) ordinaryPage false
            query QueryTaskId.PeopleHistory (optional TaskInputId.ActorId :: page) ordinaryPage true
            query
                QueryTaskId.PeopleRequests
                (optional TaskInputId.Traversal :: page)
                (paging
                    Paging.MaximumAccessRequestCursorCharacters
                    Paging.MaximumPageSize
                    Paging.DefaultPageSize)
                false
            query
                QueryTaskId.DisclosureTrail
                ([
                    optional TaskInputId.ActorId
                    optional TaskInputId.DisclosureCaseId
                    optional TaskInputId.DisclosureCaseReference
                    optional TaskInputId.DisclosureFromDate
                    optional TaskInputId.DisclosureThroughDate
                    optional TaskInputId.DisclosureKind
                    optional TaskInputId.DisclosureFrom
                    optional TaskInputId.DisclosureUntil
                 ]
                 @ page)
                (paging
                    Paging.MaximumDisclosureTrailCursorCharacters
                    Paging.MaximumPageSize
                    Paging.DefaultPageSize)
                false
            query QueryTaskId.Context [] None false
        ]

    let commands =
        CommandTaskId.all
        |> List.map (fun task ->
            let inputs =
                match task with
                | CommandTaskId.RequestAccess -> []
                | CommandTaskId.DismissAccessRequest -> principal
                | CommandTaskId.TerminateOwnSessions ->
                    [
                        required (target InputTarget.OperationId)
                        optional TaskInputId.SettleOnly
                        optional TaskInputId.ConfirmRetirement
                    ]
                | CommandTaskId.TerminatePersonSessions ->
                    [
                        required TaskInputId.ActorId
                        required (target InputTarget.OperationId)
                        optional TaskInputId.SettleOnly
                        optional TaskInputId.ConfirmRetirement
                    ]

            {
                Id = CommandTaskId.key task
                Kind = EndpointKind.Command
                Inputs =
                    inputs
                    |> List.map (fun input ->
                        { input with
                            Source = InputSource.Authored
                        })
                Page = None
                Csv = false
                RequiresApproval = false
            })

    let attachmentRead transfer =
        let id =
            match transfer with
            | AttachmentRead.Download -> "attachment.download"
            | AttachmentRead.Preview -> "attachment.preview"

        {
            Id = id
            Kind = EndpointKind.Binary
            Inputs = [ caseTarget; required (target InputTarget.AttachmentId) ]
            Page = None
            Csv = false
            RequiresApproval = false
        }

    let all = queries @ commands @ List.map attachmentRead AttachmentRead.all

    let private byId =
        all |> List.map (fun declaration -> declaration.Id, declaration) |> Map.ofList

    let find id = Map.tryFind id byId
