namespace ClaimGrind.Presentation

open System
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ScreenEntries

module WorkViewsScreen =
    let caseKey view = "CASE:" + CaseView.token view
    let reminderKey view = "REMINDER:" + ReminderView.token view

    let labelId token = "view." + token + ".label"

    let workViews (reply: WorkViews) =
        let cases =
            reply.CaseViews
            |> List.map (fun item ->
                let token = CaseView.token item.View
                count token (labelId token) item.Count)

        let reminders =
            reply.ReminderViews
            |> List.map (fun item ->
                let token = ReminderView.token item.View
                count token (labelId token) item.Count)

        [ section "label.cases" cases; section "label.reminders" reminders ]


    let caseProminence =
        function
        | CaseView.NeedsAttention
        | CaseView.Mine
        | CaseView.Overdue
        | CaseView.DueToday
        | CaseView.All -> Prominence.Primary
        | _ -> Prominence.Secondary

    let reminderProminence =
        function
        | ReminderView.Pending
        | ReminderView.Mine
        | ReminderView.Overdue
        | ReminderView.Today
        | ReminderView.Upcoming -> Prominence.Primary
        | ReminderView.Completed
        | ReminderView.Cancelled -> Prominence.Secondary

    let private caseLink (request: WorkViewsRequest) view =
        let filter = request.Cases |> Option.defaultValue CaseListFilter.empty

        Link.CaseList
            {
                ConsistentSnapshot = None
                Page =
                    {
                        AfterCursor = None
                        Limit = Paging.DefaultPageSize
                    }
                Filter = { filter with View = Some view }
            }

    let private reminderLink (request: WorkViewsRequest) view =
        let filter = request.Reminders |> Option.defaultValue ReminderListRequest.empty

        Link.ReminderList
            { filter with
                View = Some view
                AfterCursor = None
                Limit = Paging.DefaultPageSize
            }

    let private columns =
        [
            {
                Column.Key = "area"
                Joins = None
                TextJoins = None
                LabelId = "label.workArea"
                Prominence = Prominence.Primary
                IsMoney = false
            }
            {
                Column.Key = "view"
                Joins = None
                TextJoins = None
                LabelId = "label.views"
                Prominence = Prominence.Primary
                IsMoney = false
            }
            {
                Column.Key = "count"
                Joins = None
                TextJoins = None
                LabelId = "label.total"
                Prominence = Prominence.Secondary
                IsMoney = false
            }
        ]


    let private rows request (reply: WorkViews) =
        let caseRows =
            reply.CaseViews
            |> List.map (fun item ->
                {
                    Choice = None
                    RegionRow.Key = caseKey item.View
                    Transfers = []
                    Recommended = None
                    Prominence = Some(caseProminence item.View)
                    Link = Some(caseLink request item.View)
                    Actions = []
                    Values =
                        [
                            PresentedValue.Message "label.cases"
                            PresentedValue.Message(labelId (CaseView.token item.View))
                            PresentedValue.Count item.Count
                        ]
                    Detail = None
                })

        let reminderRows =
            reply.ReminderViews
            |> List.map (fun item ->
                {
                    Choice = None
                    RegionRow.Key = reminderKey item.View
                    Transfers = []
                    Recommended = None
                    Prominence = Some(reminderProminence item.View)
                    Link = Some(reminderLink request item.View)
                    Actions = []
                    Values =
                        [
                            PresentedValue.Message "label.reminders"
                            PresentedValue.Message(labelId (ReminderView.token item.View))
                            PresentedValue.Count item.Count
                        ]
                    Detail = None
                })

        caseRows, reminderRows

    let private table role title rows =
        region
            role
            title
            (RegionContent.Table
                {
                    Columns = columns
                    Rows = rows
                    Groups = []
                    Sections = []
                    Meter = None
                })
        |> withEmpty "empty.workViews"

    let view request (reply: WorkViews) =
        let caseRows, reminderRows = rows request reply

        let navigation =
            [
                match WorkViewCounts.casesNeedingAttention reply with
                | Some value -> yield count "cases" "label.cases" value
                | None -> ()
                match WorkViewCounts.remindersNeedingAttention reply with
                | Some value -> yield count "reminders" "label.reminders" value
                | None -> ()
            ]

        Screen.create
            [
                if not navigation.IsEmpty then
                    yield entryRegion RegionRole.Context None navigation
                yield
                    table
                        RegionRole.Results
                        (Some "section.viewCounts.label")
                        (caseRows @ reminderRows)
            ]

    let queueCounts (request: WorkViewsRequest) (value: WorkViews) (screen: Screen) =
        if value.CaseViews.IsEmpty && value.ReminderViews.IsEmpty then
            screen
        else
            let cases, reminders = rows request value

            Screen.withRegions
                (screen.Regions
                 @ [
                     table
                         RegionRole.ViewCounts
                         (Some "section.viewCounts.label")
                         (cases @ reminders)
                 ])
                screen

    let document request (value: WorkViews) =
        let links =
            (value.CaseViews
             |> List.map (fun item ->
                 NamedLink.create
                     (labelId (CaseView.token item.View))
                     LinkRelation.View
                     (caseLink request item.View)))
            @ (value.ReminderViews
               |> List.map (fun item ->
                   NamedLink.create
                       (labelId (ReminderView.token item.View))
                       LinkRelation.View
                       (reminderLink request item.View)))

        HumanDocument.snapshot
            value.Basis
            (view request value)
            DocumentSubject.List
            []
            links
            None
            HumanDisclosure.Current
            None
