module ClaimGrind.IntegrationTests.WorklistQueryTests

open System
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.WorklistFixtures

let private page actor filter limit cursor =
    task {
        let! result =
            Service.list
                actor
                {
                    ConsistentSnapshot = None
                    Page = { AfterCursor = cursor; Limit = limit }
                    Filter = filter
                }
                token

        match result with
        | Outcome.Succeeded page -> return page
        | _ -> return failtestf "Worklist read failed: %A" result
    }

let private walk fixture (filter: CaseListFilter<string>) limit (membership: ExpectedCase list) =
    let names = membership |> List.map (fun row -> row.Reference) |> Set.ofList

    let ordered =
        expected
            fixture
            { CaseListFilter.empty with
                Order = filter.Order
                View = filter.View
            }
        |> List.filter (fun row -> Set.contains row.Reference names)

    task {
        let mutable cursor = None
        let mutable remaining = ordered
        let mutable finished = false
        let mutable pages = 0

        while not finished do
            let! postgres = page fixture.Service filter limit cursor
            let visible = remaining |> List.truncate limit

            Expect.equal
                (postgres.Items
                 |> List.map (fun row -> caseAlias fixture.Database.Fixture row.CaseId))
                (visible |> List.map _.Reference)
                "Page references follow the independent facet table and order"

            Expect.equal
                (postgres.Items |> List.map (fun row -> Revision.value row.Revision))
                (visible |> List.map _.Revision)
                "Every row retains its independently declared revision"

            remaining <- remaining |> List.skip visible.Length

            Expect.equal
                postgres.NextCursor.IsSome
                (not remaining.IsEmpty)
                "A cursor exists exactly when another independent expected row remains"

            cursor <- postgres.NextCursor
            pages <- pages + 1
            Expect.isLessThanOrEqual pages (cases.Length + 1) "Paging always makes progress"
            finished <- cursor.IsNone
    }

let private coversVocabulary vocabulary token sets =
    let declared = Vocabulary.entries vocabulary |> List.map snd |> Set.ofList
    let actual = sets |> List.map (List.map token >> Set.ofList) |> Set.ofList

    Expect.equal
        actual.Count
        (1 <<< declared.Count)
        "The explicit facet table covers the complete independent power set"

    Expect.equal actual.Count (List.length sets) "The table has no repeated facet set"

    actual
    |> Set.iter (fun choices ->
        Expect.isTrue
            (Set.isSubset choices declared)
            "Every table member belongs to the independent inventory")

let private namedQueues fixture =
    task {
        let queues =
            [
                "open and undecided",
                CaseListFilter.create
                    [ Lifecycle.Active ]
                    [ CaseStatus.Opened ]
                    [ CaseProgress.Undecided ]
                    None
                    (Some CaseListOrder.Reference),
                [ "mix-04" ]
                "decided and unpaid",
                CaseListFilter.create
                    [ Lifecycle.Active ]
                    []
                    [ CaseProgress.Decided ]
                    None
                    (Some CaseListOrder.Reference),
                [ "work-02"; "Work-11" ]
                "closed",
                CaseListFilter.create
                    []
                    [ CaseStatus.Closed ]
                    []
                    None
                    (Some CaseListOrder.Reference),
                [ "work-02"; "work-05"; "work-06"; "work-08"; "WORK-09"; "Work-10" ]
                "voided",
                CaseListFilter.create [ Lifecycle.Voided ] [] [] None (Some CaseListOrder.Reference),
                [ "work-03"; "work-07"; "work-08"; "WORK-09"; "Work-10"; "Work-12" ]
                "erased",
                CaseListFilter.create [ Lifecycle.Erased ] [] [] None (Some CaseListOrder.Reference),
                [ "work-13" ]
                "recent",
                CaseListFilter.create [] [] [] None (Some CaseListOrder.Recent),
                [
                    "mix-04"
                    "work-13"
                    "work-07"
                    "work-05"
                    "work-08"
                    "Work-11"
                    "work-03"
                    "work-06"
                    "Work-10"
                    "work-01"
                    "Work-12"
                    "work-02"
                    "WORK-09"
                ]
            ]

        for name, filter, references in queues do
            let rows =
                references
                |> List.map (fun reference ->
                    cases |> List.find (fun row -> row.Reference = reference))

            Expect.isNonEmpty rows ("The literal named queue is populated: " + name)

            for limit in [ 1; 2 ] do
                do! walk fixture filter limit rows
    }

