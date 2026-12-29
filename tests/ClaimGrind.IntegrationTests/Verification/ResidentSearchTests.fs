/// Resident search must find the same cases as the database's substring search, unseal only what a
/// page examines, and apply visibility before it unseals, counts or pages.
module ClaimGrind.IntegrationTests.ResidentSearchTests

open System
open System.Threading
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.ReadModel
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private token = CancellationToken.None

/// Descriptions with folded and unfolded scripts, a character outside the basic plane, case
/// variants, LIKE metacharacters, and three-scalar pieces that occur apart but not together.
let private descriptions =
    [
        @"Ångström_50% damage\rear"
        "STRASSE flood; Maß unit"
        "Σίσυφος rolled 東京都 🚗 abc bcd"
        "plain damage to rear door"
        @"100%_ match __ \\ backslashes"
    ]

let private summary = "Mélange handling summary"

let private queries =
    [
        // One scalar.
        "a"
        "ß"
        "%"
        "_"
        @"\"
        "🚗"
        "東"
        "Σ"
        // Two scalars.
        "ss"
        "50"
        "%_"
        "__"
        "ÅN"
        // Three scalars.
        "str"
        "ÅNG"
        "cc-"
        "東京都"
        "bcd"
        // Five scalars.
        "ström"
        "50% d"
        "MAßUN"
        "σίσυφ"
        // Ten scalars.
        "angstrom_5"
        "amage to r"
        "MÉLANGE HA"
        // Pieces present apart but not together, and absent.
        "abcd"
        "zzzz"
        "e\\r"
    ]

let private execute actor (database: PostgresFixture.Database) number taskName binding inputs =
    task {
        let submission =
            Submissions.create taskName (id database.Fixture number) binding inputs

        let! reply = ApprovedService.executeSubmission actor submission token

        match reply.Outcome with
        | ExecuteResult.Accepted _ -> ()
        | other -> failtestf "Expected accepted %s/%d, received %A" taskName number other
    }

let private openCase actor (database: PostgresFixture.Database) number (description: string) =
    execute
        actor
        database
        number
        "case.open"
        (Binding.CaseNew Revision.zero)
        (Submissions.fields (RegistrationInput.values DomainInputs.registration)
         |> Map.add
             (Submissions.field BusinessField.IncidentDescription)
             (SubmissionValue.Text description))

let private target (database: PostgresFixture.Database) number =
    CaseSelector.Id(CaseId.create (id database.Fixture number) |> Option.get)

let private projectionRows (database: PostgresFixture.Database) =
    task {
        use budget = new PageBudget(Verification.pageBytes)

        let! scan =
            DatabaseSession.read database.AuditorSource token (fun connection ->
                Verification.historyWithin
                    1
                    1
                    budget
                    connection
                    database.Installation
                    database.Cipher
                    None
                    token)

        let state = scan |> Result.defaultWith (failtestf "History diverged: %A")

        return
            match Replay.familyRows state, Replay.peopleRows state with
            | Ok families, Ok people -> families, people, state.Head
            | other -> failtestf "Projection rows diverged: %A" other
    }

let private model (database: PostgresFixture.Database) keys =
    task {
        let! families, people, _ = projectionRows database
        return ResidentReadModel.build keys 4 families people
    }

/// The examination budgets that take each path: candidates sorted into the list order, and a
/// bounded walk of the list order.
let private examinations = [ CaseSearchText.ExaminationBudget; 2 ]

let private query raw =
    CaseSearchText.parse raw
    |> Result.defaultWith (failtestf "The query %s is admitted: %A" raw)

/// The database's case search, as the case selection writes it.
let private stored (database: PostgresFixture.Database) (text: CaseSearchText) =
    task {
        let! rows =
            DatabaseSession.read database.RuntimeSource token (fun connection ->
                DatabaseSession.rows
                    connection
                    """SELECT case_id FROM claimgrind.cases c
                       WHERE c.search_text LIKE '%' || $1 || '%' ESCAPE chr(92)
                          OR c.work_search_text LIKE '%' || $1 || '%' ESCAPE chr(92)"""
                    [| box (LikePattern.escapeLiteral (CaseSearchText.value text)) |]
                    token)

        return rows |> List.map (DatabaseSession.value<Guid> 0) |> List.sort
    }

let private orders =
    [
        CaseListOrder.Reference, "upper(c.case_reference COLLATE \"C\") ASC"
        CaseListOrder.Recent, "c.changed_at DESC,upper(c.case_reference COLLATE \"C\") ASC"
        CaseListOrder.Received,
        "c.received_on ASC NULLS LAST,upper(c.case_reference COLLATE \"C\") ASC"
        CaseListOrder.NextReminder,
        "c.follow_up ASC NULLS LAST,upper(c.case_reference COLLATE \"C\") ASC"
    ]

