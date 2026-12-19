module ClaimGrind.IntegrationTests.SearchIndexTests

open System
open System.IO
open System.Security.Cryptography
open System.Text.Json
open Expecto
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private read =
    function
    | Outcome.Succeeded value -> value
    | other -> failtestf "Expected a successful search fixture read: %A" other

let private readRows source statement parameters =
    DatabaseSession.read source token (fun connection ->
        DatabaseSession.rows connection statement parameters token)

let private execute (source: NpgsqlDataSource) statement parameters =
    task {
        use! connection = source.OpenConnectionAsync()
        let! _ = DatabaseSession.execute connection statement parameters token
        return ()
    }

let private installedIndexes source =
    task {
        let! rows =
            readRows
                source
                "SELECT x.relname,a.attname,m.amname,n.nspname,o.opcname,i.indpred IS NULL,i.indisvalid FROM pg_index i JOIN pg_class x ON x.oid=i.indexrelid JOIN pg_am m ON m.oid=x.relam JOIN pg_opclass o ON o.oid=i.indclass[0] JOIN pg_namespace n ON n.oid=o.opcnamespace JOIN pg_attribute a ON a.attrelid=i.indrelid AND a.attnum=i.indkey[0] WHERE x.oid IN ('claimgrind.cases_search'::regclass,'claimgrind.cases_work_search'::regclass) ORDER BY x.relname"
                [||]

        let actual =
            rows
            |> List.map (fun row ->
                DatabaseSession.value<string> 0 row,
                DatabaseSession.value<string> 1 row,
                DatabaseSession.value<string> 2 row,
                DatabaseSession.value<string> 3 row,
                DatabaseSession.value<string> 4 row,
                DatabaseSession.value<bool> 5 row,
                DatabaseSession.value<bool> 6 row)

        Expect.equal
            actual
            [
                "cases_search", "search_text", "gin", "public", "gin_trgm_ops", true, true
                "cases_work_search", "work_search_text", "gin", "public", "gin_trgm_ops", true, true
            ]
            "Both complete valid indexes use the pinned module's actual operator class"
    }