let private views fixture =
    task {
        // These literal memberships do not call the Domain matcher or inspect SQL predicates.
        let expectedViews =
            [
                CaseView.NeedsAttention, [ "mix-04"; "work-01"; "Work-11" ]
                CaseView.Mine, []
                CaseView.Overdue, []
                CaseView.DueToday, []
                CaseView.NoPendingReminder, [ "mix-04"; "work-01"; "Work-11" ]
                CaseView.Unassigned, [ "mix-04"; "work-01"; "Work-11" ]
                CaseView.Undecided, [ "mix-04" ]
                CaseView.DecidedUnpaid, [ "Work-11" ]
                CaseView.Closed,
                [ "work-02"; "work-05"; "work-06"; "work-08"; "WORK-09"; "Work-10" ]
                CaseView.Voided,
                [ "work-03"; "work-07"; "work-08"; "WORK-09"; "Work-10"; "Work-12" ]
                CaseView.All,
                (expected fixture CaseListFilter.empty<string> |> List.map _.Reference)
            ]

        Expect.equal
            (expectedViews |> List.map fst |> Set.ofList)
            (Set.ofList CaseView.all)
            "Every closed view executes"

        for view, references in expectedViews do
            let filter =
                { CaseListFilter.empty<string> with
                    View = Some view
                }

            let rows =
                references
                |> List.map (fun reference ->
                    cases |> List.find (fun row -> row.Reference = reference))

            do! walk fixture filter 1 rows

        let intersection =
            { CaseListFilter.empty<string> with
                View = Some CaseView.DecidedUnpaid
                Statuses = [ CaseStatus.Closed ]
            }

        do! walk fixture intersection 1 []
    }

let private facets fixture =
    task {
        do! namedQueues fixture
        coversVocabulary Lifecycle.vocabulary Lifecycle.token lifecycleSets
        coversVocabulary CaseStatus.vocabulary CaseStatus.token statusSets
        coversVocabulary CaseProgress.vocabulary CaseProgress.token progressSets

        Expect.equal
            (orders |> List.map CaseListOrder.token |> Set.ofList)
            ((Vocabulary.entries CaseListOrder.vocabulary |> List.map snd) |> Set.ofList)
            "Every declared order executes"

        let scenarios =
            [
                for lifecycle in lifecycleSets do
                    for status in statusSets do
                        for progress in progressSets do
                            for order in orders do
                                let filter =
                                    CaseListFilter.create
                                        lifecycle
                                        status
                                        progress
                                        None
                                        (Some order)

                                let rows = expected fixture filter

                                for limit in limits do
                                    yield filter, limit, rows
            ]

        Expect.equal
            scenarios.Length
            ((1 <<< ((Vocabulary.entries Lifecycle.vocabulary |> List.map snd)).Length)
             * (1 <<< ((Vocabulary.entries CaseStatus.vocabulary |> List.map snd)).Length)
             * (1 <<< ((Vocabulary.entries CaseProgress.vocabulary |> List.map snd)).Length)
             * ((Vocabulary.entries CaseListOrder.vocabulary |> List.map snd)).Length
             * limits.Length)
            "Every facet set, declared order and page size executes"

        // The seeded fixture remains read-only. Independent walks can overlap Docker
        // round trips, while each walk still follows cursor pages in order.
        let pool =
            Npgsql.NpgsqlConnectionStringBuilder(fixture.Database.RuntimeSource.ConnectionString)

        let workers = ParallelOptions(MaxDegreeOfParallelism = min 8 pool.MaxPoolSize)

        do!
            Parallel.ForEachAsync(
                scenarios,
                workers,
                fun (filter, limit, rows) _ ->
                    ValueTask(
                        task {
                            try
                                do! walk fixture filter limit rows
                            with failure ->
                                return
                                    raise (
                                        InvalidOperationException(
                                            sprintf
                                                "Worklist walk failed for %A at page size %d."
                                                filter
                                                limit,
                                            failure
                                        )
                                    )
                        }
                    )
            )
    }

