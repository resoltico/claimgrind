module ClaimGrind.IntegrationTests.CaseReportingTests

open System
open System.Text
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Json
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Wire.Export

let private success =
    function
    | Outcome.Succeeded value -> value
    | other -> failtestf "Expected authorized report data: %A" other

let private date raw =
    CalendarDate.parse raw
    |> Result.defaultWith (fun issue -> failtestf "Synthetic date is invalid: %A" issue)

let private read owner filter group =
    task {
        let! result =
            Service.caseSummary
                owner
                {
                    Selection =
                        {
                            Filter = filter
                            GroupBy = Some group
                        }
                    Page =
                        {
                            AfterCursor = None
                            Limit = Paging.MaximumPageSize
                        }
                }
                token

        return success result
    }

let private openCaseInCurrency fixture owner number received currency claimed =
    let values =
        [
            Submissions.field BusinessField.PolicyNumber, SubmissionValue.Text $"REPORT-{number}"
            match received with
            | Some received ->
                Submissions.field BusinessField.ReceivedDate, SubmissionValue.Text received
            | None -> ()
            match claimed with
            | Some claimed ->
                Submissions.field BusinessField.ClaimedAmount, SubmissionValue.Text claimed
                Submissions.field BusinessField.ClaimedCurrency, SubmissionValue.Text currency
            | None -> ()
        ]
        |> Map.ofList

    ApprovedService.executeSubmission
        owner
        (request fixture number ($"REPORT-{number}") 0L "case.open" values)
        token

let private openCase fixture owner number received claimed =
    openCaseInCurrency fixture owner number received "EUR" claimed

let private groups (report: CaseWorklistSummary) =
    report.Groups
    |> List.choose (fun row ->
        row.Group |> Option.map (fun group -> CaseGroupKey.token group, row.Count))
    |> Map.ofList

let private currencyRows (report: CaseWorklistSummary) =
    report.Groups |> List.collect _.Currencies

let private currencyMeasure select report =
    currencyRows report
    |> List.choose (fun row -> select row |> Option.map (fun measure -> row.Currency, measure))

