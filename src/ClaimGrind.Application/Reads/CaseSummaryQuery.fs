namespace ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Application
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat
open System

module internal CaseSummaryQuery =
    let private admitted =
        function
        | Ok value -> value
        | Error _ -> raise (RecordCorruptException "Invalid case aggregate.")

    type private ReportRow =
        {
            Group: CaseGroupKey option
            Count: int64
            Amounts: CaseCurrencyTotals option
        }

    let private total signed count amount =
        {
            CurrencyTotal.Amount =
                (if signed then
                     DecimalTotal.parseSigned
                 else
                     DecimalTotal.parse)
                    amount
                |> admitted
            Cases = count
        }

    // Applied after case selection in the report and after case pagination in the list.
    // Each selected case supplies at most one contribution per currency.
    let private contributions =
        """
    SELECT currency,sum(claimed) AS claimed,sum(payable) AS payable,sum(net) AS net
    FROM (
        SELECT c.claimed_currency AS currency,c.claimed_amount AS claimed,NULL::numeric AS payable,NULL::numeric AS net
        WHERE c.claimed_currency IS NOT NULL
        UNION ALL
        SELECT c.payable_currency,NULL,c.payable_amount,NULL WHERE c.payable_currency IS NOT NULL
        UNION ALL
        SELECT p.currency,NULL,NULL,p.paid-p.returned
        FROM claimgrind.case_payment_totals p WHERE p.case_id=c.case_id
    ) measures
    GROUP BY currency
"""

    let listContributions connection caseIds token =
        task {
            let sql =
                $"""
SELECT c.case_id,m.currency,m.claimed::text,m.payable::text,m.net::text
FROM claimgrind.cases c CROSS JOIN LATERAL ({contributions}) m
WHERE c.case_id=ANY($1::uuid[]) ORDER BY c.case_id,m.currency COLLATE "C"
"""

            let! rows =
                DatabaseSession.rows
                    connection
                    sql
                    [| box (caseIds |> List.map CaseId.value |> List.toArray) |]
                    token

            return
                rows
                |> List.groupBy (
                    DatabaseSession.value<Guid> 0 >> DatabaseSession.admitted CaseId.create
                )
                |> List.map (fun (id, rows) ->
                    let amount parse column row =
                        DatabaseSession.optional<string> column row
                        |> Option.map (parse >> admitted)

                    id,
                    rows
                    |> List.map (fun row ->
                        {
                            CaseCurrencyContribution.Currency =
                                DatabaseSession.value<string> 1 row |> Currency.parse |> admitted
                            Claimed = amount DecimalTotal.parse 2 row
                            Payable = amount DecimalTotal.parse 3 row
                            NetPaid = amount DecimalTotal.parseSigned 4 row
                        }))
                |> Map.ofList
        }

    let private group row =
        let lifecycle =
            (Vocabulary.tryParse Lifecycle.vocabulary) (DatabaseSession.value<string> 0 row)
            |> Option.defaultWith (fun () ->
                raise (RecordCorruptException "Invalid aggregate lifecycle."))

        let status =
            DatabaseSession.optional<string> 1 row
            |> Option.map (fun value ->
                (Vocabulary.tryParse CaseStatus.vocabulary) value
                |> Option.defaultWith (fun () ->
                    raise (RecordCorruptException "Invalid aggregate status.")))

        let progress =
            DatabaseSession.optional<string> 2 row
            |> Option.map (fun value ->
                (Vocabulary.tryParse CaseProgress.vocabulary) value
                |> Option.defaultWith (fun () ->
                    raise (RecordCorruptException "Invalid aggregate progress.")))

        let count = DatabaseSession.value<int64> 3 row

        {
            CaseCountGroup.Responsibility =
                DatabaseSession.optional<string> 4 row
                |> Option.map (fun value ->
                    Vocabulary.tryParse CaseAssignment.vocabulary value
                    |> Option.defaultWith (fun () ->
                        raise (RecordCorruptException "Invalid responsibility aggregate.")))
            NextReminderTiming =
                Vocabulary.tryParse
                    NextReminderTiming.vocabulary
                    (DatabaseSession.value<string> 5 row)
                |> Option.defaultWith (fun () ->
                    raise (RecordCorruptException "Invalid due aggregate."))
            Lifecycle = lifecycle
            Status = status
            Progress = progress
            Count = count

        }

    let private grouping =
        function
        | None -> "''::text", [||]
        | Some CaseGrouping.RegisteredMonth -> "to_char(c.registered_on,'YYYY-MM')", [||]
        | Some CaseGrouping.ReceivedMonth -> "to_char(c.received_on,'YYYY-MM')", [||]
        | Some CaseGrouping.ClosedMonth -> "to_char(c.closed_on,'YYYY-MM')", [||]
        | Some CaseGrouping.Outcome ->
            let parameter = CaseSelectionSql.suffix 1

            $"array_position({parameter}::text[],c.outcome)::text",
            [| box (Vocabulary.tokens ClosureOutcome.vocabulary |> List.toArray) |]
        | Some CaseGrouping.Responsible -> "c.responsible_actor::text", [||]
        | Some CaseGrouping.DaysOpen ->
            let bounds = DaysOpenBand.bounds |> List.map snd |> List.toArray
            let parameter = CaseSelectionSql.suffix 1

            let cases =
                DaysOpenBand.bounds
                |> List.mapi (fun index _ ->
                    $"WHEN (COALESCE(c.closed_on,$6::date)-c.registered_on) <= ({parameter}::integer[])[{index + 1}] THEN '{index + 1}'")
                |> String.concat " "

            $"CASE {cases} ELSE '{bounds.Length + 1}' END", [| box bounds |]

    let private invalid message = raise (RecordCorruptException message)

    let private actorId (value: string) =
        match System.Guid.TryParseExact(value, "D") with
        | true, id -> DatabaseSession.admitted ActorId.create id
        | _ -> invalid "Invalid reporting account."

    let private actorNames connection groupBy keys token =
        task {
            if groupBy <> Some CaseGrouping.Responsible then
                return Map.empty
            else
                let ids =
                    keys
                    |> List.filter ((<>) CaseReportPosition.missing)
                    |> List.distinct
                    |> List.map (actorId >> ActorId.value)

                if ids.IsEmpty then
                    return Map.empty
                else
                    let! rows =
                        DatabaseSession.rows
                            connection
                            "SELECT actor_id,principal_kind,issuer,subject,enabled,display_name,contact FROM claimgrind.actors WHERE actor_id=ANY($1::uuid[])"
                            [| box (List.toArray ids) |]
                            token

                    return
                        rows
                        |> List.map (Projections.actorRow >> Actor.currentReference)
                        |> List.map (fun actor -> actor.ActorId, actor)
                        |> Map.ofList
        }

    let private groupKey grouping accounts raw =
        let month raw =
            CaseMonth.parse raw |> admitted |> CaseGroupKey.Month

        match grouping, raw with
        | (CaseGrouping.RegisteredMonth | CaseGrouping.ReceivedMonth | CaseGrouping.ClosedMonth),
          Some value -> month value
        | CaseGrouping.Outcome, Some value ->
            CaseReportPosition.ranked value (Vocabulary.all ClosureOutcome.vocabulary)
            |> Option.map CaseGroupKey.Outcome
            |> Option.defaultWith (fun () -> invalid "Invalid reporting outcome.")
        | CaseGrouping.Responsible, Some value ->
            Map.tryFind (actorId value) accounts
            |> Option.map CaseGroupKey.Responsible
            |> Option.defaultWith (fun () -> invalid "Missing reporting account.")
        | CaseGrouping.DaysOpen, Some value ->
            CaseReportPosition.ranked value (Vocabulary.all DaysOpenBand.vocabulary)
            |> Option.map CaseGroupKey.DaysOpen
            |> Option.defaultWith (fun () -> invalid "Invalid number-of-days group.")
        | _, None ->
            MissingCaseGroup.forGrouping grouping
            |> Option.map CaseGroupKey.Missing
            |> Option.defaultWith (fun () -> invalid "Missing required report grouping key.")

    // Report pages promise stable aggregate content. Include the contribution of each
    // selected case and any reported responsible label. Scope filtering happens first.
    let witness connection selection groupBy token =
        let expression, parameters = grouping groupBy

        let responsibleLabel =
            if groupBy = Some CaseGrouping.Responsible then
                "(SELECT jsonb_build_array(a.display_name,a.enabled,a.principal_kind) FROM claimgrind.actors a WHERE a.actor_id=c.responsible_actor)"
            else
                "NULL::jsonb"

        let sql =
            $"""
SELECT jsonb_build_array(c.case_id,({expression}),({CaseSelectionSql.responsibility}),
       ({CaseSelectionSql.nextReminderTiming}),c.state,c.status,c.progress,({responsibleLabel}),
       (SELECT jsonb_agg(jsonb_build_array(m.currency,m.claimed,m.payable,m.net) ORDER BY m.currency COLLATE "C")
        FROM LATERAL ({contributions}) m))::text
FROM claimgrind.cases c WHERE {CaseSelectionSql.predicate selection} ORDER BY c.case_id
"""

        DatabaseSession.witness
            connection
            sql
            (Array.append (CaseSelectionSql.parameters selection) parameters)
            token

    let private readRows
        connection
        selection
        groupBy
        (after: CaseReportPosition option)
        limit
        token
        =
        task {
            let expression, groupParameters = grouping groupBy

            let parameter offset =
                CaseSelectionSql.suffix (groupParameters.Length + offset)

            let afterGroup, afterCurrency, fetch, overall =
                parameter 1, parameter 2, parameter 3, parameter 4

            let missing = parameter 5

            let parameters =
                Array.concat
                    [
                        CaseSelectionSql.parameters selection
                        groupParameters
                        [|
                            DatabaseSession.parameter (after |> Option.map _.GroupOrder)
                            DatabaseSession.parameter (after |> Option.map _.CurrencyOrder)
                            box (limit + 1)
                            box groupBy.IsNone
                            box CaseReportPosition.missing
                        |]
                    ]

            let predicate = CaseSelectionSql.predicate selection
            // Form scope once. Each contribution joins at its own grain before summation.
            let sql =
                $"""
WITH selected AS MATERIALIZED (
    SELECT c.case_id,c.state,c.status,c.progress,c.claimed_currency,c.claimed_amount,
           c.payable_currency,c.payable_amount,
           ({CaseSelectionSql.responsibility}) AS responsibility,({CaseSelectionSql.nextReminderTiming}) AS due,
           COALESCE(({expression}),{missing}::text) AS group_key
    FROM claimgrind.cases c WHERE {predicate}
), facets AS (
    SELECT state,status,progress,count(*) AS cases,responsibility,due
    FROM selected GROUP BY state,status,progress,responsibility,due
), amounts AS (
    SELECT c.group_key,m.currency,sum(m.claimed)::text AS claimed,count(m.claimed) AS claimed_cases,
           sum(m.payable)::text AS payable,count(m.payable) AS payable_cases,
           sum(m.net)::text AS net,count(m.net) AS net_cases
    FROM selected c CROSS JOIN LATERAL ({contributions}) m GROUP BY c.group_key,m.currency
), group_counts AS (
    SELECT group_key,count(*) AS cases FROM selected GROUP BY group_key
    UNION ALL
    SELECT '',0 WHERE {overall}::boolean AND NOT EXISTS (SELECT 1 FROM selected)
), report_page AS (
    SELECT g.group_key,COALESCE(a.currency,'') AS currency,g.cases,
           a.claimed,a.claimed_cases,a.payable,a.payable_cases,a.net,a.net_cases
    FROM group_counts g LEFT JOIN amounts a USING(group_key)
    WHERE {afterGroup}::text IS NULL OR
        (g.group_key COLLATE "C",COALESCE(a.currency,'') COLLATE "C") >
        ({afterGroup}::text COLLATE "C",{afterCurrency}::text COLLATE "C")
    ORDER BY g.group_key COLLATE "C",COALESCE(a.currency,'') COLLATE "C" LIMIT {fetch}
)
SELECT * FROM (
    SELECT state,status,progress,cases,responsibility,due,
           NULL::text AS group_key,NULL::text AS currency,
           NULL::text AS claimed,NULL::bigint AS claimed_cases,
           NULL::text AS payable,NULL::bigint AS payable_cases,NULL::text AS net,NULL::bigint AS net_cases
    FROM facets
    UNION ALL
    SELECT NULL,NULL,NULL,cases,NULL,NULL,group_key,currency,claimed,claimed_cases,payable,payable_cases,net,net_cases
    FROM report_page
) combined
ORDER BY group_key COLLATE "C" NULLS FIRST,currency COLLATE "C" NULLS FIRST
"""

            let! rows = DatabaseSession.rows connection sql parameters token

            let facets, reports =
                rows |> List.partition (DatabaseSession.optional<string> 6 >> Option.isNone)

            if reports.Length > limit + 1 then
                invalid "Report rows exceeded the PostgreSQL page bound."

            let keys = reports |> List.map (DatabaseSession.value<string> 6)
            let! names = actorNames connection groupBy keys token

            let position row =
                {
                    GroupOrder = DatabaseSession.value<string> 6 row
                    CurrencyOrder = DatabaseSession.value<string> 7 row
                }

            let data row =
                let key = position row

                let amount column signed =
                    DatabaseSession.optional<string> column row
                    |> Option.map (fun value ->
                        total signed (DatabaseSession.value<int64> (column + 1) row) value)

                let claimed, payable, netPaid = amount 8 false, amount 10 false, amount 12 true

                let amounts =
                    match key.CurrencyOrder, claimed, payable, netPaid with
                    | "", None, None, None -> None
                    | "", _, _, _ -> invalid "An amount row has no currency."
                    | currency, _, _, _ ->
                        Some
                            {
                                CaseCurrencyTotals.Currency = Currency.parse currency |> admitted
                                Claimed = claimed
                                Payable = payable
                                NetPaid = netPaid
                            }

                {
                    Group =
                        groupBy
                        |> Option.map (fun grouping ->
                            groupKey
                                grouping
                                names
                                (if key.GroupOrder = CaseReportPosition.missing then
                                     None
                                 else
                                     Some key.GroupOrder))
                    Count = DatabaseSession.value<int64> 3 row
                    Amounts = amounts
                }

            let counts = facets |> List.map group |> CaseWorklistCounts.fromGroups |> admitted

            return counts, List.map (fun row -> position row, data row) reports
        }

    let private maximumCachedRows = 128
    let private maximumCachedReports = 16
    let private cacheLifetime = TimeSpan.FromMinutes 1.
    let private cacheLock = obj ()

    let mutable private reports =
        Map.empty<
            string * string,
            DateTimeOffset * (CaseWorklistCounts * (CaseReportPosition * ReportRow) list)
         >

    let private page after limit (counts, rows) =
        let remaining =
            match after with
            | None -> rows
            | Some position ->
                rows
                |> List.filter (fun ((row: CaseReportPosition), _) ->
                    let group = String.CompareOrdinal(row.GroupOrder, position.GroupOrder)

                    group > 0
                    || (group = 0
                        && String.CompareOrdinal(row.CurrencyOrder, position.CurrencyOrder) > 0))

        let visible = List.truncate limit remaining

        let next =
            if remaining.Length > limit then
                List.tryLast visible |> Option.map fst
            else
                None

        let groups =
            visible
            |> List.groupBy (fun (position, _) -> position.GroupOrder)
            |> List.map (fun (_, members) ->
                let first = members.Head |> snd

                {
                    CaseSummaryGroup.Group = first.Group
                    Count = first.Count
                    Currencies = members |> List.choose (snd >> _.Amounts)
                })

        counts, groups, next

    let private prune observed =
        reports <-
            reports
            |> Map.filter (fun _ (stored, _) ->
                stored <= observed && observed - stored < cacheLifetime)

    let read connection selection groupBy after limit cacheKey observed token =
        task {
            let cached =
                lock cacheLock (fun () ->
                    prune observed
                    cacheKey |> Option.bind (fun key -> Map.tryFind key reports |> Option.map snd))

            match cached with
            | Some values -> return page after limit values
            | None ->
                let fill = cacheKey.IsSome && after.IsNone
                let fetch = if fill then maximumCachedRows else limit
                let! data = readRows connection selection groupBy after fetch token
                let _, rows = data

                match cacheKey with
                | Some key when fill && rows.Length <= maximumCachedRows ->
                    lock cacheLock (fun () ->
                        prune observed

                        if reports.Count >= maximumCachedReports then
                            let oldest = reports |> Map.toSeq |> Seq.minBy (snd >> fst) |> fst
                            reports <- Map.remove oldest reports

                        reports <- Map.add key (observed, data) reports)
                | _ -> ()

                // On a database miss the provider has already applied the continuation position.
                return page None limit data
        }
