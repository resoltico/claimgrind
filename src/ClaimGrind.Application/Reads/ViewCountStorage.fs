namespace ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts

/// Aggregate every view in one statement over the authorized snapshot, before any paging.
module internal ViewCountStorage =
    let countColumns views predicate =
        views
        |> List.indexed
        |> List.map (fun (index, view) ->
            $"count(*) FILTER(WHERE ({predicate view})) AS view{index}")
        |> String.concat ","

    let cases connection (selection: CaseSelection) token =
        task {
            // A count belongs to its view: it keeps the other filters but never the search text,
            // so no count is a total of search results.
            let selection =
                { selection with
                    Filter =
                        { selection.Filter with
                            View = None
                            Text = None
                        }
                }

            let columns = countColumns CaseView.all CaseSelectionSql.viewPredicate

            let! rows =
                DatabaseSession.namedRows
                    connection
                    ($"SELECT {columns} FROM claimgrind.cases c WHERE {CaseSelectionSql.predicate selection}")
                    (CaseSelectionSql.parameters selection)
                    token

            let row = List.exactlyOne rows

            return
                CaseView.all
                |> List.mapi (fun index view ->
                    {
                        CaseViewCount.View = view
                        Count = DatabaseSession.namedValue<int64> ($"view{index}") row
                    })
        }

    let reminderPredicate view =
        ReminderView.plan view |> CaseSelectionSql.selectionPredicate