let private monthReporting (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture

        for number in 10..19 do
            let received =
                if number < 16 then Some "2026-11-01"
                elif number < 18 then Some "2026-10-01"
                else None

            let claimed =
                if number = 10 then Some "100"
                elif number = 11 then Some "0"
                else None

            let! opened = openCase fixture owner number received claimed
            accepted opened |> ignore

        let values =
            [
                Submissions.field BusinessField.PaymentDate, SubmissionValue.Text "2026-11-02"
                Submissions.field BusinessField.PaidAmount, SubmissionValue.Text "20"
                Submissions.field BusinessField.PaidCurrency, SubmissionValue.Text "EUR"
                Submissions.input InputTarget.PaymentDirection, SubmissionValue.Text "RETURNED"
            ]
            |> Map.ofList

        let! recorded =
            ApprovedService.executeSubmission
                owner
                (request fixture 23 "REPORT-10" 1L "case.recordPayment" values)
                token

        accepted recorded |> ignore

        let all = CaseListFilter.empty<string>
        let! summary = read owner all CaseGrouping.ReceivedMonth

        Expect.equal
            (groups summary)
            (Map.ofList [ "2026-10", 2L; "2026-11", 6L; "NOT_RECORDED", 2L ])
            "October, November, and unrecorded receipts are distinct groups"

        let currency, money = currencyMeasure _.Claimed summary |> List.exactlyOne

        Expect.equal
            (Currency.format currency, DecimalTotal.format money.Amount, money.Cases)
            ("EUR", "100", 2L)
            "Explicit zero contributes to the count and absent money does not"

        let currency, net = currencyMeasure _.NetPaid summary |> List.exactlyOne

        Expect.equal
            (Currency.format currency, DecimalTotal.format net.Amount, net.Cases)
            ("EUR", "-20", 1L)
            "Net paid remains signed and counts its contributing case"

        let human = CaseTotalsScreen.document summary

        Expect.isOk
            (HumanDocumentCodecs.document.Write human
             |> HumanDocumentCodecs.document.Read "$")
            "The human summary admits grouped signed amounts and outcome labels"

        let csv = CaseSummaryCsv.rows summary |> Encoding.UTF8.GetString

        Expect.stringContains
            csv
            "2026-11,6,EUR,100,2,,,-20,1\r\n"
            "One row carries the November currency amount and count"

        Expect.stringContains
            csv
            "NOT_RECORDED,2,,,,,,,\r\n"
            "A group without money still has one row"

        let actualDate = CalendarDate.ofDate summary.Basis.BusinessDate
        let throughYesterday = CalendarDate.ofDate (summary.Basis.BusinessDate.AddDays(-1))

        let filters =
            { all with
                Dates =
                    Map.ofList
                        [
                            CaseDateFilter.RegisteredFrom, actualDate
                            CaseDateFilter.RegisteredThrough, actualDate
                        ]
            }

        let! selected = read owner filters CaseGrouping.RegisteredMonth
        Expect.equal selected.Counts.Total 10L "Both endpoints include their registration day"

        let! more = read owner all CaseGrouping.DaysOpen

        Expect.equal
            (groups more)
            (Map.ofList [ "0-30", 10L ])
            "The SQL day bands come from the domain"

        let! listed =
            Service.list
                owner
                {
                    Traversal = None
                    Filter = filters
                    Page = { AfterCursor = None; Limit = 20 }
                }
                token

        Expect.equal (success listed).Items.Length 10 "List and summary apply the same bounds"

        let excluded =
            { all with
                Dates = Map.ofList [ CaseDateFilter.RegisteredThrough, throughYesterday ]
            }

        let! none = read owner excluded CaseGrouping.RegisteredMonth
        Expect.equal none.Counts.Total 0L "The previous day excludes later registrations"

        let received =
            { all with
                Dates = Map.ofList [ CaseDateFilter.ReceivedFrom, date "2026-10-01" ]
            }

        let! missing = read owner received CaseGrouping.ReceivedMonth
        Expect.equal missing.Counts.Total 8L "A bounded received date excludes cases without a date"

        let! datedList =
            Service.list
                owner
                {
                    Traversal = None
                    Filter = received
                    Page = { AfterCursor = None; Limit = 20 }
                }
                token

        Expect.equal
            ((success datedList).Items
             |> List.map (fun row -> caseAlias fixture row.CaseId)
             |> List.sort)
            [
                "REPORT-10"
                "REPORT-11"
                "REPORT-12"
                "REPORT-13"
                "REPORT-14"
                "REPORT-15"
                "REPORT-16"
                "REPORT-17"
            ]
            "The fixed received lower bound includes dated cases and excludes the undated companions"

        let reader =
            PrincipalKey.human "https://issuer.example/" "scoped-report-reader"
            |> Result.defaultWith (fun issue -> failtestf "Synthetic reader: %A" issue)

        let! registration =
            personSubmission
                fixture.Store
                (id fixture 20)
                reader
                None
                "people.register"
                (Submissions.profile DomainInputs.actorProfile)

        let! registered = ApprovedService.executeSubmission owner registration token
        acceptedPeople registered

        for ix, target in [ 21, 10; 22, 16 ] do
            let! granted =
                grant
                    owner
                    (id fixture ix)
                    reader
                    {
                        GrantInput.Role = Role.CaseReader
                        Scope = GrantTarget.caseId (CaseFixtures.caseId (id fixture target))
                    }
                    true

            acceptedPeople granted

        let! restricted = read (core fixture reader) all CaseGrouping.ReceivedMonth
        Expect.equal restricted.Counts.Total 2L "Reporting keeps the same case-read selection"

        Expect.equal
            (groups restricted)
            (Map.ofList [ "2026-10", 1L; "2026-11", 1L ])
            "Groups cannot reveal other cases"

        Expect.equal
            (currencyRows restricted |> List.choose _.Claimed |> List.map _.Cases)
            [ 1L ]
            "Totals cannot include excluded cases"

        let scoped = core fixture reader

        let selection =
            {
                Filter = all
                GroupBy = Some CaseGrouping.ReceivedMonth
            }

        let request =
            {
                Selection = selection
                Page = { AfterCursor = None; Limit = 1 }
            }

        let! initial = Service.caseSummary scoped request token
        let initial = success initial
        Expect.equal (groups initial) (Map.ofList [ "2026-10", 1L ]) "The first observed source"
        Expect.isSome initial.NextCursor "The scoped reader can continue"

        let! added = openCase fixture owner 24 (Some "2026-11-14") (Some "0")
        accepted added |> ignore

        for number, target, enabled in [ 25, 10, false; 26, 19, true; 27, 24, true ] do
            let! changed =
                grant
                    owner
                    (id fixture number)
                    reader
                    {
                        Role = Role.CaseReader
                        Scope = GrantTarget.caseId (CaseFixtures.caseId (id fixture target))
                    }
                    enabled

            acceptedPeople changed

        let! continued =
            Service.caseSummary
                scoped
                { request with
                    Page =
                        { request.Page with
                            AfterCursor = initial.NextCursor
                        }
                }
                token

        Expect.equal
            continued
            (Outcome.Rejected Refusal.TraversalChanged)
            "Changed case access requires a fresh report traversal"

        let! refreshed = read scoped all CaseGrouping.ReceivedMonth

        Expect.equal
            refreshed.Counts.Total
            3L
            "A fresh report counts the newly authorized selection"

        Expect.equal
            (groups refreshed)
            (Map.ofList [ "2026-10", 1L; "2026-11", 1L; "NOT_RECORDED", 1L ])
            "A fresh report groups only currently readable cases"

        let claim = currencyRows refreshed |> List.choose _.Claimed |> List.exactlyOne

        Expect.equal
            (DecimalTotal.format claim.Amount, claim.Cases)
            ("0", 1L)
            "New zero claim replaces the revoked 100 amount"

        Expect.isEmpty
            (currencyRows refreshed |> List.choose _.NetPaid)
            "The revoked case's return is excluded"

        Expect.isTrue
            (refreshed.Basis.ObservedAt >= initial.Basis.ObservedAt)
            "The fresh report states its own observation"
    }

