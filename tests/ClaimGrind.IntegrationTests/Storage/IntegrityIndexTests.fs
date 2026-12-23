module ClaimGrind.IntegrationTests.IntegrityIndexTests

open System.Collections.Generic
open System.Text.Json
open Expecto
open Npgsql
open ClaimGrind.Application.Storage
open ClaimGrind.TestSupport
open ClaimGrind.IntegrationTests.DatabaseScenarios

// Storage checks that run on every write, rebuild or erasure must find the rows they look for by
// an index condition. A sequential scan, or a whole index read through a filter, makes each check
// grow with the whole table.

/// The tables a plan reads without an index condition.
let rec private unbounded (node: JsonElement) =
    [
        let named (property: string) =
            match node.TryGetProperty property with
            | true, value -> value.GetString() |> Option.ofObj
            | _ -> None

        let kind =
            node.GetProperty("Node Type").GetString()
            |> Option.ofObj
            |> Option.defaultValue ""

        let table =
            named "Relation Name"
            |> Option.orElse (named "Index Name")
            |> Option.defaultValue kind

        match kind with
        | "Seq Scan" -> yield table
        | "Index Scan"
        | "Index Only Scan"
        | "Bitmap Index Scan" when not (fst (node.TryGetProperty "Index Cond")) -> yield table
        | _ -> ()

        match node.TryGetProperty "Plans" with
        | true, children ->
            for child in children.EnumerateArray() do
                yield! unbounded child
        | _ -> ()
    ]

/// The JSON plans auto_explain reports, as client notices, for every statement a step runs.
let private explained (connection: NpgsqlConnection) (step: unit -> System.Threading.Tasks.Task) =
    task {
        let plans = List<string>()

        let collect =
            NoticeEventHandler(fun _ notice ->
                lock plans (fun () -> plans.Add notice.Notice.MessageText))

        let! _ =
            DatabaseSession.execute
                connection
                "LOAD 'auto_explain'; SET LOCAL auto_explain.log_min_duration=0; SET LOCAL auto_explain.log_nested_statements=on; SET LOCAL auto_explain.log_format=json; SET LOCAL auto_explain.log_level=notice; SET LOCAL client_min_messages=notice"
                [||]
                token

        connection.Notice.AddHandler collect

        try
            do! step ()
        finally
            connection.Notice.RemoveHandler collect

        let! _ =
            DatabaseSession.execute
                connection
                "SET LOCAL auto_explain.log_min_duration=-1"
                [||]
                token

        return
            [
                for message in plans do
                    let text = message.Substring(message.IndexOf '{')
                    use plan = JsonDocument.Parse text
                    let statement = plan.RootElement.GetProperty("Query Text").GetString()

                    for table in unbounded (plan.RootElement.GetProperty "Plan") do
                        yield table, string statement
            ]
    }

let private rows (connection: NpgsqlConnection) text =
    task {
        use command = connection.CreateCommand()
        command.CommandText <- text
        use! reader = command.ExecuteReaderAsync(token)
        let found = List<string * string>()

        while! reader.ReadAsync(token) do
            found.Add(reader.GetString 0, reader.GetString 1)

        return List.ofSeq found
    }

let private planOf (connection: NpgsqlConnection) query =
    task {
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT pg_temp.plan_of($1)"
        command.Parameters.Add(NpgsqlParameter(Value = query)) |> ignore
        let! plan = command.ExecuteScalarAsync(token)
        use document = JsonDocument.Parse(string plan)
        return unbounded (document.RootElement[0].GetProperty "Plan")
    }

/// Every deferred erasure check, in its erased and its live branch, reads by index condition.
let private deferredChecks (database: PostgresFixture.Database) =
    task {
        let! actor = erasureFixture database
        let! _ = erased database.Fixture actor
        use! connection = database.SuperuserSource.OpenConnectionAsync(token)
        use! transaction = connection.BeginTransactionAsync(token)
        let! cases = rows connection "SELECT case_id::text,state FROM claimgrind.cases"

        Expect.equal
            (cases |> List.map snd |> List.sort)
            [ "ACTIVE"; "ERASED" ]
            "One erased and one live case"

        let! _ = DatabaseSession.execute connection "SET LOCAL enable_seqscan=off" [||] token

        for caseId, _ in cases do
            let! changed =
                DatabaseSession.execute
                    connection
                    "UPDATE claimgrind.cases SET revision=revision WHERE case_id=$1::uuid"
                    [| box caseId |]
                    token

            Expect.equal changed 1 "The case row queues its deferred check"

        let! scanned =
            explained connection (fun () ->
                DatabaseSession.execute connection "SET CONSTRAINTS ALL IMMEDIATE" [||] token
                :> System.Threading.Tasks.Task)

        do! transaction.RollbackAsync(token)

        Expect.equal
            (scanned |> List.map fst |> List.distinct)
            []
            "Deferred erasure checks read these tables whole"
    }

/// Every foreign key whose referenced rows can be deleted or rekeyed finds its referencing rows
/// by index condition.
let private referenceChecks (database: PostgresFixture.Database) =
    task {
        use! connection = database.SuperuserSource.OpenConnectionAsync(token)
        use! transaction = connection.BeginTransactionAsync(token)

        // Ledger rows are never deleted and their keys never change, as their guards enforce,
        // so no foreign key check looks up the rows that reference them.
        let! checks =
            rows
                connection
                """SELECT c.conrelid::regclass::text||' '||c.conname::text,
                          format('SELECT 1 FROM ONLY %s x WHERE %s FOR KEY SHARE OF x', c.conrelid::regclass,
                                 string_agg(format('x.%I=$%s', a.attname, k.n), ' AND ' ORDER BY k.n))
                     FROM pg_constraint c CROSS JOIN LATERAL unnest(c.conkey) WITH ORDINALITY k(attnum,n)
                     JOIN pg_attribute a ON a.attrelid=c.conrelid AND a.attnum=k.attnum
                    WHERE c.contype='f' AND c.connamespace='claimgrind'::regnamespace
                      AND c.confrelid NOT IN ('claimgrind.ledger'::regclass,'claimgrind.ledger_effects'::regclass,
                                              'claimgrind.ledger_compartments'::regclass)
                    GROUP BY c.oid,c.conname,c.conrelid,c.confrelid ORDER BY 1"""

        Expect.isGreaterThan checks.Length 10 "The catalog lists the schema's foreign keys"
        let! _ = DatabaseSession.execute connection "SET LOCAL enable_seqscan=off" [||] token

        let! _ =
            DatabaseSession.execute
                connection
                "CREATE FUNCTION pg_temp.plan_of(query text) RETURNS SETOF json LANGUAGE plpgsql AS $plan$ BEGIN RETURN QUERY EXECUTE 'EXPLAIN (GENERIC_PLAN, FORMAT JSON) '||query; END $plan$"
                [||]
                token

        let scanned = List<string>()

        for name, query in checks do
            let! tables = planOf connection query

            if not tables.IsEmpty then
                scanned.Add name

        do! transaction.RollbackAsync(token)

        Expect.equal
            (List.ofSeq scanned)
            []
            "Foreign key checks read these referencing tables whole"
    }

[<Tests>]
let tests =
    testList
        "integrity check indexes"
        [
            testCaseAsync "deferred erasure checks read by index" (run deferredChecks)
            testCaseAsync "foreign key checks read referencing rows by index" (run referenceChecks)
        ]