/// The database's case search in a list order, as the case list writes it.
let private storedInOrder (database: PostgresFixture.Database) (text: CaseSearchText) sorting =
    task {
        let! rows =
            DatabaseSession.read database.RuntimeSource token (fun connection ->
                DatabaseSession.rows
                    connection
                    $"""SELECT case_id FROM claimgrind.cases c
                       WHERE c.search_text LIKE '%%' || $1 || '%%' ESCAPE chr(92)
                          OR c.work_search_text LIKE '%%' || $1 || '%%' ESCAPE chr(92)
                       ORDER BY {sorting}"""
                    [| box (LikePattern.escapeLiteral (CaseSearchText.value text)) |]
                    token)

        return rows |> List.map (DatabaseSession.value<Guid> 0)
    }

/// Every page of a search, following each page's continuation, with the pages it took.
let private followed (model: ResidentReadModel) text visible order size budget examination =
    let rec next after pages =
        let page =
            model.SearchCasePage(text, visible, order, after, size, budget, examination)

        let pages = page :: pages

        match page.Next with
        | Some position -> next (Some position) pages
        | None -> List.rev pages

    let pages = next None []
    pages |> List.collect (fun page -> page.Rows |> List.map _.CaseId), pages

let private sameCasesAsTheDatabase (database: PostgresFixture.Database) =
    task {
        let! actor = caseWorker database.Fixture

        for index, description in List.indexed descriptions do
            do! openCase actor database (1000 * (index + 1)) description

        do!
            execute
                actor
                database
                5001
                "work.update"
                (Binding.Work(target database 4000, Revision.zero))
                (Submissions.work
                    {
                        Responsible = WorkValue.Keep
                        Summary = WorkValue.Set summary
                    })

        let! model = model database (ResidentKeys.ofCipher database.Cipher)
        let mutable matched = 0

        for raw in queries do
            let text = query raw
            let! expected = stored database text

            let actual, _ =
                followed
                    model
                    text
                    (fun _ -> true)
                    CaseListOrder.Reference
                    2
                    CaseSearchText.ConfirmationBudget
                    CaseSearchText.ExaminationBudget

            Expect.equal (List.sort actual) expected $"The same cases for the query {raw}"
            matched <- matched + if expected.IsEmpty then 0 else 1

        Expect.isGreaterThan matched (queries.Length - 4) "Most queries match some case"

        for order, sorting in orders do
            for raw in [ "a"; "ström"; "damage" ] do
                let text = query raw
                let! expected = storedInOrder database text sorting

                for examination in examinations do
                    let actual, _ = followed model text (fun _ -> true) order 1 1 examination

                    Expect.equal
                        actual
                        expected
                        $"The database's order {order} for the query {raw}, examining {examination}"

        let abcd = query "abcd"

        Expect.isNonEmpty
            (model.CaseSearch.Candidates(CaseSearchText.value abcd, fun _ -> true))
            "Pieces that occur apart make a candidate that confirmation rejects"
    }

let private phrase = "water damage report"
let private pageSize = 3

/// A model whose unsealing is recorded by owner.
let private recorded (database: PostgresFixture.Database) =
    let opened = Collections.Concurrent.ConcurrentQueue<Guid>()
    let keys = ResidentKeys.ofCipher database.Cipher

    { keys with
        Open =
            fun owner envelope ->
                opened.Enqueue owner
                keys.Open owner envelope
    },
    opened

let private seedPhrase (database: PostgresFixture.Database) cases =
    task {
        let! actor = caseWorker database.Fixture

        for index in 1..cases do
            do! openCase actor database (1000 * index) $"{phrase} {index}"
    }

let private aPageUnsealsOnlyWhatItExamines (database: PostgresFixture.Database) =
    task {
        let cases = 12
        do! seedPhrase database cases
        let keys, opened = recorded database
        let! model = model database keys
        opened.Clear()

        let page =
            model.SearchCasePage(
                query phrase,
                (fun _ -> true),
                CaseListOrder.Reference,
                None,
                pageSize,
                CaseSearchText.ConfirmationBudget,
                CaseSearchText.ExaminationBudget
            )

        Expect.equal page.Rows.Length pageSize "A full page"
        Expect.isSome page.Next "The page says there is more"
        Expect.isLessThanOrEqual opened.Count pageSize "A page unseals no more than its size"

        let all, _ =
            followed
                model
                (query phrase)
                (fun _ -> true)
                CaseListOrder.Reference
                pageSize
                CaseSearchText.ConfirmationBudget
                CaseSearchText.ExaminationBudget

        Expect.equal all.Length cases "Every case matches"
    }