let private outcomes (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture

        for number in 10..13 do
            let! opened = openCase fixture owner number None None
            accepted opened |> ignore

        for ix, target, outcome in [ 20, 10, "SETTLED"; 21, 11, "SETTLED"; 22, 12, "DECLINED" ] do
            let! closed =
                ApprovedService.executeSubmission
                    owner
                    (request
                        fixture
                        ix
                        ($"REPORT-{target}")
                        1L
                        "case.close"
                        (Map.ofList
                            [
                                Submissions.field BusinessField.Outcome,
                                SubmissionValue.Text outcome
                            ]))
                    token

            accepted closed |> ignore

        let! grouped = read owner CaseListFilter.empty CaseGrouping.Outcome

        Expect.equal
            (groups grouped)
            (Map.ofList [ "SETTLED", 2L; "DECLINED", 1L; "NOT_CLOSED", 1L ])
            "Only a recorded closure outcome joins its group"

        let! _ = verified database
        ()
    }

let private traversal (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture
        let month = DateOnly(2018, 1, 1)

        for index in 0..50 do
            let day =
                month
                    .AddMonths(index)
                    .ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture)

            let! opened = openCase fixture owner (index + 10) (Some day) (Some "1")
            accepted opened |> ignore

        let selection =
            {
                Filter = CaseListFilter.empty<string>
                GroupBy = Some CaseGrouping.ReceivedMonth
            }

        let read selection cursor =
            Service.caseSummary
                owner
                {
                    Selection = selection
                    Page = { AfterCursor = cursor; Limit = 50 }
                }
                token

        let! firstResult = read selection None
        let first = success firstResult
        let! tailResult = read selection first.NextCursor
        let tail = success tailResult

        let month (row: CaseSummaryGroup) =
            row.Group |> Option.map CaseGroupKey.token

        Expect.equal first.Groups.Length 50 "First report page uses the declared row bound"
        Expect.equal (first.Groups |> List.map month |> List.head) (Some "2018-01") "First month"

        Expect.equal
            (first.Groups |> List.map month |> List.last)
            (Some "2022-02")
            "Last month before the boundary"

        Expect.equal (tail.Groups |> List.map month) [ Some "2022-03" ] "Only the remaining month"

        Expect.equal
            (first.Counts.Total, tail.Counts.Total)
            (51L, 51L)
            "Counts describe the whole selection"

        Expect.isNone tail.NextCursor "Final page terminates"

        for page in [ first; tail ] do
            let human = CaseTotalsScreen.document page

            Expect.equal
                (human.Screen.Regions
                 |> List.filter (fun region -> region.Role = RegionRole.Results)
                 |> List.length)
                1
                "One Results region"

            Expect.equal human.NextCursor page.NextCursor "HUMAN preserves the page continuation"

        let! wrongGrouping =
            read
                { selection with
                    GroupBy = Some CaseGrouping.RegisteredMonth
                }
                first.NextCursor

        Expect.equal
            wrongGrouping
            (Outcome.Rejected Refusal.InvalidCursor)
            "Grouping binds the cursor"

        let! wrongFilter =
            read
                { selection with
                    Filter =
                        { selection.Filter with
                            Text = Some "REPORT-10"
                        }
                }
                first.NextCursor

        Expect.equal wrongFilter (Outcome.Rejected Refusal.InvalidCursor) "Filter binds the cursor"
        let! malformed = read selection (Some "bad!")

        Expect.equal
            malformed
            (Outcome.Rejected Refusal.InvalidCursor)
            "Malformed positions are refused"

        let empty =
            { selection with
                Filter =
                    { selection.Filter with
                        Text = Some "UNMATCHED-FIELD-REPORT"
                    }
            }

        let! groupedEmpty = read empty None
        let groupedEmpty = success groupedEmpty
        Expect.equal groupedEmpty.Counts.Total 0L "The empty selection has zero cases"
        Expect.isEmpty groupedEmpty.Groups "An empty grouped report has no data rows"
        let! overallEmpty = read { empty with GroupBy = None } None
        let overallEmpty = success overallEmpty

        Expect.equal
            (Encoding.UTF8.GetString(CaseSummaryCsv.rows overallEmpty))
            "ALL_CASES,0,,,,,,,\r\n"
            "The ungrouped empty scope retains exactly one blank-currency row"

        let! exported =
            ClaimGrind.Server.CsvExport.traversal
                (Service.exportSource owner)
                (ExportSelection.CaseSummary selection)
            |> ClaimGrind.Server.CsvExport.materialize 65536 token

        let document = exported |> Result.defaultWith (sprintf "%A" >> failtest)
        let csv = document.Bytes

        Expect.equal
            document.RowCount
            51
            "Audit count covers actual encoded rows across continuations"

        let expected =
            [ CaseSummaryCsv.header; CaseSummaryCsv.rows first; CaseSummaryCsv.rows tail ]
            |> Array.concat

        Expect.equal
            csv
            expected
            "Complete export includes one header and the same two ordered pages"

        let lines =
            Encoding.UTF8.GetString(csv).Split("\r\n", StringSplitOptions.RemoveEmptyEntries)

        Expect.equal lines.Length 52 "Exactly 51 records and one header"

        Expect.equal
            lines[0]
            "group,casesInGroup,currency,claimed,claimedCases,payable,payableCases,netPaid,netPaidCases"
            "The CSV heading identifies what the count counts"

        Expect.equal lines[51] "2022-03,1,EUR,1,1,,,," "Authored final record"
    }

