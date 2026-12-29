module ClaimGrind.IntegrationTests.PrivilegeMatrixTests

open System.Threading
open Expecto
open ClaimGrind.Application.Storage
open ClaimGrind.TestSupport

let private token = CancellationToken.None

/// Every privilege that any role other than the object's owner holds on the claimgrind schema,
/// its relations, columns and functions, PUBLIC included. An object with no ACL contributes its
/// PostgreSQL default, so a function created without a REVOKE shows up as PUBLIC EXECUTE.
let private catalog =
    """
    WITH objects AS (
        SELECT 'schema' AS kind, n.nspname::text AS name, n.nspacl AS acl, n.nspowner AS owner, 'n'::"char" AS default_kind
        FROM pg_catalog.pg_namespace n WHERE n.nspname='claimgrind'
        UNION ALL
        SELECT CASE c.relkind WHEN 'S' THEN 'sequence' WHEN 'v' THEN 'view' ELSE 'table' END,
               c.relname::text, c.relacl, c.relowner,
               CASE c.relkind WHEN 'S' THEN 's' ELSE 'r' END::"char"
        FROM pg_catalog.pg_class c
        WHERE c.relnamespace='claimgrind'::regnamespace AND c.relkind IN ('r','p','v','m','S','f')
        UNION ALL
        SELECT 'function', p.oid::regprocedure::text, p.proacl, p.proowner, 'f'::"char"
        FROM pg_catalog.pg_proc p WHERE p.pronamespace='claimgrind'::regnamespace
    ), relation_grants AS (
        SELECT o.kind, o.name,
               CASE WHEN a.grantee=0 THEN 'PUBLIC' ELSE pg_catalog.pg_get_userbyid(a.grantee)::text END AS grantee,
               a.privilege_type::text AS privilege
        FROM objects o
        CROSS JOIN LATERAL pg_catalog.aclexplode(COALESCE(o.acl, pg_catalog.acldefault(o.default_kind, o.owner))) a
        WHERE a.grantee<>o.owner
    ), column_grants AS (
        SELECT 'column', c.relname || '.' || t.attname,
               CASE WHEN a.grantee=0 THEN 'PUBLIC' ELSE pg_catalog.pg_get_userbyid(a.grantee)::text END,
               a.privilege_type::text
        FROM pg_catalog.pg_attribute t
        JOIN pg_catalog.pg_class c ON c.oid=t.attrelid
        CROSS JOIN LATERAL pg_catalog.aclexplode(t.attacl) a
        WHERE c.relnamespace='claimgrind'::regnamespace AND t.attacl IS NOT NULL AND a.grantee<>c.relowner
    )
    SELECT * FROM relation_grants UNION ALL SELECT * FROM column_grants
    ORDER BY 1, 2, 3, 4
    """