/// Two audiences see disjoint halves. Each one's page holds only its own cases, and no case the
/// other sees is unsealed for it.
let private visibilityBeforePaging (database: PostgresFixture.Database) =
    task {
        do! seedPhrase database 12
        let keys, opened = recorded database
        let! model = model database keys

        let halves =
            model.Cases |> Seq.map _.CaseId |> Seq.sort |> Seq.indexed |> List.ofSeq

        let audience parity =
            halves
            |> List.filter (fun (index, _) -> index % 2 = parity)
            |> List.map snd
            |> Set.ofList

        for parity, examination in List.allPairs [ 0; 1 ] examinations do
            let sees = audience parity
            opened.Clear()

            let page, _ =
                followed
                    model
                    (query phrase)
                    (fun row -> sees.Contains row.CaseId)
                    CaseListOrder.Recent
                    pageSize
                    CaseSearchText.ConfirmationBudget
                    examination

            Expect.equal
                (Set.ofList page)
                sees
                $"Audience {parity} finds exactly its own cases, examining {examination}"

            Expect.all page sees.Contains $"Audience {parity} sees only its own cases"

            Expect.all
                (List.ofSeq opened)
                sees.Contains
                $"Audience {parity} unseals only cases it sees"
    }

/// Every page of a search, checking that no request unseals more than its budget.
let private budgetedPages
    (model: ResidentReadModel)
    (opened: Collections.Concurrent.ConcurrentQueue<Guid>)
    text
    order
    budget
    examination
    =
    let rec next after pages =
        let before = opened.Count
        let mutable examined = 0

        let visible _ =
            examined <- examined + 1
            true

        let page =
            model.SearchCasePage(text, visible, order, after, 10, budget, examination)

        Expect.isLessThanOrEqual
            examined
            examination
            $"A request in order {order} examines no more than {examination} cases"

        Expect.isLessThanOrEqual
            (opened.Count - before)
            budget
            $"A request in order {order} unseals no more than its budget"

        match page.Next with
        | Some position -> next (Some position) (page :: pages)
        | None -> List.rev (page :: pages)

    next None []

/// This test and the visibility test are what catch a walk that loses its continuation: the
/// equivalence test's walk-path queries match almost every case, so their pages refill from
/// matches and never depend on resuming after a walked stretch with none. Keep all three.
/// Candidates that hold every piece of a long query without holding the query are confirmed
/// within the budget per request; following the continuations finds exactly the database's cases.
let private aRequestConfirmsWithinItsBudget (database: PostgresFixture.Database) =
    task {
        let! actor = caseWorker database.Fixture

        for index in 1..12 do
            let text =
                if index % 6 = 0 then
                    $"aaaa {index}"
                else
                    $"aaa baaa {index}"

            do! openCase actor database (1000 * index) text

        let keys, opened = recorded database
        let! model = model database keys
        let text = query "aaaa"
        // Two matches among twelve candidates: at least four of six requests find none.
        let budget = 2

        for order, sorting in orders do
            let! expected = storedInOrder database text sorting

            for examination in examinations do
                opened.Clear()
                let pages = budgetedPages model opened text order budget examination

                Expect.equal
                    (pages |> List.collect (fun page -> page.Rows |> List.map _.CaseId))
                    expected
                    $"Following the continuations in order {order}, examining {examination}, finds the database's cases"

                Expect.isTrue
                    (pages |> List.exists (fun page -> page.Rows.IsEmpty && page.Next.IsSome))
                    "A request can end at its budget with no match and a continuation"
    }

/// Rows applied after the bulk build move their cases within every list order: the orders equal a
/// fresh sort of the same rows.
let private appliedRowsKeepTheOrders (database: PostgresFixture.Database) =
    task {
        do! seedPhrase database 12
        let! families, people, _ = projectionRows database
        let keys = ResidentKeys.ofCipher database.Cipher
        let model = ResidentReadModel.build keys 4 families people

        let revised =
            families
            |> Map.toList
            |> List.indexed
            |> List.filter (fun (index, _) -> index % 3 = 0)
            |> List.map (fun (index, (id, family)) ->
                id,
                { family with
                    Index =
                        { family.Index with
                            ChangedAt = family.Index.ChangedAt.AddDays(float (-index - 1))
                            FollowUp =
                                Some(DateOnly(2030, 1, 1).AddDays index |> CalendarDate.ofDate)
                            ReceivedOn = None
                        }
                })

        for _, family in revised do
            model.ApplyFamily family

        let fresh =
            ResidentReadModel.build
                keys
                4
                (Map.ofList revised
                 |> Map.fold (fun all id family -> Map.add id family all) families)
                people

        let ids (model: ResidentReadModel) order =
            model.CaseOrders.Ordered order
            |> Seq.map (fun ordinal -> model.Cases[ordinal].CaseId)
            |> List.ofSeq

        for order, _ in orders do
            Expect.equal (ids model order) (ids fresh order) $"Applied rows keep the order {order}"

        Expect.notEqual
            (ids model CaseListOrder.Recent)
            (ids (ResidentReadModel.build keys 4 families people) CaseListOrder.Recent)
            "The applied rows moved some case"
    }