let private currencyBoundary (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture
        let currencies = CodeVocabularies.currencies |> List.take 54 |> List.sort

        for index, currency in List.indexed currencies do
            let received = if index < 51 then "2026-08-01" else "2026-09-01"

            let! opened =
                openCaseInCurrency fixture owner (index + 10) (Some received) currency (Some "1")

            accepted opened |> ignore

        for grouping in [ Some CaseGrouping.ReceivedMonth; None ] do
            let request =
                {
                    Selection =
                        {
                            Filter = CaseListFilter.empty<string>
                            GroupBy = grouping
                        }
                    Page = { AfterCursor = None; Limit = 50 }
                }

            let! first = Service.caseSummary owner request token
            let first = success first

            let! next =
                Service.caseSummary
                    owner
                    { request with
                        Page =
                            { request.Page with
                                AfterCursor = first.NextCursor
                            }
                    }
                    token

            let next = success next

            let subject (row: CaseCurrencyTotals) = Currency.format row.Currency

            Expect.equal
                (currencyRows first |> List.map subject)
                (List.take 50 currencies)
                "The first 50 ordinal currencies"

            Expect.equal
                (currencyRows next |> List.map subject)
                (List.skip 50 currencies)
                "The remaining currencies"

            Expect.equal
                (first.Counts.Total, next.Counts.Total)
                (54L, 54L)
                "Page boundary does not change the scope count"

            Expect.isNone next.NextCursor "No further rows"

            if grouping.IsSome then
                Expect.equal
                    (first.Groups.Head.Count, next.Groups.Head.Count)
                    (51L, 51L)
                    "The same group straddles the row boundary"

        let who = CaseFixtures.actorId (id fixture 1)

        for number in 10..11 do
            let! updated =
                ApprovedService.executeSubmission
                    owner
                    (Submissions.createRaw
                        "work.update"
                        (id fixture (number + 70))
                        (OperationBinding.Work(caseTarget fixture ($"REPORT-{number}"), 0L))
                        (Submissions.work
                            {
                                Responsible = WorkValue.Set(ActorId.format who)
                                Summary = WorkValue.Keep
                            }))
                    token

            accepted updated |> ignore

        let request =
            {
                Selection =
                    {
                        Filter = CaseListFilter.empty<string>
                        GroupBy = Some CaseGrouping.Responsible
                    }
                Page = { AfterCursor = None; Limit = 1 }
            }

        let! first = Service.caseSummary owner request token
        let first = success first
        Expect.isSome first.NextCursor "The responsible account spans multiple currency rows"

        let account row =
            match (row: CaseSummaryGroup).Group with
            | Some(CaseGroupKey.Responsible account) -> account
            | _ -> failtest "Concrete responsible groups precede missing"

        let! rename =
            personSubmission
                fixture.Store
                (id fixture 90)
                fixture.Owner
                None
                "people.setProfile"
                (Submissions.profile
                    { DomainInputs.actorProfile with
                        DisplayName = "Renamed report owner"
                    })

        let! changed = ApprovedService.executeSubmission owner rename token
        acceptedPeople changed

        let! continued =
            Service.caseSummary
                owner
                { request with
                    Page =
                        { request.Page with
                            AfterCursor = first.NextCursor
                        }
                }
                token

        Expect.equal
            continued
            (Outcome.Rejected Refusal.TraversalChanged)
            "A changed responsible-account caption requires a fresh traversal"

        Expect.equal
            (account first.Groups.Head).ActorId
            who
            "The first row uses immutable actor identity"

        let! refreshed = Service.caseSummary owner request token
        let refreshed = success refreshed
        Expect.isSome refreshed.NextCursor "The renamed account still spans multiple currency rows"

        let! next =
            Service.caseSummary
                owner
                { request with
                    Page =
                        { request.Page with
                            AfterCursor = refreshed.NextCursor
                        }
                }
                token

        let next = success next

        Expect.equal
            (account next.Groups.Head).ActorId
            who
            "A fresh traversal preserves the renamed account's group identity"

        Expect.equal
            (currencyRows next |> List.tryHead |> Option.map (_.Currency >> Currency.format))
            (Some currencies[1])
            "The next row is still the second currency"

        Expect.equal
            (account next.Groups.Head).DisplayName
            (DisplayName.Named(
                PartyName.parse "Renamed report owner"
                |> Result.defaultWith (string >> failtest)
            ))
            "The name is hydrated anew for the visible group"

    }