let private freshOwner () =
    async {
        let database = PostgresFixture.empty ()

        try
            do! database.StartAsync() |> Async.AwaitTask
            use bootstrap = NpgsqlDataSource.Create(database.GetConnectionString())

            do!
                execute
                    bootstrap
                    "CREATE ROLE claimgrind_schema_owner NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS; CREATE ROLE claimgrind_admin LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD 'synthetic-admin-only'; CREATE ROLE claimgrind_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD 'synthetic-runtime-only'; CREATE ROLE claimgrind_auditor LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD 'synthetic-auditor-only'; ALTER DATABASE postgres OWNER TO claimgrind_schema_owner; GRANT CONNECT, TEMPORARY ON DATABASE postgres TO claimgrind_admin"
                    [||]
                |> Async.AwaitTask

            // The provisioner installs the baseline, pinned module included, as the nonsuper owner.
            do!
                DatabaseSession.transaction
                    bootstrap
                    System.Data.IsolationLevel.ReadCommitted
                    token
                    (fun connection transaction ->
                        task {
                            do!
                                PostgresFixture.applyBaselineAs
                                    "claimgrind_schema_owner"
                                    connection
                                    token

                            do! DatabaseSession.commit transaction token
                        })
                |> Async.AwaitTask

            let ownerSettings = NpgsqlConnectionStringBuilder(database.GetConnectionString())
            ownerSettings.Options <- "-c role=claimgrind_schema_owner"
            use owner = NpgsqlDataSource.Create(ownerSettings.ConnectionString)
            use key = PostgresFixture.newMasterKey ()

            let adminSettings = NpgsqlConnectionStringBuilder(database.GetConnectionString())
            adminSettings.Username <- "claimgrind_admin"
            adminSettings.Password <- "synthetic-admin-only"
            use admin = NpgsqlDataSource.Create(adminSettings.ConnectionString)

            use administration =
                new Administration(
                    adminSettings.ConnectionString,
                    "test",
                    key,
                    PostgresFixture.ledgerKey
                )

            let initialOwner =
                {
                    Principal =
                        PrincipalKey.human "https://issuer.example/" "synthetic-owner"
                        |> Result.defaultWith (string >> failtest)
                    Profile = DomainInputs.ownerProfile
                    Roles = []
                }

            let! installation =
                administration.Initialize("Etc/UTC", initialOwner, token) |> Async.AwaitTask

            let installed = installation.InstallationId

            let! repeated =
                task {
                    try
                        let! _ =
                            SchemaAdministration.initialize
                                admin
                                key
                                PostgresFixture.ledgerKey
                                "Etc/UTC"
                                (fun _ _ _ -> System.Threading.Tasks.Task.FromResult(()))
                                token

                        return false
                    with :? System.InvalidOperationException ->
                        return true
                }
                |> Async.AwaitTask

            Expect.isTrue
                repeated
                "A nonempty installation is refused, including with the module already installed"

            let! metadata =
                readRows
                    owner
                    "SELECT e.extversion,n.nspname,current_user,r.rolsuper,b.identifier,b.script_sha256 FROM pg_extension e JOIN pg_namespace n ON n.oid=e.extnamespace CROSS JOIN pg_roles r CROSS JOIN claimgrind.baseline_identity b WHERE e.extname='pg_trgm' AND r.rolname=current_user"
                    [||]
                |> Async.AwaitTask

            let row = List.exactlyOne metadata
            Expect.equal (DatabaseSession.value<string> 0 row) "1.6" "Pinned module version"

            Expect.equal
                (DatabaseSession.value<string> 1 row)
                "public"
                "Explicit extension namespace"

            Expect.equal
                (DatabaseSession.value<string> 2 row)
                "claimgrind_schema_owner"
                "The schema owner installed the module"

            Expect.isFalse
                (DatabaseSession.value<bool> 3 row)
                "A superuser is not required to initialize"

            Expect.equal
                (DatabaseSession.value<string> 4 row)
                Baseline.identifier
                "Supported baseline identity"

            let expectedDigest =
                File.ReadAllBytes(Path.Combine(RepositoryRoot.find (), "db/baseline.sql"))
                |> SHA256.HashData

            Expect.sequenceEqual
                (DatabaseSession.value<byte array> 5 row)
                expectedDigest
                "The installed checksum covers the delivered extension and index DDL"

            do! installedIndexes owner |> Async.AwaitTask
            let runtimeSettings = NpgsqlConnectionStringBuilder(adminSettings.ConnectionString)
            runtimeSettings.Username <- "claimgrind_runtime"
            runtimeSettings.Password <- "synthetic-runtime-only"
            use runtimeSource = NpgsqlDataSource.Create(runtimeSettings.ConnectionString)

            let! admitted =
                Runtime.openConnection
                    runtimeSettings.ConnectionString
                    key
                    PostgresFixture.ledgerKey
                    token
                |> Async.AwaitTask

            match admitted with
            | Ok runtime -> runtime.Dispose()
            | Error error -> failtestf "Least-privilege runtime admission failed: %A" error

            let! privileges =
                readRows
                    runtimeSource
                    "SELECT r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls,has_database_privilege(current_user,current_database(),'CREATE'),has_schema_privilege(current_user,'public','CREATE'),has_table_privilege(current_user,'claimgrind.cases','SELECT') FROM pg_roles r WHERE r.rolname=current_user"
                    [||]
                |> Async.AwaitTask

            let privileges = List.exactlyOne privileges

            for index in 0..2 do
                Expect.isFalse
                    (DatabaseSession.value<bool> index privileges)
                    "Runtime gains no administrative privilege"

            Expect.isTrue
                (DatabaseSession.value<bool> 3 privileges)
                "Existing projection reads remain available"

            let! denied =
                task {
                    try
                        do!
                            execute
                                runtimeSource
                                "CREATE INDEX denied_runtime_index ON claimgrind.cases(case_id)"
                                [||]

                        return None
                    with :? PostgresException as error ->
                        return Some error.SqlState
                }
                |> Async.AwaitTask

            Expect.equal denied (Some "42501") "Runtime still cannot perform index DDL"

            do!
                execute
                    owner
                    "UPDATE claimgrind.baseline_identity SET script_sha256=decode(repeat('00',32),'hex')"
                    [||]
                |> Async.AwaitTask

            let! rejected =
                Runtime.openConnection
                    runtimeSettings.ConnectionString
                    key
                    PostgresFixture.ledgerKey
                    token
                |> Async.AwaitTask

            match rejected with
            | Error RuntimeOpenFault.SchemaMismatch -> ()
            | Ok runtime ->
                runtime.Dispose()
                failtest "Changed index-baseline checksum was admitted"
            | Error error -> failtestf "Expected checksum refusal, got %A" error

            let! ownerRefused =
                task {
                    try
                        let! _ =
                            SchemaAdministration.initialize
                                admin
                                key
                                PostgresFixture.ledgerKey
                                "Etc/UTC"
                                (fun _ _ _ -> System.Threading.Tasks.Task.FromResult(()))
                                token

                        return false
                    with :? InvalidOperationException ->
                        return true
                }
                |> Async.AwaitTask

            Expect.isTrue
                ownerRefused
                "Owner initialization refuses the changed checksum without adopting it"

            do! installedIndexes owner |> Async.AwaitTask

            do!
                execute
                    owner
                    "UPDATE claimgrind.baseline_identity SET script_sha256=$1"
                    [| box expectedDigest |]
                |> Async.AwaitTask

            let! restored =
                readRows owner "SELECT installation_id FROM claimgrind.installation" [||]
                |> Async.AwaitTask

            Expect.equal
                (DatabaseSession.value<Guid> 0 (List.exactlyOne restored))
                installed
                "Restoring the checksum retains installation identity"

            let! reopened =
                Runtime.openConnection
                    runtimeSettings.ConnectionString
                    key
                    PostgresFixture.ledgerKey
                    token
                |> Async.AwaitTask

            match reopened with
            | Ok runtime -> runtime.Dispose()
            | Error error -> failtestf "Restored checksum must reopen unchanged: %A" error
        finally
            database.DisposeAsync().AsTask().GetAwaiter().GetResult()
    }