/// The reviewed matrix. Adding an object, a grant or a grantee changes this list on purpose.
let private expected: (string * string * string * string) list =
    [
        "column", "browser_flow_order.position", "claimgrind_runtime", "UPDATE"
        "column", "browser_flow_order.termination_floor", "claimgrind_runtime", "UPDATE"
        "function", "claimgrind.advance_expiry_frontier(bigint)", "claimgrind_runtime", "EXECUTE"
        "function", "claimgrind.claim_session(text)", "claimgrind_runtime", "EXECUTE"
        "function",
        "claimgrind.create_session(text,text,bytea,uuid,uuid,bigint,text,timestamp with time zone,timestamp with time zone,double precision)",
        "claimgrind_runtime",
        "EXECUTE"
        "function",
        "claimgrind.end_expired_sessions(timestamp with time zone,integer)",
        "claimgrind_runtime",
        "EXECUTE"
        "function", "claimgrind.end_principal_sessions(text[])", "claimgrind_runtime", "EXECUTE"
        "function", "claimgrind.end_sessions(text[])", "claimgrind_runtime", "EXECUTE"
        "function", "claimgrind.renew_session(text,bytea)", "claimgrind_runtime", "EXECUTE"
        "function",
        "claimgrind.settle_credential_publications(timestamp with time zone,double precision)",
        "claimgrind_runtime",
        "EXECUTE"
        "function",
        "claimgrind.touch_session(text,timestamp with time zone)",
        "claimgrind_runtime",
        "EXECUTE"
        "function",
        "claimgrind.append_operation(uuid,bigint,bytea,bytea,smallint,uuid,uuid,timestamp with time zone,date,text,text,jsonb,jsonb,jsonb,bytea,bytea,bytea)",
        "claimgrind_runtime",
        "EXECUTE"
        "function",
        "claimgrind.append_disclosure(uuid,timestamp with time zone,uuid,text,uuid,uuid,text,text,boolean,boolean,text,text,integer,integer,uuid[],uuid[],bigint,bytea,bytea,bytea,bytea)",
        "claimgrind_runtime",
        "EXECUTE"
        "function", "claimgrind.lock_disclosure_head()", "claimgrind_runtime", "EXECUTE"
        "function", "claimgrind.digest_observed_at()", "claimgrind_runtime", "EXECUTE"
        "function", "claimgrind.disclosure_trail_upper_bound()", "claimgrind_runtime", "EXECUTE"
        "function", "claimgrind.erasure_relationships(uuid)", "claimgrind_runtime", "EXECUTE"
        "function", "claimgrind.is_interchange_text(text)", "claimgrind_runtime", "EXECUTE"
        "function", "claimgrind.lock_ledger_head()", "claimgrind_runtime", "EXECUTE"
        "function", "claimgrind.register_mode()", "claimgrind_runtime", "EXECUTE"
        "function",
        "claimgrind.prune_digest_attempts(date,integer)",
        "claimgrind_runtime",
        "EXECUTE"
        "function",
        "claimgrind.prune_disclosure_trail(timestamp with time zone,integer)",
        "claimgrind_runtime",
        "EXECUTE"
        "function",
        "claimgrind.read_disclosure_trail(uuid,uuid,text,timestamp with time zone,timestamp with time zone,timestamp with time zone,bigint,bigint,integer)",
        "claimgrind_runtime",
        "EXECUTE"
        "function", "claimgrind.reserve_encryptions(uuid,bigint)", "claimgrind_runtime", "EXECUTE"
        "schema", "claimgrind", "claimgrind_runtime", "USAGE"
        "table", "access_request", "claimgrind_runtime", "DELETE"
        "table", "access_request", "claimgrind_runtime", "INSERT"
        "table", "access_request", "claimgrind_runtime", "SELECT"
        "table", "access_request", "claimgrind_runtime", "UPDATE"
        "table", "access_request_generation", "claimgrind_runtime", "SELECT"
        "table", "actors", "claimgrind_runtime", "INSERT"
        "table", "actors", "claimgrind_runtime", "SELECT"
        "table", "actors", "claimgrind_runtime", "UPDATE"
        "table", "attachment_blobs", "claimgrind_runtime", "SELECT"
        "table", "attachment_references", "claimgrind_runtime", "SELECT"
        "table", "baseline_identity", "claimgrind_runtime", "SELECT"
        "table", "browser_flow_order", "claimgrind_runtime", "SELECT"
        "table", "browser_flows", "claimgrind_runtime", "DELETE"
        "table", "browser_flows", "claimgrind_runtime", "INSERT"
        "table", "browser_flows", "claimgrind_runtime", "SELECT"
        "table", "browser_session_cuts", "claimgrind_runtime", "DELETE"
        "table", "browser_session_cuts", "claimgrind_runtime", "INSERT"
        "table", "browser_session_cuts", "claimgrind_runtime", "SELECT"
        "table", "browser_session_cuts", "claimgrind_runtime", "UPDATE"
        "table", "case_attachments", "claimgrind_runtime", "SELECT"
        "table", "case_links", "claimgrind_runtime", "INSERT"
        "table", "case_links", "claimgrind_runtime", "SELECT"
        "table", "case_links", "claimgrind_runtime", "UPDATE"
        "table", "case_parties", "claimgrind_runtime", "INSERT"
        "table", "case_parties", "claimgrind_runtime", "SELECT"
        "table", "case_parties", "claimgrind_runtime", "UPDATE"
        "table", "case_payment_totals", "claimgrind_runtime", "DELETE"
        "table", "case_payment_totals", "claimgrind_runtime", "INSERT"
        "table", "case_payment_totals", "claimgrind_runtime", "SELECT"
        "table", "case_payment_totals", "claimgrind_runtime", "UPDATE"
        "table", "case_payments", "claimgrind_runtime", "INSERT"
        "table", "case_payments", "claimgrind_runtime", "SELECT"
        "table", "case_payments", "claimgrind_runtime", "UPDATE"
        "table", "case_work", "claimgrind_runtime", "INSERT"
        "table", "case_work", "claimgrind_runtime", "SELECT"
        "table", "case_work", "claimgrind_runtime", "UPDATE"
        "table", "cases", "claimgrind_runtime", "INSERT"
        "table", "cases", "claimgrind_runtime", "SELECT"
        "table", "cases", "claimgrind_runtime", "UPDATE"
        "table", "credential_publications", "claimgrind_runtime", "SELECT"
        "table", "digest_retention", "claimgrind_runtime", "SELECT"
        "table", "digest_runs", "claimgrind_runtime", "INSERT"
        "table", "digest_runs", "claimgrind_runtime", "SELECT"
        "table", "digest_runs", "claimgrind_runtime", "UPDATE"
        "table", "disclosure_retention", "claimgrind_runtime", "SELECT"
        "table", "encryption_generations", "claimgrind_runtime", "SELECT"
        "table", "grants", "claimgrind_runtime", "DELETE"
        "table", "grants", "claimgrind_runtime", "INSERT"
        "table", "grants", "claimgrind_runtime", "SELECT"
        "table", "installation", "claimgrind_runtime", "SELECT"
        "table", "ledger", "claimgrind_runtime", "SELECT"
        "table", "ledger_compartments", "claimgrind_runtime", "SELECT"
        "table", "ledger_effects", "claimgrind_runtime", "SELECT"
        "table", "ledger_head", "claimgrind_runtime", "SELECT"
        "table", "ledger_link_coverage", "claimgrind_runtime", "SELECT"
        "table", "ledger_link_dependencies", "claimgrind_runtime", "SELECT"
        "table", "notes", "claimgrind_runtime", "INSERT"
        "table", "notes", "claimgrind_runtime", "SELECT"
        "table", "notes", "claimgrind_runtime", "UPDATE"
        "table", "recovery_generation", "claimgrind_runtime", "SELECT"
        "table", "register_maintenance", "claimgrind_runtime", "SELECT"
        "table", "reminders", "claimgrind_runtime", "INSERT"
        "table", "reminders", "claimgrind_runtime", "SELECT"
        "table", "reminders", "claimgrind_runtime", "UPDATE"
        "table", "session_termination_results", "claimgrind_runtime", "DELETE"
        "table", "session_termination_results", "claimgrind_runtime", "INSERT"
        "table", "session_termination_results", "claimgrind_runtime", "SELECT"
        "table", "sessions", "claimgrind_runtime", "SELECT"
        // Administration: no ownership, no TRIGGER or TRUNCATE, no seal read, operator append only.
        "column", "browser_flow_order.position", "claimgrind_admin", "UPDATE"
        "column", "encryption_generations.active", "claimgrind_admin", "UPDATE"
        "column", "installation.wrapped_data_key", "claimgrind_admin", "UPDATE"
        "column", "recovery_generation.credential_floor", "claimgrind_admin", "UPDATE"
        "column", "recovery_generation.generation", "claimgrind_admin", "UPDATE"
        "column", "recovery_generation.primary_id", "claimgrind_admin", "UPDATE"
        "column", "recovery_generation.reopen_pending", "claimgrind_admin", "UPDATE"
        "column", "register_maintenance.generation", "claimgrind_admin", "UPDATE"
        "column", "register_maintenance.pause_id", "claimgrind_admin", "UPDATE"
        "column", "register_maintenance.publication_generation", "claimgrind_admin", "UPDATE"
        "function", "claimgrind.advance_expiry_frontier(bigint)", "claimgrind_admin", "EXECUTE"
        "function",
        "claimgrind.append_operator_operation(uuid,bigint,bytea,bytea,smallint,uuid,timestamp with time zone,text,text,jsonb,jsonb,jsonb,bytea,bytea)",
        "claimgrind_admin",
        "EXECUTE"
        "function", "claimgrind.is_interchange_text(text)", "claimgrind_admin", "EXECUTE"
        "function", "claimgrind.lock_ledger_head()", "claimgrind_admin", "EXECUTE"
        "function",
        "claimgrind.settle_credential_publications(timestamp with time zone,double precision)",
        "claimgrind_admin",
        "EXECUTE"
        "function",
        "claimgrind.repair_attachment_payload(uuid,uuid,bigint,integer,bigint,bytea,bytea)",
        "claimgrind_admin",
        "EXECUTE"
        "function", "claimgrind.reserve_encryptions(uuid,bigint)", "claimgrind_admin", "EXECUTE"
        "schema", "claimgrind", "claimgrind_admin", "USAGE"
        "table", "access_request", "claimgrind_admin", "DELETE"
        "table", "access_request", "claimgrind_admin", "SELECT"
        "table", "access_request_generation", "claimgrind_admin", "SELECT"
        "table", "actors", "claimgrind_admin", "DELETE"
        "table", "actors", "claimgrind_admin", "INSERT"
        "table", "actors", "claimgrind_admin", "SELECT"
        "table", "actors", "claimgrind_admin", "UPDATE"
        "table", "attachment_blobs", "claimgrind_admin", "SELECT"
        "table", "attachment_references", "claimgrind_admin", "SELECT"
        "table", "baseline_identity", "claimgrind_admin", "SELECT"
        "table", "browser_flow_order", "claimgrind_admin", "SELECT"
        "table", "browser_flows", "claimgrind_admin", "DELETE"
        "table", "browser_flows", "claimgrind_admin", "SELECT"
        "table", "browser_session_cuts", "claimgrind_admin", "DELETE"
        "table", "browser_session_cuts", "claimgrind_admin", "SELECT"
        "table", "case_attachments", "claimgrind_admin", "DELETE"
        "table", "case_attachments", "claimgrind_admin", "INSERT"
        "table", "case_attachments", "claimgrind_admin", "SELECT"
        "table", "case_links", "claimgrind_admin", "DELETE"
        "table", "case_links", "claimgrind_admin", "INSERT"
        "table", "case_links", "claimgrind_admin", "SELECT"
        "table", "case_links", "claimgrind_admin", "UPDATE"
        "table", "case_parties", "claimgrind_admin", "DELETE"
        "table", "case_parties", "claimgrind_admin", "INSERT"
        "table", "case_parties", "claimgrind_admin", "SELECT"
        "table", "case_parties", "claimgrind_admin", "UPDATE"
        "table", "case_payment_totals", "claimgrind_admin", "DELETE"
        "table", "case_payment_totals", "claimgrind_admin", "INSERT"
        "table", "case_payment_totals", "claimgrind_admin", "SELECT"
        "table", "case_payment_totals", "claimgrind_admin", "UPDATE"
        "table", "case_payments", "claimgrind_admin", "DELETE"
        "table", "case_payments", "claimgrind_admin", "INSERT"
        "table", "case_payments", "claimgrind_admin", "SELECT"
        "table", "case_payments", "claimgrind_admin", "UPDATE"
        "table", "case_work", "claimgrind_admin", "DELETE"
        "table", "case_work", "claimgrind_admin", "INSERT"
        "table", "case_work", "claimgrind_admin", "SELECT"
        "table", "case_work", "claimgrind_admin", "UPDATE"
        "table", "cases", "claimgrind_admin", "DELETE"
        "table", "cases", "claimgrind_admin", "INSERT"
        "table", "cases", "claimgrind_admin", "SELECT"
        "table", "cases", "claimgrind_admin", "UPDATE"
        "table", "credential_publications", "claimgrind_admin", "SELECT"
        "table", "digest_retention", "claimgrind_admin", "SELECT"
        "table", "digest_runs", "claimgrind_admin", "SELECT"
        "table", "disclosure_head", "claimgrind_admin", "SELECT"
        "table", "disclosure_retention", "claimgrind_admin", "INSERT"
        "table", "disclosure_retention", "claimgrind_admin", "SELECT"
        "table", "disclosure_trail", "claimgrind_admin", "SELECT"
        "table", "encryption_generations", "claimgrind_admin", "INSERT"
        "table", "encryption_generations", "claimgrind_admin", "SELECT"
        "table", "grants", "claimgrind_admin", "DELETE"
        "table", "grants", "claimgrind_admin", "INSERT"
        "table", "grants", "claimgrind_admin", "SELECT"
        "table", "installation", "claimgrind_admin", "INSERT"
        "table", "installation", "claimgrind_admin", "SELECT"
        "table", "ledger", "claimgrind_admin", "SELECT"
        "table", "ledger_compartments", "claimgrind_admin", "SELECT"
        "table", "ledger_effects", "claimgrind_admin", "SELECT"
        "table", "ledger_head", "claimgrind_admin", "SELECT"
        "table", "ledger_link_coverage", "claimgrind_admin", "SELECT"
        "table", "ledger_link_dependencies", "claimgrind_admin", "SELECT"
        "table", "ledger_seal", "claimgrind_admin", "INSERT"
        "table", "notes", "claimgrind_admin", "DELETE"
        "table", "notes", "claimgrind_admin", "INSERT"
        "table", "notes", "claimgrind_admin", "SELECT"
        "table", "notes", "claimgrind_admin", "UPDATE"
        "table", "recovery_generation", "claimgrind_admin", "SELECT"
        "table", "register_maintenance", "claimgrind_admin", "SELECT"
        "table", "reminders", "claimgrind_admin", "DELETE"
        "table", "reminders", "claimgrind_admin", "INSERT"
        "table", "reminders", "claimgrind_admin", "SELECT"
        "table", "reminders", "claimgrind_admin", "UPDATE"
        "table", "restore_preparations", "claimgrind_admin", "INSERT"
        "table", "restore_preparations", "claimgrind_admin", "SELECT"
        "table", "restore_targets", "claimgrind_admin", "INSERT"
        "table", "restore_targets", "claimgrind_admin", "SELECT"
        "table", "session_termination_results", "claimgrind_admin", "SELECT"
        "table", "sessions", "claimgrind_admin", "DELETE"
        "table", "sessions", "claimgrind_admin", "SELECT"
        // Continuous verification reads and can only record a divergence or a completed full run.
        "function",
        "claimgrind.record_divergence(text,text,bigint)",
        "claimgrind_auditor",
        "EXECUTE"
        "function",
        "claimgrind.record_full_audit(smallint,bytea,timestamp with time zone,bigint,bytea,text,bytea)",
        "claimgrind_auditor",
        "EXECUTE"
        "schema", "claimgrind", "claimgrind_auditor", "USAGE"
        "table", "access_request", "claimgrind_auditor", "SELECT"
        "table", "actors", "claimgrind_auditor", "SELECT"
        "table", "attachment_blobs", "claimgrind_auditor", "SELECT"
        "table", "attachment_references", "claimgrind_auditor", "SELECT"
        "table", "baseline_identity", "claimgrind_auditor", "SELECT"
        "table", "case_attachments", "claimgrind_auditor", "SELECT"
        "table", "case_links", "claimgrind_auditor", "SELECT"
        "table", "case_parties", "claimgrind_auditor", "SELECT"
        "table", "case_payment_totals", "claimgrind_auditor", "SELECT"
        "table", "case_payments", "claimgrind_auditor", "SELECT"
        "table", "case_work", "claimgrind_auditor", "SELECT"
        "table", "cases", "claimgrind_auditor", "SELECT"
        "table", "disclosure_head", "claimgrind_auditor", "SELECT"
        "table", "disclosure_retention", "claimgrind_auditor", "SELECT"
        "table", "disclosure_trail", "claimgrind_auditor", "SELECT"
        "table", "divergences", "claimgrind_admin", "SELECT"
        "table", "divergences", "claimgrind_auditor", "SELECT"
        "table", "encryption_generations", "claimgrind_auditor", "SELECT"
        "table", "full_audits", "claimgrind_auditor", "SELECT"
        "table", "grants", "claimgrind_auditor", "SELECT"
        "table", "installation", "claimgrind_auditor", "SELECT"
        "table", "ledger", "claimgrind_auditor", "SELECT"
        "table", "ledger_compartments", "claimgrind_auditor", "SELECT"
        "table", "ledger_effects", "claimgrind_auditor", "SELECT"
        "table", "ledger_head", "claimgrind_auditor", "SELECT"
        "table", "ledger_link_coverage", "claimgrind_auditor", "SELECT"
        "table", "ledger_link_dependencies", "claimgrind_auditor", "SELECT"
        "table", "notes", "claimgrind_auditor", "SELECT"
        "table", "recovery_generation", "claimgrind_auditor", "SELECT"
        "table", "register_maintenance", "claimgrind_auditor", "SELECT"
        "table", "reminders", "claimgrind_auditor", "SELECT"
    ]