let private cacheEvidence () =
    task {
        let! database = PostgresFixture.createWithStatementCounts ()

        try
            let fixture = database.Fixture
            let! owner = caseWorker fixture

            for operation, received in [ 10, "2026-10-01"; 11, "2026-11-01" ] do
                let! opened = openCase fixture owner operation (Some received) (Some "1")
                accepted opened |> ignore

            use! observer = database.SuperuserSource.OpenConnectionAsync()

            let! _ =
                DatabaseSession.execute observer "CREATE EXTENSION pg_stat_statements" [||] token

            let calls needle =
                task {
                    let! rows =
                        DatabaseSession.rows
                            observer
                            "SELECT coalesce(sum(calls),0)::bigint FROM public.pg_stat_statements WHERE lower(query) LIKE $1"
                            [| box needle |]
                            token

                    return DatabaseSession.value<int64> 0 rows.Head
                }

            let read filter cursor =
                task {
                    let! page =
                        Service.caseSummary
                            owner
                            {
                                Selection =
                                    {
                                        Filter = filter
                                        GroupBy = Some CaseGrouping.ReceivedMonth
                                    }
                                Page = { AfterCursor = cursor; Limit = 1 }
                            }
                            token

                    return success page
                }

            let filter = CaseListFilter.empty<string>
            let! first = read filter None
            Expect.isSome first.NextCursor "Two groups require two pages"
            let! hit = read filter first.NextCursor
            Expect.equal hit.Groups.Length 1 "Continuation returns the second group"
            let! aggregates = calls "%with selected as materialized%"
            let! witnesses = calls "%select jsonb_build_array(c.case_id,%"
            Expect.equal aggregates 1L "An authorized hit avoids repeated aggregation"

            Expect.equal
                witnesses
                1L
                "The unchanged authenticated traversal avoids repeating its whole-scope proof"

            for index in 1..17 do
                let! _ =
                    read
                        { filter with
                            Text = Some $"absent-{index}"
                        }
                        None

                ()

            let! before = calls "%with selected as materialized%"
            let! miss = read filter first.NextCursor
            let! after = calls "%with selected as materialized%"

            Expect.equal
                after
                (before + 1L)
                "Eviction takes the SQL path on the same validated continuation"

            Expect.equal miss.Groups hit.Groups "A cache miss preserves the same authorized data"
            let firstMonth = DateOnly(2010, 1, 1)

            for index in 0..126 do
                let month =
                    firstMonth
                        .AddMonths(index)
                        .ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture)

                let! opened = openCase fixture owner (100 + index) (Some month) (Some "1")
                accepted opened |> ignore

            let! oversized = read filter None
            Expect.isSome oversized.NextCursor "A report with 129 groups requires continuation"
            let! beforeOversizedContinuation = calls "%with selected as materialized%"
            let! oversizedTail = read filter oversized.NextCursor
            let! afterOversizedContinuation = calls "%with selected as materialized%"

            Expect.equal
                afterOversizedContinuation
                (beforeOversizedContinuation + 1L)
                "An oversized report is deliberately not retained and continues through SQL"

            Expect.equal
                (groups oversizedTail |> Map.toList)
                [ "2010-02", 1L ]
                "The oversized fallback preserves the exact second group"
        finally
            database.Fixture.Dispose()
    }