let private literalLifecycle (database: PostgresFixture.Database) =
    task {
        let! actor = caseWorker database.Fixture
        let needle = "needle%_\\[.*]***="
        let authored = "ＮＥＥＤＬＥ%_\\[.*]***="

        let localized = "Rīgas مطالبة 東京事故"

        for operation, reference, claimant, description in
            [
                100,
                "GIN-FACTS",
                "Financial claimant",
                Some("Incident " + authored + "\n" + localized)
                101, "GIN-WORK", "Work claimant", None
                102, "GIN-PLAIN", "Ordinary claimant", None
            ] do
            let registration =
                DomainInputs.registrationWith
                    ([
                        BusinessField.PolicyNumber, claimant
                        BusinessField.ClaimedAmount, "500"
                        BusinessField.ClaimedCurrency, "EUR"
                     ]
                     @ (description
                        |> Option.map (fun value -> BusinessField.IncidentDescription, value)
                        |> Option.toList))
                    registration

            let! opened =
                Service.executeSubmission
                    actor
                    (((request
                        (database.Fixture)
                        (operation)
                        (reference)
                        (0L)
                        "case.open"
                        (ClaimGrind.TestSupport.Submissions.fields (
                            RegistrationInput.values (registration)
                        )))))
                    token

            accepted opened |> ignore

        let! handled =
            Service.executeSubmission
                actor
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "work.update"
                    (id database.Fixture 103)
                    (ClaimGrind.Application.Contracts.OperationBinding.Work(
                        (caseTarget database.Fixture "GIN-WORK"),
                        (0L)
                    ))
                    (ClaimGrind.TestSupport.Submissions.work (
                        {
                            Summary = WorkValue.Set("Handling " + authored + " " + localized)
                            Responsible = WorkValue.Keep
                        }
                    )))
                token

        accepted handled |> ignore

        let filter =
            { CaseListFilter.empty<string> with
                Text = Some needle
            }

        let pageRequest =
            {
                ConsistentSnapshot = None
                CaseListRequest.Filter = filter
                Page = { AfterCursor = None; Limit = 50 }
            }

        let references (page: CaseSummaryPage) =
            page.Items
            |> List.map (fun item -> caseAlias database.Fixture item.CaseId)
            |> List.sort

        let! before = Service.list actor pageRequest token

        Expect.equal
            (read before |> references)
            [ "GIN-FACTS"; "GIN-WORK" ]
            "Both independent text owners match literal normalized input; the plain case does not"

        for term in [ "RĪGAS"; "مطالبة"; "東京事故" ] do
            let! localizedPage =
                Service.list
                    actor
                    { pageRequest with
                        Filter = { filter with Text = Some term }
                    }
                    token

            Expect.equal
                (read localizedPage |> references)
                [ "GIN-FACTS"; "GIN-WORK" ]
                "Case facts and work summaries both match the authored text"

        let! plan =
            DatabaseSession.transaction
                database.OwnerSource
                Data.IsolationLevel.ReadCommitted
                token
                (fun connection _ ->
                    task {
                        let! _ =
                            DatabaseSession.execute
                                connection
                                "SET LOCAL enable_seqscan=off"
                                [||]
                                token

                        return!
                            DatabaseSession.rows
                                connection
                                "EXPLAIN SELECT case_id FROM claimgrind.cases WHERE search_text LIKE $1"
                                [| box "%東京事故%" |]
                                token
                    })

        let lines = plan |> List.map (DatabaseSession.value<string> 0) |> String.concat "\n"

        Expect.stringContains
            lines
            "cases_search"
            "The case search predicate can use the trigram index"

        let! totals = Service.caseSummary actor (CaseSummaryRequest.ungrouped filter) token
        let totals = read totals
        Expect.equal totals.Counts.Total 2L "Search selects each financial parent once"

        Expect.equal
            (totals.Groups
             |> List.collect _.Currencies
             |> List.choose (fun row ->
                 row.Claimed
                 |> Option.map (fun value ->
                     Currency.format row.Currency, DecimalTotal.format value.Amount)))
            [ "EUR", "1000" ]
            "Exact money remains independent of indexes"

        let! granted =
            grant
                actor
                (id database.Fixture 104)
                database.Fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople granted
        let! context = Service.context actor () token
        let ownerId = (Inputs.activeContext (read context)).ActorId

        let query observed : TransactionPages.CaseQuery =
            {
                TransactionPages.CaseQuery.Selection =
                    {
                        DateBasis =
                            {
                                ObservedAt = observed
                                BusinessDate = database.Fixture.Calendar.DateAt observed
                                TimeZoneId = database.Fixture.Calendar.TimeZoneId
                            }
                        Visibility = CaseVisibility.Every
                        ActorId = ownerId
                        ReadRoles = Access.readRoles database.Fixture.Owner
                        ForbiddenRoles = Access.invalidRoles database.Fixture.Owner
                        Filter =
                            CaseListFilter.admit filter |> Result.defaultWith (string >> failtest)
                    }
                AfterPosition = None
                Limit = 50
            }

        do!
            DatabaseSession.transaction
                database.OwnerSource
                Data.IsolationLevel.ReadCommitted
                token
                (fun connection _ ->
                    task {
                        let! _ =
                            DatabaseSession.execute
                                connection
                                "SET LOCAL enable_seqscan=off"
                                [||]
                                token

                        let cases =
                            [
                                CaseView.NeedsAttention, "cases_follow_up"
                                CaseView.DueToday, "reminders_parent"
                                CaseView.Unassigned, "cases_received"
                                CaseView.All, "cases_recent"
                            ]

                        for view, expectedIndex in cases do
                            let original = query DateTimeOffset.UtcNow
                            let selection = original.Selection

                            let defaults =
                                { original with
                                    Selection =
                                        { selection with
                                            Filter =
                                                { CaseListFilter.empty with
                                                    View = Some view
                                                }
                                        }
                                }

                            let sql, parameters = TransactionPages.caseQuery defaults

                            let! plan =
                                DatabaseSession.rows connection ("EXPLAIN " + sql) parameters token

                            let text =
                                plan
                                |> List.map (DatabaseSession.value<string> 0)
                                |> String.concat "\n"

                            Expect.stringContains
                                text
                                expectedIndex
                                $"The {view} default can use its supporting index"

                            if view = CaseView.DueToday then
                                Expect.stringContains
                                    text
                                    "Index Scan using cases_pkey"
                                    "The due-day index narrows cases before sorting them"
                            else
                                Expect.isFalse
                                    (text.Contains("Sort Key:"))
                                    $"The {view} order is satisfied by the scan"
                    })

        let selected (page: ClaimGrind.Application.Storage.Page<CasePageItem, CaseListPosition>) =
            page.Items
            |> List.map (fun item -> caseAlias database.Fixture item.Case.CaseId)
            |> List.sort

        let! retained =
            database.Fixture.Store.Read
                {
                    Requester = ignore
                    CancellationToken = token
                    Work =
                        fun tx ->
                            task {
                                let! old = FamilyReads.casePage tx (query tx.ObservedAt)

                                Expect.equal
                                    (selected old)
                                    [ "GIN-FACTS"; "GIN-WORK" ]
                                    "Positive old-snapshot control"

                                let! erased =
                                    Service.executeSubmission
                                        actor
                                        (((request
                                            (database.Fixture)
                                            (105)
                                            ("GIN-FACTS")
                                            (1L)
                                            "case.erase"
                                            (Map.empty))))
                                        token

                                accepted erased |> ignore
                                let! stillOld = FamilyReads.casePage tx (query tx.ObservedAt)

                                Expect.equal
                                    (selected stillOld)
                                    (selected old)
                                    "An existing reader keeps its consistent snapshot through erasure"
                            }
                }

        Expect.isOk retained "The owned old read completes"
        let! erasedPage = Service.list actor pageRequest token

        Expect.equal
            (read erasedPage |> references)
            [ "GIN-WORK" ]
            "A fresh reader cannot search erased narrative content"

        let! checkpoint = checkpoint database
        do! enterMaintenance database

        do!
            sql
                database
                "UPDATE claimgrind.cases SET search_text='wrong financial projection',work_search_text='wrong work projection' WHERE case_reference=$1"
                [| box (issuedCaseReference database.Fixture "GIN-WORK") |]

        let! rebuilt =
            ProjectionRebuild.rebuild
                database.AdminSource
                database.MasterKey
                checkpoint
                (MaintenanceHandle.create
                    1L
                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                 |> Option.get)
                token

        Expect.isOk
            rebuilt
            "Rebuild replaces corrupted derived text while native indexes remain installed"

        let! rebuiltPage = Service.list actor pageRequest token

        Expect.equal
            (read rebuiltPage |> references)
            [ "GIN-WORK" ]
            "Rebuild restores live work search without resurrecting erased content"

        do! installedIndexes database.OwnerSource
        let! _ = verified database
        return ()
    }

