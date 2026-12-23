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

        let! reply = Service.executeSubmission actor submission token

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

let private model (database: PostgresFixture.Database) keys =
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
            | Ok families, Ok people -> ResidentReadModel.build keys families people
            | other -> failtestf "Projection rows diverged: %A" other
    }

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

            let actual =
                model.SearchCases(text, fun _ -> true)
                |> Seq.map _.CaseId
                |> List.ofSeq
                |> List.sort

            Expect.equal actual expected $"The same cases for the query {raw}"
            matched <- matched + if expected.IsEmpty then 0 else 1

        Expect.isGreaterThan matched (queries.Length - 4) "Most queries match some case"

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
            model.SearchCases(query phrase, fun _ -> true)
            |> Seq.truncate (pageSize + 1)
            |> List.ofSeq

        Expect.equal page.Length (pageSize + 1) "A page and the row that shows there is more"

        Expect.isLessThanOrEqual
            opened.Count
            (pageSize + 1)
            "A page unseals no more than its size and one"

        opened.Clear()
        let all = model.SearchCases(query phrase, fun _ -> true) |> Seq.length
        Expect.equal all cases "Every case matches"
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

        for parity in [ 0; 1 ] do
            let sees = audience parity
            opened.Clear()

            let page =
                model.SearchCases(query phrase, fun row -> sees.Contains row.CaseId)
                |> Seq.truncate (pageSize + 1)
                |> Seq.map _.CaseId
                |> List.ofSeq

            Expect.equal page.Length (pageSize + 1) $"Audience {parity} fills its page"
            Expect.all page sees.Contains $"Audience {parity} sees only its own cases"

            Expect.all
                (List.ofSeq opened)
                sees.Contains
                $"Audience {parity} unseals only cases it sees"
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
                "a search page unseals no more than its size and one"
                (run aPageUnsealsOnlyWhatItExamines)
            testCaseAsync
                "visibility applies before a search unseals or pages"
                (run visibilityBeforePaging)
        ]