let private caseExportWitnessWork (database: PostgresFixture.Database) =
    task {
        let stamp = DateTimeOffset(2026, 3, 8, 7, 30, 0, TimeSpan.Zero)
        let actor = CaseFixtures.actorId (id database.Fixture 1)
        use! connection = database.RuntimeSource.OpenConnectionAsync token
        let observations = ResizeArray<string>()

        let tx =
            ReadTx(connection, database.Installation, database.Cipher, stamp, token, ignore)

        let export = tx.ForExport(true, observations.Add)
        let mutable calls = 0
        let mutable currentWitness = "case-witness"

        let selection: CaseSelection =
            {
                DateBasis =
                    { DomainInputs.workBasis with
                        ObservedAt = stamp
                        BusinessDate = DateOnly(2026, 3, 8)
                    }
                Visibility = CaseVisibility.Every
                ActorId = actor
                ReadRoles = [ Role.CaseHandler ]
                ForbiddenRoles = []
                Filter = CaseListFilter.empty
            }

        let nextPage after =
            ScopedTraversal.pageByGeneration
                ListTraversal.EndOnChange
                (Some selection)
                export
                "qualification-case-export"
                actor
                (DateOnly(2026, 3, 8))
                Ok
                (fun value -> value)
                (fun () ->
                    calls <- calls + 1
                    System.Threading.Tasks.Task.FromResult(currentWitness))
                (fun _ -> System.Threading.Tasks.Task.FromResult(Some "position"))
                (fun value -> value)
                after

        let! first = nextPage None
        let cursor = first |> Result.defaultWith (string >> failtest) |> _.Next

        for _ in 1..10 do
            let! subsequent = nextPage cursor
            Expect.isOk subsequent "The same snapshot generation admits the same traversal"

        Expect.equal calls 1 "Only the first explicit page scans the case traversal witness"

        Expect.equal
            (List.ofSeq observations)
            (List.replicate 11 "case-witness")
            "Every page still supplies its witness for release comparison"

        let! owner = caseWorker database.Fixture
        let! refreshed = nextPage cursor
        Expect.isOk refreshed "An unrelated register change may leave the selection unchanged"
        Expect.equal calls 2 "A changed generation requires a new witness"

        let! opened = openCase database.Fixture owner 190 None None
        accepted opened |> ignore
        currentWitness <- "changed-case-witness"
        let! changed = nextPage cursor

        Expect.equal
            changed
            (Error Refusal.TraversalChanged)
            "A changed witness refuses the continuation"

        Expect.equal calls 3 "The witness is rechecked after a selection change"
    }

let private maximumEnvelope (database: PostgresFixture.Database) =
    task {
        let stamp = DateTimeOffset(2026, 3, 8, 7, 30, 0, TimeSpan.Zero)
        let actor = CaseFixtures.actorId (id database.Fixture 1)
        let capacity = Paging.MaximumAccessRequestCursorCharacters
        use! connection = database.RuntimeSource.OpenConnectionAsync token

        let tx =
            ReadTx(connection, database.Installation, database.Cipher, stamp, token, ignore)

        let emit length =
            ScopedTraversal.pageWithBasis
                tx
                "qualification-envelope"
                capacity
                actor
                (DateOnly(2026, 3, 8))
                Ok
                (fun value -> value)
                (fun () ->
                    System.Threading.Tasks.Task.FromResult(
                        {
                            Generation = "g"
                            ValidUntil = DateTimeOffset.MaxValue
                        }
                    ))
                (fun () -> System.Threading.Tasks.Task.FromResult "w")
                (fun _ _ -> System.Threading.Tasks.Task.FromResult(String('a', length)))
                false
                ListTraversal.EndOnChange
                None
                Some
                None

        // Independent byte calculation: 24,576 total bytes encode to 32,768 base64url
        // characters. The authenticated header uses 76 bytes and the traversal metadata 54.
        let! result = emit 24446

        let continuation =
            result |> Result.defaultWith (string >> failtest) |> _.Next |> Option.get

        Expect.equal
            continuation.Length
            capacity
            "The actual encrypted continuation reaches the published outer limit"

        let request cursor =
            Api.peopleRequests.Input.Write
                {
                    AfterCursor = Some cursor
                    Limit = 1
                    Traversal = None
                }

        Expect.isOk
            (Api.peopleRequests.Input.Read "$" (request continuation))
            "The request receiver accepts the emitted maximum"

        let data: AccessRequestPage =
            {
                Basis = ServiceContext.basis (core database.Fixture database.Fixture.Owner) stamp
                Items = []
                NextCursor = Some continuation
                ListChanged = false
            }

        let admit (codec: Codec<_>) value = codec.Read "$" (codec.Write value)
        let dataReply cursor = { data with NextCursor = Some cursor }

        let humanReply cursor =
            AccessRequestsScreen.document (dataReply cursor)

        Expect.isOk
            (admit ResponseCodecs.accessRequestsPage data)
            "The DATA decoder accepts the emitted maximum"

        Expect.isOk
            (admit HumanDocumentCodecs.document (humanReply continuation))
            "The HUMAN decoder accepts the emitted maximum"

        let tooLong = continuation + "A"

        let replace name value =
            function
            | JsonValue.Object fields ->
                fields
                |> List.map (fun (key, field) -> if name = key then key, value else key, field)
                |> JsonValue.Object
            | _ -> failtest "Expected an encoded object"

        let overflow name value =
            replace name (JsonValue.String tooLong) value

        Expect.isError
            (Api.peopleRequests.Input.Read "$" (request continuation |> overflow "cursor"))
            "Request rejects one character over"

        Expect.isError
            (ResponseCodecs.accessRequestsPage.Read
                "$"
                (ResponseCodecs.accessRequestsPage.Write data |> overflow "nextCursor"))
            "DATA rejects one character over"

        Expect.isError
            (HumanDocumentCodecs.document.Read
                "$"
                (HumanDocumentCodecs.document.Write(humanReply continuation)
                 |> overflow "nextCursor"))
            "HUMAN rejects one character over"

        let mutable refused = false

        try
            let! _ = emit 24447
            ()
        with :? RecordCorruptException ->
            refused <- true

        Expect.isTrue
            refused
            "The first larger representable authenticated envelope is withheld before serialization"
    }