let private search fixture =
    task {
        // Expectations are literal: no product normalization or matching helper computes them.
        let samples =
            [
                "%", [ "mix-04" ]
                "_", [ "WORK-09" ]
                "\\", [ "work-02" ]
                "full", [ "Work-12" ]
                "RĪGAS", [ "mix-04"; "WORK-09" ]
                "¨", [ "mix-04"; "work-01" ]
                fixture.IssuedReferences["work-02"].ToLowerInvariant(), [ "work-02" ]
                "Private erased", []
            ]

        for text, references in samples do
            for order in orders do
                let filter = CaseListFilter.create [] [] [] (Some text) (Some order)

                let rows =
                    expected fixture filter
                    |> List.filter (fun row -> List.contains row.Reference references)

                for limit in [ 1; 2 ] do
                    do! walk fixture filter limit rows
    }

let private erasure fixture =
    task {
        use! connection = fixture.Database.OwnerSource.OpenConnectionAsync()
        let reference = fixture.IssuedReferences["work-13"]

        let! rows =
            DatabaseSession.rows
                connection
                "SELECT status,progress,search_text,changed_at,received_on,claimed_amount,claimed_currency,payable_amount,payable_currency FROM claimgrind.cases WHERE case_reference=$1"
                [| box reference |]
                token

        let row = List.exactlyOne rows

        for index in [ 0; 1; 2; 4; 5; 6; 7; 8 ] do
            Expect.isTrue
                (Convert.IsDBNull row[index])
                "Erasure physically clears every searchable/facet value"
        // Compare with the actual last case event, rather than relying on a guessed operation sequence.
        let! latest =
            DatabaseSession.rows
                connection
                "SELECT l.recorded_at FROM claimgrind.ledger l JOIN claimgrind.ledger_effects e ON e.operation_sequence=l.sequence WHERE e.part_kind='CASE' AND e.part_id=(SELECT case_id FROM claimgrind.cases WHERE case_reference=$1) ORDER BY e.revision DESC LIMIT 1"
                [| box reference |]
                token

        Expect.equal
            (DatabaseSession.instant 3 row)
            (DatabaseSession.instant 0 (List.exactlyOne latest))
            "Erasure advances changed_at to its accepted ledger instant"
    }

let private cursorBinding fixture =
    task {
        let all = CaseListFilter.empty<string>
        let! first = page fixture.Service all 1 None

        let cursor =
            first.NextCursor
            |> Option.defaultWith (fun () -> failtest "The seeded table must cross a page boundary")

        let changes =
            [
                CaseListFilter.create [ Lifecycle.Active ] [] [] None (Some CaseListOrder.Reference)
                CaseListFilter.create
                    []
                    [ CaseStatus.Opened ]
                    []
                    None
                    (Some CaseListOrder.Reference)
                CaseListFilter.create
                    []
                    []
                    [ CaseProgress.Decided ]
                    None
                    (Some CaseListOrder.Reference)
                CaseListFilter.create [] [] [] (Some "Rīgas") (Some CaseListOrder.Reference)
                CaseListFilter.create [] [] [] None (Some CaseListOrder.Reference)
                { all with View = Some CaseView.All }
            ]

        for filter in changes do
            let actor = fixture.Service

            let! result =
                Service.list
                    actor
                    {
                        ConsistentSnapshot = None
                        Page = { AfterCursor = Some cursor; Limit = 1 }
                        Filter = filter
                    }
                    token

            Expect.equal
                result
                (Outcome.Rejected Refusal.InvalidCursor)
                "A cursor cannot be replayed under a different facet, search or order"
    }

[<Tests>]
let tests =
    testList
        "PostgreSQL worklist contracts"
        [
            testCaseAsync "all facet sets orders and page boundaries agree" (run facets)
            testCaseAsync "closed views and explicit filter intersections agree" (run views)
            testCaseAsync
                "literal wildcard Unicode normalization and erased-name search agree"
                (run search)
            testCaseAsync
                "erasure clears projected text and facets at its ledger instant"
                (run erasure)
            testCaseAsync "cursors reject every changed filter dimension" (run cursorBinding)
        ]
    |> testSequenced