let private registrationIdentifiers (database: PostgresFixture.Database) =
    task {
        let! actor = caseWorker database.Fixture
        let reference = "POLICY-SEARCH"

        let write number revision taskName values =
            Service.executeSubmission
                actor
                (((request database.Fixture number reference revision taskName values)))
                token

        let search text =
            task {
                let! reply =
                    Service.list
                        actor
                        {
                            ConsistentSnapshot = None
                            Filter =
                                { CaseListFilter.empty<string> with
                                    Text = Some text
                                }
                            Page = { AfterCursor = None; Limit = 20 }
                        }
                        token

                return
                    (read reply).Items
                    |> List.map (fun item -> caseAlias database.Fixture item.CaseId)
            }

        let facts =
            DomainInputs.registrationWith
                [
                    BusinessField.PolicyNumber, "POLICY-UNIQUE-42"
                    BusinessField.InsurerClaimReference, "INSURER-UNIQUE-17"
                ]
                registration

        let! opened =
            write
                (700)
                (0L)
                "case.open"
                (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values (facts)))

        accepted opened |> ignore

        for term in [ "policy-unique-42"; "insurer-unique-17" ] do
            let! found = search term

            Expect.equal
                found
                [ reference ]
                "The declared optional fact reaches the real search projection"

        let update members =
            RegistrationUpdateInput.create members |> Result.defaultWith failtest

        let! amended =
            write
                (701)
                (1L)
                "case.amendRegistration"
                (ClaimGrind.TestSupport.Submissions.updates (
                    RegistrationUpdateInput.values (
                        (update [ BusinessField.PolicyNumber, Some "POLICY-UPDATED-43" ])
                    )
                ))

        accepted amended |> ignore
        let! oldPolicy = search "policy-unique-42"
        let! newPolicy = search "policy-updated-43"
        Expect.isEmpty oldPolicy "Amendment replaces searchable policy text"
        Expect.equal newPolicy [ reference ] "Replacement policy is searchable"

        let! decided =
            write
                (702)
                (2L)
                "case.decide"
                (ClaimGrind.TestSupport.Submissions.fields (
                    DecisionInput.values (DomainInputs.decision)
                ))

        accepted decided |> ignore

        let! corrected =
            write
                703
                3L
                "case.correct"
                (Submissions.updates (
                    RegistrationUpdateInput.values (
                        update [ BusinessField.InsurerClaimReference, Some "INSURER-UPDATED-18" ]
                    )
                ))

        accepted corrected |> ignore
        let! correctedReference = search "insurer-updated-18"
        Expect.equal correctedReference [ reference ] "Correction updates the same projection"

        let! steward =
            grant
                actor
                (id database.Fixture 704)
                database.Fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople steward
        let! erased = write (705) (4L) "case.erase" (Map.empty)
        accepted erased |> ignore

        for term in [ "policy-updated-43"; "insurer-updated-18" ] do
            let! found = search term
            Expect.isEmpty found "Erased identifiers cannot be searched"

        let! _ = verified database
        return ()
    }

