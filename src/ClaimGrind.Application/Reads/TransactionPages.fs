namespace ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Reads

open ClaimGrind.Application.Execution

open ClaimGrind.RecordFormat
open System
open System.Threading
open ClaimGrind.Application
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open Npgsql

module internal TransactionPages =
    type PeopleHistoryQuery =
        {
            TargetActorId: ActorId option
            BeforePosition: EffectPosition option
            Limit: int
        }

    type CaseQuery =
        {
            Selection: CaseSelection
            AfterPosition: CaseListPosition option
            Limit: int
        }

    let grantPageSql =
        let grantedAt = DatabaseSession.instantExpression "p.recorded_at"
        let reference = CaseIdentityReads.openingReference "g.case_id"
        ($"SELECT g.role,c.case_reference,g.case_id,{reference},{grantedAt},p.actor_id FROM claimgrind.grants g JOIN claimgrind.ledger p ON p.sequence=g.granted_sequence LEFT JOIN claimgrind.cases c USING(case_id) WHERE g.actor_id=$1 AND ($2::text IS NULL OR g.role>$2 OR (g.role=$2 AND $3::uuid IS NOT NULL AND (g.case_id>$3 OR g.case_id IS NULL))) ORDER BY g.role ASC,g.case_id ASC NULLS LAST LIMIT $4")

    let page limit position rows =
        let visible = List.truncate limit rows

        {
            Items = visible
            Next =
                if List.length rows > limit then
                    List.tryLast visible |> Option.map position
                else
                    None
        }

    let caseQuery (query: CaseQuery) =
        let key = "upper(c.case_reference COLLATE \"C\")"
        let referenceAfter = key + $" > {CaseSelectionSql.suffix 1} COLLATE \"C\""
        let timeParameter = CaseSelectionSql.suffix 2

        let afterDate column reference date =
            match date with
            | None -> [ $"{column} IS NULL AND {referenceAfter}" ], [| box reference |]
            | Some day ->
                [
                    $"{column} = {timeParameter}::date AND {referenceAfter}"
                    $"{column} > {timeParameter}::date"
                    $"{column} IS NULL"
                ],
                [| box reference; box (CalendarDate.format day) |]

        let order = CaseListFilter.effectiveOrder query.Selection.Filter

        let sorting =
            match order with
            | CaseListOrder.Reference -> key + " ASC"
            | CaseListOrder.Recent -> "c.changed_at DESC," + key + " ASC"
            | CaseListOrder.Received -> "c.received_on ASC NULLS LAST," + key + " ASC"
            | CaseListOrder.NextReminder -> "c.follow_up ASC NULLS LAST," + key + " ASC"

        let ranges, values =
            match order, query.AfterPosition with
            | _, None -> [], [||]
            | CaseListOrder.Reference, Some(CaseListPosition.Reference reference) ->
                [ referenceAfter ], [| box reference |]
            | CaseListOrder.Recent, Some(CaseListPosition.Recent(changedAt, reference)) ->
                [
                    $"c.changed_at = {timeParameter}::timestamptz AND {referenceAfter}"
                    $"c.changed_at < {timeParameter}::timestamptz"
                ],
                [| box reference; box changedAt |]
            | CaseListOrder.Received, Some(CaseListPosition.Received(date, reference)) ->
                afterDate "c.received_on" reference date
            | CaseListOrder.NextReminder, Some(CaseListPosition.FollowUp(date, reference)) ->
                afterDate "c.follow_up" reference date
            | _ ->
                invalidArg (nameof query) "The continuation position must match the selected order."

        let limit = CaseSelectionSql.suffix (values.Length + 1)
        let selection = CaseSelectionSql.predicate query.Selection
        let projection = Projections.caseColumns

        let sql =
            match ranges with
            | [] ->
                $"SELECT {projection} FROM claimgrind.cases c WHERE {selection} ORDER BY {sorting} LIMIT {limit}"
            | [ range ] ->
                $"SELECT {projection} FROM claimgrind.cases c WHERE {selection} AND ({range}) ORDER BY {sorting} LIMIT {limit}"
            | _ ->
                // Disjoint index ranges expose both the date seek and the reference seek at a tie.
                // Give each range one page of candidates before the final bounded order and limit.
                let candidates =
                    ranges
                    |> List.map (fun range ->
                        $"(SELECT c.* FROM claimgrind.cases c WHERE {selection} AND ({range}) ORDER BY {sorting} LIMIT {limit})")
                    |> String.concat " UNION ALL "

                $"SELECT {projection} FROM ({candidates}) c ORDER BY {sorting} LIMIT {limit}"

        let parameters =
            Array.concat
                [
                    CaseSelectionSql.parameters query.Selection
                    values
                    [| box (query.Limit + 1) |]
                ]

        sql, parameters

    // One ordered pass over selected IDs, canonical sort columns, and content presence.
    // Erasure can preserve the ID and order. The witness reads no private case contents.
    let caseTraversalWitness connection (selection: CaseSelection) (token: CancellationToken) =
        let sortValue =
            match (CaseListFilter.effectiveOrder selection.Filter) with
            | CaseListOrder.Reference -> "NULL::text"
            | CaseListOrder.Recent -> DatabaseSession.instantExpression "c.changed_at"
            | CaseListOrder.Received -> DatabaseSession.dateExpression "c.received_on"
            | CaseListOrder.NextReminder -> DatabaseSession.dateExpression "c.follow_up"

        let sql =
            "SELECT jsonb_build_array(c.case_id,upper(c.case_reference COLLATE \"C\"),c.snapshot IS NOT NULL,"
            + sortValue
            + $")::text FROM claimgrind.cases c WHERE {CaseSelectionSql.predicate selection} ORDER BY c.case_id"

        DatabaseSession.witness connection sql (CaseSelectionSql.parameters selection) token

    let cases connection installation (query: CaseQuery) token =
        task {
            let sql, parameters = caseQuery query
            let! rows = DatabaseSession.namedRows connection sql parameters token

            let selected =
                rows
                |> List.map (Projections.caseRow installation)
                |> page query.Limit (fun record ->
                    CaseListPosition.create
                        (CaseListFilter.effectiveOrder query.Selection.Filter)
                        record.Index.ChangedAt
                        record.Index.ReceivedOn
                        record.Index.FollowUp
                        (CaseReference.format record.Snapshot.Reference))
            // Load only visible parents' independently owned work; the lookahead remains financial-only.
            let! work =
                WorkStorage.summaries
                    connection
                    (selected.Items |> List.map _.CaseId)
                    query.Selection.DateBasis.BusinessDate
                    token

            return
                {
                    Items =
                        selected.Items
                        |> List.map (fun record ->
                            {
                                CasePageItem.Case = record
                                WorkSummary = Map.tryFind record.CaseId work
                            })
                    Next = selected.Next
                }
        }

    let peopleHistory connection cipher (query: PeopleHistoryQuery) token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT l.operation_id,e.effect_index FROM claimgrind.ledger_effects e JOIN claimgrind.ledger l ON l.sequence=e.operation_sequence WHERE e.aggregate_kind='PERSON' AND ($1::uuid IS NULL OR e.aggregate_id=$1) AND ($2::bigint IS NULL OR (e.operation_sequence,e.effect_index)<($2::bigint,$3::integer)) ORDER BY e.operation_sequence DESC,e.effect_index DESC LIMIT $4"
                    [|
                        DatabaseSession.parameter (query.TargetActorId |> Option.map ActorId.value)
                        DatabaseSession.parameter (
                            query.BeforePosition
                            |> Option.map (EffectPosition.sequence >> Sequence.value)
                        )
                        DatabaseSession.parameter (
                            query.BeforePosition |> Option.map EffectPosition.index
                        )
                        box (query.Limit + 1)
                    |]
                    token

            let! effects = StoredEntries.bind connection cipher rows token
            return page query.Limit (fun (entry: StoredEffect) -> entry.Position) effects
        }

    let actors connection text role after limit token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT actor_id,principal_kind,issuer,subject,enabled,display_name,contact FROM claimgrind.actors WHERE ($1::uuid IS NULL OR actor_id>$1) AND ($3::text IS NULL OR (display_name_search LIKE '%'||$3||'%' ESCAPE chr(92) OR contact_search LIKE '%'||$3||'%' ESCAPE chr(92))) AND ($4::text IS NULL OR EXISTS(SELECT 1 FROM claimgrind.grants assigned WHERE assigned.actor_id=actors.actor_id AND assigned.role=$4)) ORDER BY actor_id LIMIT $2"
                    [|
                        DatabaseSession.parameter (after |> Option.map ActorId.value)
                        box (limit + 1)
                        DatabaseSession.parameter (
                            text
                            |> Option.map (DirectorySearchText.value >> LikePattern.escapeLiteral)
                        )
                        DatabaseSession.parameter (role |> Option.map Role.token)
                    |]
                    token

            return rows |> List.map Projections.actorRow |> page limit (fun actor -> actor.ActorId)
        }

    let grants connection target (after: GrantPosition option) limit token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    grantPageSql
                    [|
                        box (ActorId.value target)
                        DatabaseSession.parameter (
                            after |> Option.map (fun value -> Role.token value.Role)
                        )
                        DatabaseSession.parameter (
                            after |> Option.bind _.CaseId |> Option.map CaseId.value
                        )
                        box (limit + 1)
                    |]
                    token

            let visible = rows |> List.map Projections.grantRow |> page limit snd

            return
                {
                    Items = visible.Items |> List.map fst
                    Next = visible.Next
                }
        }