let private format (kind, name, grantee, privilege) =
    sprintf "        \"%s\", \"%s\", \"%s\", \"%s\"" kind name grantee privilege

let private actual (database: PostgresFixture.Database) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()
        let! rows = DatabaseSession.rows connection catalog [||] token

        return
            rows
            |> List.map (fun row ->
                DatabaseSession.value<string> 0 row,
                DatabaseSession.value<string> 1 row,
                DatabaseSession.value<string> 2 row,
                DatabaseSession.value<string> 3 row)
    }

let private compare (database: PostgresFixture.Database) =
    task {
        let! granted = actual database
        let extra = Set.difference (set granted) (set expected)
        let missing = Set.difference (set expected) (set granted)

        if not extra.IsEmpty || not missing.IsEmpty then
            failtestf
                "The catalog privileges differ from the reviewed matrix.\nGranted but not reviewed:\n%s\nReviewed but not granted:\n%s\nFull catalog:\n%s"
                (extra |> Seq.map format |> String.concat "\n")
                (missing |> Seq.map format |> String.concat "\n")
                (granted |> List.map format |> String.concat "\n")
    }

let private exact (database: PostgresFixture.Database) =
    task {
        try
            do! compare database
        finally
            database.Fixture.Dispose()
    }

/// Negative control: one extra grant, of the kind a hand-applied fix might leave behind, fails.
let private extraGrant (database: PostgresFixture.Database) =
    task {
        try
            use! connection = database.OwnerSource.OpenConnectionAsync()

            let! _ =
                DatabaseSession.execute
                    connection
                    "GRANT UPDATE ON claimgrind.ledger_head TO claimgrind_runtime"
                    [||]
                    token

            let mutable refused = false

            try
                do! compare database
            with :? AssertException as error ->
                refused <- true

                Expect.stringContains
                    error.Message
                    "\"table\", \"ledger_head\", \"claimgrind_runtime\", \"UPDATE\""
                    "The extra grant is named"

            Expect.isTrue refused "An extra grant fails the matrix"

            // A hand-applied PUBLIC grant on a later function is named too.
            let! _ =
                DatabaseSession.execute
                    connection
                    "REVOKE UPDATE ON claimgrind.ledger_head FROM claimgrind_runtime; CREATE FUNCTION claimgrind.scratch_probe() RETURNS integer LANGUAGE sql AS 'SELECT 1'; GRANT EXECUTE ON FUNCTION claimgrind.scratch_probe() TO PUBLIC"
                    [||]
                    token

            let mutable granted = false

            try
                do! compare database
            with :? AssertException as error ->
                granted <- true

                Expect.stringContains
                    error.Message
                    "\"function\", \"claimgrind.scratch_probe()\", \"PUBLIC\", \"EXECUTE\""
                    "The PUBLIC grant is named"

            Expect.isTrue granted "A PUBLIC grant fails the matrix"
        finally
            database.Fixture.Dispose()
    }