/// An erasure removes the case's sealed texts and postings in place: after it, no search finds the
/// case, no posting holds it, and the digest equals that of a model built after the erasure.
let private erasureInPlace (database: PostgresFixture.Database) =
    task {
        let! actor = caseWorker database.Fixture

        let fields text =
            Submissions.fields (RegistrationInput.values DomainInputs.registration)
            |> Map.add
                (Submissions.field BusinessField.IncidentDescription)
                (SubmissionValue.Text text)

        let opened = Collections.Generic.Dictionary<string, Guid>()

        for number, reference in [ 7001, "erase-a"; 7002, "erase-b" ] do
            let! reply =
                ApprovedService.executeSubmission
                    actor
                    (request
                        database.Fixture
                        number
                        reference
                        0L
                        "case.open"
                        (fields $"alpine erasable {reference}"))
                    token

            opened[reference] <- CaseId.value (accepted reply |> caseReceipt).CaseId

        let! permission =
            grant
                actor
                (id database.Fixture 7003)
                database.Fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople permission

        let! erased =
            ApprovedService.executeSubmission
                actor
                (request database.Fixture 7004 "erase-a" 1L "case.erase" Map.empty)
                token

        accepted erased |> ignore
        let subject = opened["erase-a"]
        let! families, people, head = projectionRows database
        let keys = ResidentKeys.ofCipher database.Cipher
        let bulk = ResidentReadModel.build keys 4 families people
        let key = CaseId.create subject |> Option.get
        let erasedRow = families[key]

        // The same rows with the subject's text still present; the erasure then applies live.
        let beforeErasure =
            { erasedRow with
                Index =
                    { erasedRow.Index with
                        SearchText = Some "alpine erasable erase-a"
                    }
            }

        let live =
            ResidentReadModel.build keys 4 (Map.add key beforeErasure families) people

        let finds (model: ResidentReadModel) raw =
            followed
                model
                (query raw)
                (fun _ -> true)
                CaseListOrder.Reference
                10
                CaseSearchText.ConfirmationBudget
                CaseSearchText.ExaminationBudget
            |> fst

        Expect.contains (finds live "alp") subject "Before the erasure a search finds the case"
        live.ApplyFamily erasedRow

        for model, name in [ bulk, "built"; live, "erased in place" ] do
            for raw in [ "alp"; "alpine erasable"; "erase-a" ] do
                Expect.isFalse
                    (finds model raw |> List.contains subject)
                    $"{name}: no search for {raw} finds the erased case"

            let ordinal = model.Cases |> Seq.findIndex (fun row -> row.CaseId = subject)
            Expect.isEmpty (model.CaseSearch.Texts(ordinal, subject)) $"{name}: no sealed text"

            Expect.isFalse
                (model.CaseSearch.Postings.Values
                 |> Seq.exists (fun posting -> posting.Contains ordinal))
                $"{name}: no posting holds the erased case"

            Expect.contains (finds model "alp") opened["erase-b"] $"{name}: the other case is found"

        use builtMac = database.Cipher.ReadModelMac()
        use liveMac = database.Cipher.ReadModelMac()

        Expect.equal
            (ReadModelDigest.compute liveMac head live)
            (ReadModelDigest.compute builtMac head bulk)
            "The digest after an erasure in place equals a model built after it"
    }

[<Tests>]
let tests =
    testList
        "resident search"
        [
            testCaseAsync
                "resident search finds the same cases as the database's substring search"
                (run sameCasesAsTheDatabase)
            testCaseAsync
                "a search page unseals no more than its size"
                (run aPageUnsealsOnlyWhatItExamines)
            testCaseAsync
                "visibility applies before a search unseals or pages"
                (run visibilityBeforePaging)
            testCaseAsync
                "a search request confirms within its budget and continues exactly"
                (run aRequestConfirmsWithinItsBudget)
            testCaseAsync
                "rows applied after the build keep every list order"
                (run appliedRowsKeepTheOrders)
            testCaseAsync
                "an erasure removes the case from search and digest in place"
                (run erasureInPlace)
        ]