let rec private caseScanRows (node: JsonElement) =
    let rows field =
        match node.TryGetProperty(field: string) with
        | true, value -> value.GetDouble()
        | false, _ -> 0.0

    let ownRows =
        match node.TryGetProperty "Relation Name" with
        | true, value when value.GetString() = "cases" ->
            (rows "Actual Rows" + rows "Rows Removed by Filter") * rows "Actual Loops"
        | _ -> 0.0

    match node.TryGetProperty "Plans" with
    | true, children -> ownRows + (children.EnumerateArray() |> Seq.sumBy caseScanRows)
    | false, _ -> ownRows

let private reminderContinuation (database: PostgresFixture.Database) =
    task {
        // This fixture reads only the case projection. It deliberately omits
        // ledger and work data, and lives entirely in the disposable test database.
        do!
            execute
                database.OwnerSource
                """
                INSERT INTO claimgrind.cases
                    (case_id, case_reference, revision, state, snapshot, status, progress,
                     search_text, changed_at, registered_on, last_activity_on, follow_up)
                SELECT ('00000000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid,
                       (CASE WHEN n <= 4096 THEN 'TIE-' WHEN n % 2 = 0 THEN 'A-' ELSE 'Z-' END)
                           || lpad(n::text, 5, '0'),
                       1, 'ACTIVE', decode('01','hex'), 'OPENED', 'UNDECIDED', 'synthetic',
                       TIMESTAMPTZ '2026-08-01T00:00:00Z', DATE '2026-08-01', DATE '2026-08-01',
                       CASE WHEN n <= 4096 THEN DATE '2026-09-01'
                            WHEN n <= 4106 THEN DATE '2026-09-02' END
                FROM generate_series(1, 4200) n ORDER BY n DESC;
                ANALYZE claimgrind.cases;
                """
                [||]

        let query: TransactionPages.CaseQuery =
            {
                Selection =
                    {
                        DateBasis = DomainInputs.workBasis
                        Visibility = CaseVisibility.Every
                        ActorId =
                            ActorId.create (Guid.Parse "00000000-0000-7000-8000-000000000001")
                            |> Option.get
                        ReadRoles = [ Role.CaseHandler ]
                        ForbiddenRoles = []
                        Filter =
                            { CaseListFilter.empty with
                                Order = Some CaseListOrder.NextReminder
                            }
                    }
                AfterPosition =
                    Some(
                        CaseListPosition.FollowUp(
                            Some(CalendarDate.ofDate (DateOnly(2026, 9, 1))),
                            "TIE-04080"
                        )
                    )
                Limit = Paging.MaximumPageSize
            }

        let sql, parameters = TransactionPages.caseQuery query
        let! rows = readRows database.OwnerSource sql parameters
        let ids = rows |> List.map (DatabaseSession.value<Guid> 0)

        let expected =
            [
                yield! [ 4081..4096 ] // Same date, in reference order.
                yield! [ 4098..2..4106 ] // Later date, A references.
                yield! [ 4097..2..4105 ] // Later date, Z references.
                yield! [ 4108..2..4156 ]
            ] // First 25 missing dates, A references.
            |> List.map (fun n -> Guid.Parse $"00000000-0000-7000-8000-{n:D12}")

        Expect.equal
            ids
            expected
            "The continuation returns the remaining tie, later date and missing dates in order"

        do!
            DatabaseSession.transaction
                database.OwnerSource
                Data.IsolationLevel.ReadCommitted
                token
                (fun connection _ ->
                    task {
                        // Exercise the ordered index path independently of bitmap alternatives.
                        let! _ =
                            DatabaseSession.execute
                                connection
                                "SET LOCAL enable_seqscan=off; SET LOCAL enable_bitmapscan=off"
                                [||]
                                token

                        let! result =
                            DatabaseSession.rows
                                connection
                                ("EXPLAIN (ANALYZE, FORMAT JSON) " + sql)
                                parameters
                                token

                        use plan =
                            JsonDocument.Parse(
                                DatabaseSession.value<string> 0 (List.exactlyOne result)
                            )

                        let caseRows = caseScanRows (plan.RootElement[0].GetProperty "Plan")

                        Expect.isGreaterThan caseRows 0.0 "The plan counts actual case scan work"

                        // Allow bounded candidate filtering as in the scale gate.
                        Expect.isLessThanOrEqual
                            caseRows
                            (6.0 * float (query.Limit + 1))
                            "A dated reminder continuation seeks each range without revisiting the tied prefix"

                        printfn
                            "Deep dated reminder continuation visited %.0f case rows for %d output rows."
                            caseRows
                            ids.Length
                    })
    }