let private contributionReconciliation (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture

        let on day =
            { owner with
                Calendar =
                    { new IBusinessCalendar with
                        member _.TimeZoneId = owner.Calendar.TimeZoneId
                        member _.CivilTime = owner.Calendar.CivilTime
                        member _.DateAt _ = CalendarDate.value (date day)
                    }
            }

        let observation = on "2026-04-02"
        let! first = openCase fixture (on "2026-01-01") 10 (Some "2026-01-01") (Some "0")
        accepted first |> ignore
        let! second = openCase fixture (on "2026-03-03") 11 None (Some "11")
        accepted second |> ignore
        let! moneyless = openCase fixture observation 12 None None
        accepted moneyless |> ignore

        let execute number target revision act fields =
            task {
                let! result =
                    ApprovedService.executeSubmission
                        observation
                        (request fixture number target revision act fields)
                        token

                accepted result |> ignore
            }

        let firstTarget, secondTarget = "REPORT-10", "REPORT-11"

        do!
            execute
                20
                firstTarget
                1L
                "case.decide"
                (Submissions.fields
                    [
                        BusinessField.PaymentDecisionDate, "2026-01-02"
                        BusinessField.PayableAmount, "0"
                        BusinessField.PayableCurrency, "EUR"
                    ])

        let transfer number target revision direction amount currency =
            Submissions.fields
                [
                    BusinessField.PaymentDate, "2026-03-03"
                    BusinessField.PaidAmount, amount
                    BusinessField.PaidCurrency, currency
                ]
            |> Map.add
                (Submissions.input InputTarget.PaymentDirection)
                (SubmissionValue.Text direction)
            |> execute number target revision "case.recordPayment"

        do! transfer 21 firstTarget 2L "PAID" "5" "EUR"
        do! transfer 22 firstTarget 3L "PAID" "7.01" "USD"
        do! transfer 23 secondTarget 1L "RETURNED" "5" "EUR"

        let who = CaseFixtures.actorId (id fixture 1)

        let! assigned =
            ApprovedService.executeSubmission
                (on "2026-04-01")
                (Submissions.createRaw
                    "work.update"
                    (id fixture 24)
                    (OperationBinding.Work(caseTarget fixture firstTarget, 0L))
                    (Submissions.work
                        {
                            Responsible = WorkValue.Set(ActorId.format who)
                            Summary = WorkValue.Keep
                        }))
                token

        accepted assigned |> ignore

        let! closed =
            ApprovedService.executeSubmission
                (on "2026-04-01")
                (request
                    fixture
                    25
                    firstTarget
                    4L
                    "case.close"
                    (Submissions.fields [ BusinessField.Outcome, "DECLINED" ]))
                token

        accepted closed |> ignore

        let mutable cursor = None
        let listed = ResizeArray<CaseSummary>()
        let mutable basis = None

        for index in 1..3 do
            let! page =
                Service.list
                    observation
                    {
                        Traversal = None
                        Filter = CaseListFilter.empty<string>
                        Page = { Limit = 1; AfterCursor = cursor }
                    }
                    token

            let page = success page
            Expect.hasLength page.Items 1 "Pagination stays at the case grain"
            Expect.equal page.NextCursor.IsSome (index < 3) "One continuation per remaining case"
            listed.AddRange page.Items
            cursor <- page.NextCursor
            basis <- Some page.Basis

        let basis = basis |> Option.get

        let csv =
            Array.append CaseCsv.csvHeader (CaseCsv.csvRows basis listed)
            |> Encoding.UTF8.GetString

        let csvLines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
        let columns = csvLines[0].Split(',')

        let rows =
            csvLines[1..]
            |> Array.map (fun line -> Array.zip columns (line.Split(',')) |> Map.ofArray)

        Expect.hasLength rows 4 "Two currencies, one currency, and one moneyless case"

        Expect.hasLength
            (rows |> Array.filter (fun row -> row["currency"] = ""))
            1
            "One moneyless row"

        let absent fallback value = if value = "" then fallback else value

        let month fallback (value: string) =
            if value = "" then fallback else value.Substring(0, 7)

        let band days =
            if days <= 30 then "0-30"
            elif days <= 90 then "31-90"
            elif days <= 180 then "91-180"
            elif days <= 365 then "181-365"
            else "366+"

        let group grouping (row: Map<string, string>) =
            match grouping with
            | None -> ""
            | Some CaseGrouping.RegisteredMonth -> month "" row["registeredOn"]
            | Some CaseGrouping.ReceivedMonth -> month "NOT_RECORDED" row["receivedOn"]
            | Some CaseGrouping.ClosedMonth -> month "NOT_CLOSED" row["closedOn"]
            | Some CaseGrouping.Outcome -> absent "NOT_CLOSED" row["outcome"]
            | Some CaseGrouping.Responsible -> absent "UNASSIGNED" row["responsible.actorId"]
            | Some CaseGrouping.DaysOpen ->
                band (Int32.Parse(row["daysOpen"], Globalization.CultureInfo.InvariantCulture))

        let amount (raw: string) =
            Decimal.Parse(raw, Globalization.CultureInfo.InvariantCulture)

        let contribution (rows: Map<string, string> array) key =
            let values =
                rows
                |> Array.choose (fun row ->
                    if row[key] = "" then
                        None
                    else
                        Some(row["caseId"], amount row[key]))

            if values.Length = 0 then
                None
            else
                Some(
                    Array.sumBy snd values,
                    values |> Array.map fst |> Array.distinct |> Array.length
                )

        let expected grouping =
            rows
            |> Array.groupBy (group grouping)
            |> Array.collect (fun (key, cases) ->
                let count =
                    cases |> Array.map (fun row -> row["caseId"]) |> Array.distinct |> Array.length

                let money = cases |> Array.filter (fun row -> row["currency"] <> "")

                if money.Length = 0 then
                    [| (key, ""), (count, None, None, None) |]
                else
                    money
                    |> Array.groupBy (fun row -> row["currency"])
                    |> Array.map (fun (currency, items) ->
                        (key, currency),
                        (count,
                         contribution items "claimed",
                         contribution items "payable",
                         contribution items "netPaid")))
            |> Map.ofArray

        for grouping in None :: (Vocabulary.all CaseGrouping.vocabulary |> List.map Some) do
            let! report =
                Service.caseSummary
                    observation
                    {
                        Selection =
                            {
                                Filter = CaseListFilter.empty<string>
                                GroupBy = grouping
                            }
                        Page = { Limit = 50; AfterCursor = None }
                    }
                    token

            let report = success report
            Expect.equal report.Basis.BusinessDate basis.BusinessDate "Same business observation"

            let actual =
                report.Groups
                |> List.collect (fun group ->
                    let name =
                        group.Group |> Option.map CaseGroupKey.token |> Option.defaultValue ""

                    let currencies =
                        if group.Currencies.IsEmpty then
                            [ None ]
                        else
                            List.map Some group.Currencies

                    let read (measure: CurrencyTotal option) =
                        measure
                        |> Option.map (fun total ->
                            amount (DecimalTotal.format total.Amount), int total.Cases)

                    currencies
                    |> List.map (fun row ->
                        let currency =
                            row
                            |> Option.map (_.Currency >> Currency.format)
                            |> Option.defaultValue ""

                        (name, currency),
                        (int group.Count,
                         read (row |> Option.bind _.Claimed),
                         read (row |> Option.bind _.Payable),
                         read (row |> Option.bind _.NetPaid))))
                |> Map.ofList

            Expect.equal actual (expected grouping) ("CSV reconciles for " + string grouping)

        Expect.equal
            ((expected None)["", "EUR"] |> fun (_, _, _, net) -> net)
            (Some(0M, 2))
            "Opposite nonzero balances remain two contributing cases"
    }