/// The owner's default privileges withhold PostgreSQL's implicit PUBLIC EXECUTE, so a function
/// added later (a hand-applied fix) is callable by no login until it is granted explicitly.
let private laterFunctionsWithheld (database: PostgresFixture.Database) =
    task {
        try
            use! connection = database.OwnerSource.OpenConnectionAsync()

            let! _ =
                DatabaseSession.execute
                    connection
                    "CREATE FUNCTION claimgrind.scratch_later() RETURNS integer LANGUAGE sql SET search_path=pg_catalog, pg_temp AS 'SELECT 1'"
                    [||]
                    token

            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT has_function_privilege(r, 'claimgrind.scratch_later()', 'EXECUTE') FROM unnest(ARRAY['claimgrind_runtime','claimgrind_admin','claimgrind_auditor']) r"
                    [||]
                    token

            Expect.equal
                (rows |> List.map (DatabaseSession.value<bool> 0))
                [ false; false; false ]
                "No login can call a later owner function"
        finally
            database.Fixture.Dispose()
    }

let private run scenario =
    async {
        let! database = PostgresFixture.create () |> Async.AwaitTask
        do! scenario database |> Async.AwaitTask
    }

/// Functions that do not pin pg_temp last: PostgreSQL searches a caller's temporary schema
/// before pg_catalog unless the path names it, so a login with TEMPORARY could shadow a catalog
/// relation inside a definer.
let private unpinned (database: PostgresFixture.Database) =
    task {
        use! connection = database.OwnerSource.OpenConnectionAsync()

        let! rows =
            DatabaseSession.rows
                connection
                """
                SELECT p.oid::regprocedure::text FROM pg_catalog.pg_proc p
                WHERE p.pronamespace IN ('claimgrind'::regnamespace,'claimgrind_restore_provider'::regnamespace)
                  AND NOT COALESCE('search_path=pg_catalog, pg_temp' = ANY(p.proconfig), false)
                ORDER BY 1
                """
                [||]
                token

        return rows |> List.map (DatabaseSession.value<string> 0)
    }

let private searchPaths (database: PostgresFixture.Database) =
    task {
        try
            let! found = unpinned database

            Expect.equal
                found
                []
                "Every claimgrind and restore-provider function pins search_path to pg_catalog, pg_temp"

            // Negative control: a definer with only pg_catalog on its path is named.
            use! connection = database.OwnerSource.OpenConnectionAsync()

            let! _ =
                DatabaseSession.execute
                    connection
                    "CREATE FUNCTION claimgrind.scratch_path() RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS 'SELECT true'"
                    [||]
                    token

            let! flagged = unpinned database
            Expect.equal flagged [ "claimgrind.scratch_path()" ] "The unpinned definer is named"
        finally
            database.Fixture.Dispose()
    }

[<Tests>]
let tests =
    testList
        "PostgreSQL privilege matrix"
        [
            testCaseAsync "every claimgrind object carries exactly the reviewed grants" (run exact)
            testCaseAsync "an extra grant fails the reviewed matrix" (run extraGrant)
            testCaseAsync "every claimgrind function pins pg_temp last" (run searchPaths)
            testCaseAsync
                "a later owner function grants PUBLIC nothing"
                (run laterFunctionsWithheld)
        ]