[<Tests>]
let tests =
    testSequenced
    <| testList
        "literal search indexes"
        [
            testCaseAsync
                "declared policy identifiers follow open amendment correction search and erasure"
                (run registrationIdentifiers)
            testCaseAsync
                "fresh pinned module installation refuses repeated initialization for a nonsuper owner and preserves runtime limits"
                (freshOwner ())
            testCaseAsync
                "deep dated reminder continuation keeps tie and null order with bounded case scans"
                (run reminderContinuation)
            testCaseAsync
                "literal financial and work search survives erasure snapshots and projection rebuild"
                (run literalLifecycle)
        ]

// The scale driver executes the real page query against its disposable installation.
// SQL arguments here are fixed synthetic selection inputs, independent of stored data.
[<Tests>]
let scalePagePlan =
    match Environment.GetEnvironmentVariable "CLAIMGRIND_SCALE_PLAN_FILE" with
    | null -> testList "scale query plan" []
    | path ->
        testCase "write the scale page plan probe" (fun () ->
            let quote (text: string) = "'" + text.Replace("'", "''") + "'"

            let literal (value: objnull) =
                match value with
                | null
                | :? DBNull -> "NULL"
                | :? bool as flag -> if flag then "TRUE" else "FALSE"
                | :? Guid as id -> quote (id.ToString("D"))
                | :? DateOnly as day ->
                    quote (day.ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture))
                | :? string as text -> quote text
                | :? ((string | null) array) as values ->
                    let members =
                        values
                        |> Array.map (fun value ->
                            match value with
                            | null -> "NULL"
                            | text -> quote text)

                    "ARRAY[" + String.concat "," members + "]::text[]"
                | :? int as number -> number.ToString(Globalization.CultureInfo.InvariantCulture)
                | _ -> failtest "Unknown scale query parameter type."

            let actor =
                ActorId.create (Guid.Parse "00000000-0000-7000-8000-000000000001") |> Option.get

            let query view order after : TransactionPages.CaseQuery =
                {
                    Selection =
                        {
                            DateBasis = ClaimGrind.TestSupport.DomainInputs.workBasis
                            Visibility = CaseVisibility.Every
                            ActorId = actor
                            ReadRoles = [ Role.CaseHandler ]
                            ForbiddenRoles = []
                            Filter =
                                { CaseListFilter.empty with
                                    View = Some view
                                    Order = order
                                }
                        }
                    AfterPosition = after
                    Limit = Paging.MaximumPageSize
                }

            let explain name query (boundary: (string * string) list) =
                let sql, values = TransactionPages.caseQuery query
                let baseTypes = "boolean,uuid,text[],text[],text,date,uuid,text[],text[],text[]"

                let types =
                    String.concat "," ([ baseTypes ] @ List.map fst boundary @ [ "integer" ])

                let arguments =
                    [
                        for value in Array.take (values.Length - boundary.Length - 1) values do
                            literal value
                        yield! List.map snd boundary
                        literal values[values.Length - 1]
                    ]
                    |> String.concat ","

                [
                    $"PREPARE {name}({types}) AS {sql};"
                    $"EXPLAIN (ANALYZE, FORMAT JSON) EXECUTE {name}({arguments});"
                ]

            let reference = ":'scale_reference'"
            let cursorReference = [ "text", reference ]
            let key = "upper(case_reference COLLATE \"C\")"
            let basis = ClaimGrind.TestSupport.DomainInputs.workBasis
            let calendarDate = CalendarDate.ofDate basis.BusinessDate

            let deep =
                [
                    "recent",
                    CaseListOrder.Recent,
                    CaseListPosition.Recent(basis.ObservedAt, "probe"),
                    "changed_at",
                    "DESC",
                    "IS NOT NULL",
                    [ "timestamptz", ":'scale_date'" ]
                    "received",
                    CaseListOrder.Received,
                    CaseListPosition.Received(Some calendarDate, "probe"),
                    "received_on",
                    "ASC",
                    "IS NOT NULL",
                    [ "date", ":'scale_date'" ]
                    "received_null",
                    CaseListOrder.Received,
                    CaseListPosition.Received(None, "probe"),
                    "received_on",
                    "ASC",
                    "IS NULL",
                    []
                    "reminder_null",
                    CaseListOrder.NextReminder,
                    CaseListPosition.FollowUp(None, "probe"),
                    "follow_up",
                    "ASC",
                    "IS NULL",
                    []
                ]

            let statements =
                [
                    "BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;"
                    for view in [ CaseView.NeedsAttention; CaseView.Unassigned; CaseView.All ] do
                        let name = "probe_" + (CaseView.token view).ToLowerInvariant()
                        yield! explain name (query view None None) []

                    // Choose real keys from near the end of each seeded sort partition.
                    // Anchor setup is outside EXPLAIN, so its scan is not charged to the continuation.
                    for name, order, position, column, direction, restriction, boundary in deep do
                        let where = $"{column} {restriction}"
                        let date = if boundary.IsEmpty then "" else $", {column} AS scale_date"
                        $"SELECT {key} AS scale_reference{date} FROM claimgrind.cases WHERE {where} ORDER BY {column} {direction}, {key} ASC OFFSET greatest((SELECT count(*) FROM claimgrind.cases WHERE {where}) - 100, 0) LIMIT 1 \gset"

                        yield!
                            explain
                                name
                                (query CaseView.All (Some order) (Some position))
                                (cursorReference @ boundary)
                    "ROLLBACK;"
                ]

            File.WriteAllLines(path, statements))