[<Tests>]
let tests =
    testList
        "reporting with the published case selection"
        [
            testCaseAsync
                "report traversal measures an authorized hit and SQL fallback after cache eviction"
                (async { do! cacheEvidence () |> Async.AwaitTask })
            testCaseAsync
                "actual maximum outer continuation fits HUMAN and DATA receivers and the request boundary"
                (run maximumEnvelope)
            testCaseAsync
                "paged case exports reuse a witness only within the observed register generation"
                (run caseExportWitnessWork)
            testCase "Europe/Riga business date crosses midnight before UTC" (fun () ->
                let instant = DateTimeOffset(2026, 11, 30, 22, 30, 0, TimeSpan.Zero)

                let calendar =
                    ClaimGrind.Application.Storage.BusinessCalendar.resolve "Europe/Riga"

                let result =
                    CaseReportDates.record
                        (CalendarDate.ofDate (calendar.DateAt instant))
                        (Some CaseStatus.Opened)
                        None

                Expect.equal
                    result.Registered
                    (date "2026-12-01")
                    "Registration reports the local date")
            testCaseAsync
                "month grouping, date predicates, currency counts, access and CSV share authorized cases"
                (run monthReporting)
            testCaseAsync "current outcome projection groups the recorded closures" (run outcomes)
            testCaseAsync
                "case CSV contributions reconcile for every report grouping"
                (run contributionReconciliation)
            testCaseAsync
                "51 Received months traverse bounded HUMAN and complete CSV"
                (run traversal)
            testCaseAsync
                "report row cursor splits currencies across the group boundary"
                (run currencyBoundary)
        ]
