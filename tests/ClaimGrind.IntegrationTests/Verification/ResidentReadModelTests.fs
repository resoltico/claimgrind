/// The resident read model is derived from the verified fold's projection rows. It must hold what
/// the database projection holds, digest the same at every degree and page depth, and digest
/// differently when any section's public or private content differs.
module ClaimGrind.IntegrationTests.ResidentReadModelTests

open System
open System.Globalization
open System.Security.Cryptography
open System.Threading
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Execution
open ClaimGrind.Application.ReadModel
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private token = CancellationToken.None

/// Enough cases, with their decisions, payments, reminders and assignments, that the ledger spans
/// more than two batches.
let private cases = 120

let private seed (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! actor = caseWorker fixture
        let responsible = ActorId.format (CaseFixtures.actorId (id fixture 1))

        let execute number taskName binding inputs =
            task {
                let submission = Submissions.create taskName (id fixture number) binding inputs
                let! reply = ApprovedService.executeSubmission actor submission token

                match reply.Outcome with
                | ExecuteResult.Accepted _ -> ()
                | other -> failtestf "Expected accepted %s/%d, received %A" taskName number other
            }

        for index in 1..cases do
            let number = 1000 * index
            let target = CaseSelector.Id(CaseId.create (id fixture number) |> Option.get)

            do!
                execute
                    number
                    "case.open"
                    (Binding.CaseNew Revision.zero)
                    (Submissions.fields (RegistrationInput.values DomainInputs.registration)
                     |> Map.add
                         (Submissions.field BusinessField.PolicyNumber)
                         (SubmissionValue.Text(sprintf "RRM-%05d" index)))

            if index % 2 = 0 then
                do!
                    execute
                        (number + 1)
                        "case.decide"
                        (Binding.Case(target, Revision.first))
                        (Submissions.fields (DecisionInput.values DomainInputs.decision))

            if index % 4 = 0 then
                do!
                    execute
                        (number + 2)
                        "case.recordPayment"
                        (Binding.PaymentNew target)
                        (Submissions.fields
                            [
                                BusinessField.PaymentDate, "2026-08-20"
                                BusinessField.PaidAmount, string index
                                BusinessField.PaidCurrency, "EUR"
                            ])

            if index % 3 = 0 then
                do!
                    execute
                        (number + 3)
                        "reminder.create"
                        (Binding.ReminderNew target)
                        (Map.ofList
                            [
                                Submissions.input InputTarget.ReminderAction,
                                SubmissionValue.Text "Synthetic follow-up"
                                Submissions.input InputTarget.ReminderDueDate,
                                SubmissionValue.Text(sprintf "2027-01-%02d" (1 + index % 28))
                            ])

            if index % 5 = 0 then
                do!
                    execute
                        (number + 4)
                        "work.update"
                        (Binding.Work(target, Revision.zero))
                        (Submissions.work
                            {
                                Responsible = WorkValue.Set responsible
                                Summary = WorkValue.Keep
                            })
    }

let private history (database: PostgresFixture.Database) degree pages =
    task {
        use budget = new PageBudget(Verification.pageBytes)

        let! scan =
            DatabaseSession.read database.AuditorSource token (fun connection ->
                Verification.historyWithin
                    degree
                    pages
                    budget
                    connection
                    database.Installation
                    database.Cipher
                    None
                    token)

        return scan |> Result.defaultWith (failtestf "History diverged: %A")
    }

let private rows (state: Replay.Scan) =
    match Replay.familyRows state, Replay.peopleRows state with
    | Ok families, Ok people -> families, people
    | other -> failtestf "Projection rows diverged: %A" other

let private digestWith
    (database: PostgresFixture.Database)
    (mac: IncrementalHash)
    (state: Replay.Scan)
    families
    people
    =
    ReadModelDigest.compute
        mac
        state.Head
        (ResidentReadModel.build (ResidentKeys.ofCipher database.Cipher) 4 families people)

let private digest (database: PostgresFixture.Database) (state: Replay.Scan) families people =
    use mac = database.Cipher.ReadModelMac()
    digestWith database mac state families people

/// Takes the concealed value by copy, so no member is called on a field of a struct row.
let private unseal (value: Concealed<'value>) = value.Reveal()

let private reveal (value: Concealed<'value voption>) = unseal value |> ValueOption.toOption

let private everyDegreeDigestsAlike (database: PostgresFixture.Database) =
    task {
        do! seed database
        let! serial = history database 1 1
        let families, people = rows serial

        let model =
            ResidentReadModel.build (ResidentKeys.ofCipher database.Cipher) 4 families people

        let expected = digest database serial families people

        Expect.isGreaterThan
            (Sequence.value serial.Head.Sequence)
            (2L * 128L)
            "The ledger spans more than two batches"

        Expect.equal model.Cases.Count cases "Every case"
        Expect.equal model.Reminders.Count (cases / 3) "Every reminder"

        let present select =
            model.Cases |> Seq.filter (select >> Option.isSome) |> Seq.length

        Expect.equal (present (_.Responsible >> reveal)) (cases / 5) "Assigned cases"
        Expect.equal (present (_.Payable >> reveal)) (cases / 2) "Decided cases"

        Expect.equal
            (model.Cases
             |> Seq.filter (fun row -> not (unseal row.Totals).IsEmpty)
             |> Seq.length)
            (cases / 4)
            "Cases with payments"

        for degree, pages in [ 1, Verification.lookahead; 8, 1; 8, Verification.lookahead ] do
            let! concurrent = history database degree pages
            let families, people = rows concurrent

            Expect.equal
                (digest database concurrent families people)
                expected
                $"The same digest at degree {degree} with {pages} pages ahead"

        for buildDegree in [ 1; 8 ] do
            use mac = database.Cipher.ReadModelMac()

            Expect.equal
                (ReadModelDigest.compute
                    mac
                    serial.Head
                    (ResidentReadModel.build
                        (ResidentKeys.ofCipher database.Cipher)
                        buildDegree
                        families
                        people))
                expected
                $"The same digest when the search texts are indexed on {buildDegree} threads"

        let reversed = ResidentReadModel(ResidentKeys.ofCipher database.Cipher)

        for family in families.Values |> Seq.rev do
            reversed.ApplyFamily family

        for person in people.Values |> Seq.rev do
            reversed.ApplyPerson person

        use mac = database.Cipher.ReadModelMac()

        Expect.equal
            (ReadModelDigest.compute mac serial.Head reversed)
            expected
            "Apply order does not enter the digest"
    }

let private text (value: string option) = value |> Option.defaultValue "-"

let private date (value: DateOnly voption) =
    value
    |> ValueOption.map (fun value -> value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
    |> ValueOption.defaultValue "-"

let private amount (value: string) =
    // Dividing by a one with many trailing zeros drops the trailing zeros of the scale.
    (Decimal.Parse(value, CultureInfo.InvariantCulture)
     / 1.0000000000000000000000000000m)
        .ToString(CultureInfo.InvariantCulture)

let private normalized (value: decimal) =
    amount (value.ToString(CultureInfo.InvariantCulture))

/// The model must hold, column for column, what the database projection derived from the same
/// history holds; the comparison reads the database independently.
let private matchesProjection (database: PostgresFixture.Database) =
    task {
        do! seed database
        let! serial = history database 1 1
        let families, people = rows serial

        let model =
            ResidentReadModel.build (ResidentKeys.ofCipher database.Cipher) 4 families people

        let query sql =
            DatabaseSession.read database.RuntimeSource token (fun connection ->
                DatabaseSession.rows connection sql [||] token)

        let field index row =
            DatabaseSession.optional<string> index row |> text

        let! stored =
            query
                """SELECT case_id::text,case_reference,revision::text,state,status,outcome,
                          registered_on::text,closed_on::text,last_activity_on::text,
                          responsible_actor::text,follow_up::text,deadline_due::text,progress,
                          received_on::text,claimed_amount::text,claimed_currency,
                          payable_amount::text,payable_currency,payment_review::text,
                          (EXTRACT(EPOCH FROM changed_at)*1000000)::bigint::text
                   FROM claimgrind.cases"""

        let storedCases =
            stored
            |> List.map (fun row ->
                [
                    for index in 0..18 do
                        let value = field index row

                        if (index = 14 || index = 16) && value <> "-" then
                            amount value
                        else
                            value
                ],
                Int64.Parse(field 19 row, CultureInfo.InvariantCulture))
            |> List.sortBy fst

        let modelCases =
            model.Cases
            |> Seq.map (fun row ->
                let money (value: Concealed<MoneyColumn voption>) =
                    match value.Reveal() with
                    | ValueSome money -> normalized money.Amount, money.Currency
                    | ValueNone -> "-", "-"

                let claimed, claimedCurrency = money row.Claimed
                let payable, payableCurrency = money row.Payable

                [
                    row.CaseId.ToString "D"
                    row.Reference
                    string row.Revision
                    row.Lifecycle
                    row.Status |> ValueOption.toOption |> text
                    row.Outcome |> ValueOption.toOption |> text
                    date (ValueSome row.Registered)
                    date row.Closed
                    date (ValueSome row.LastActivity)
                    reveal row.Responsible |> Option.map (fun id -> id.ToString "D") |> text
                    date (unseal row.FollowUp)
                    date (unseal row.DeadlineDue)
                    reveal row.Progress |> text
                    date (unseal row.ReceivedOn)
                    claimed
                    claimedCurrency
                    payable
                    payableCurrency
                    reveal row.PaymentReview
                    |> Option.map (fun value -> if value then "true" else "false")
                    |> text
                ],
                row.ChangedAt.ToUnixTimeMilliseconds() * 1000L
                + (row.ChangedAt.UtcTicks % TimeSpan.TicksPerMillisecond) / 10L)
            |> List.ofSeq
            |> List.sortBy fst

        Expect.equal (List.map fst modelCases) (List.map fst storedCases) "The same case columns"

        for (key, modelTime), (_, storedTime) in List.zip modelCases storedCases do
            Expect.isLessThanOrEqual
                (abs (modelTime - storedTime))
                1L
                $"The same change time for {key.Head}"

        let! totals =
            query
                "SELECT case_id::text,currency,paid::text,returned::text FROM claimgrind.case_payment_totals"

        Expect.equal
            (model.Cases
             |> Seq.collect (fun row ->
                 (unseal row.Totals)
                 |> Map.toSeq
                 |> Seq.map (fun (currency, total) ->
                     row.CaseId.ToString "D",
                     Currency.format currency,
                     amount (DecimalTotal.format total.Paid),
                     amount (DecimalTotal.format total.Returned)))
             |> Seq.sort
             |> List.ofSeq)
            (totals
             |> List.map (fun row ->
                 field 0 row, field 1 row, amount (field 2 row), amount (field 3 row))
             |> List.sort)
            "The same payment totals"

        let! reminders =
            query
                "SELECT reminder_id::text,case_id::text,revision::text,state,due::text,kind,done_on::text FROM claimgrind.reminders"

        Expect.equal
            (model.Reminders
             |> Seq.map (fun row ->
                 [
                     row.ReminderId.ToString "D"
                     row.CaseId.ToString "D"
                     string row.Revision
                     row.State |> ValueOption.toOption |> text
                     date (unseal row.Due)
                     reveal row.Kind |> text
                     date (unseal row.DoneOn)
                 ])
             |> Seq.sort
             |> List.ofSeq)
            (reminders
             |> List.map (fun row -> [ for index in 0..6 -> field index row ])
             |> List.sort)
            "The same reminder columns"

        let! actors =
            query
                "SELECT actor_id::text,revision::text,principal_kind,enabled::text FROM claimgrind.actors"

        Expect.equal
            (model.Actors
             |> Seq.map (fun row ->
                 [
                     row.ActorId.ToString "D"
                     string row.Revision
                     row.PrincipalKind
                     if row.Enabled then "true" else "false"
                 ])
             |> Seq.sort
             |> List.ofSeq)
            (actors
             |> List.map (fun row -> [ for index in 0..3 -> field index row ])
             |> List.sort)
            "The same actor columns"

        let! grants = query "SELECT actor_id::text,role,case_id::text FROM claimgrind.grants"

        Expect.equal
            (model.Actors
             |> Seq.collect (fun row ->
                 row.Grants
                 |> Seq.map (fun grant ->
                     [
                         row.ActorId.ToString "D"
                         grant.Role
                         grant.Case
                         |> ValueOption.map (fun id -> id.ToString "D")
                         |> ValueOption.defaultValue "-"
                     ]))
             |> Seq.sort
             |> List.ofSeq)
            (grants
             |> List.map (fun row -> [ for index in 0..2 -> field index row ])
             |> List.sort)
            "The same grants"
    }

/// Each section's public and private content reaches the digest; the private stream is keyed.
let private perturbationsChangeTheDigest (database: PostgresFixture.Database) =
    task {
        do! seed database
        let! serial = history database 1 1
        let families, people = rows serial
        let expected = digest database serial families people

        let changed description (families: Map<CaseId, FamilyProjectionDelta>) people =
            Expect.notEqual (digest database serial families people) expected description

        let reviseFamily select revise =
            let id, family = families |> Map.toSeq |> Seq.find (snd >> select)
            Map.add id (revise family) families

        changed
            "A case's public change time"
            (reviseFamily (fun _ -> true) (fun family ->
                { family with
                    Index =
                        { family.Index with
                            ChangedAt = family.Index.ChangedAt.AddTicks 10L
                        }
                }))
            people

        changed
            "A case's private claimed amount"
            (reviseFamily (fun family -> family.Index.Claimed.IsSome) (fun family ->
                { family with
                    Index =
                        { family.Index with
                            Claimed = Some(DomainInputs.money "1.01" "EUR")
                        }
                }))
            people

        let reviseReminder revise =
            reviseFamily (fun family -> not family.Reminders.IsEmpty) (fun family ->
                { family with
                    Reminders = family.Reminders |> List.map revise
                })

        changed
            "A reminder's public revision"
            (reviseReminder (fun reminder ->
                { reminder with
                    Revision = Revision.create 7L |> Option.get
                }))
            people

        changed
            "A reminder's private due date"
            (reviseReminder (fun reminder ->
                match reminder.Value with
                | ReminderValue.Available(plan, handling) ->
                    { reminder with
                        Value =
                            ReminderValue.Available(
                                { plan with
                                    Due = DomainInputs.date "2031-02-03"
                                },
                                handling
                            )
                    }
                | ReminderValue.Unavailable _ -> failtest "A seeded reminder is available"))
            people

        let id, person = people |> Map.toSeq |> Seq.head

        changed
            "An actor's public enablement"
            families
            (Map.add
                id
                { person with
                    Actor =
                        { person.Actor with
                            Enabled = not person.Actor.Enabled
                        }
                }
                people)

        let withText text =
            reviseFamily (fun _ -> true) (fun family ->
                { family with
                    Index =
                        { family.Index with
                            SearchText = Some text
                        }
                })

        Expect.notEqual
            (digest database serial (withText "aaa") people)
            (digest database serial (withText "aaaa") people)
            "A case's search text, with the same pieces"

        let model =
            ResidentReadModel.build (ResidentKeys.ofCipher database.Cipher) 4 families people

        let current () =
            use mac = database.Cipher.ReadModelMac()
            ReadModelDigest.compute mac serial.Head model

        let intact = current ()
        Expect.equal intact expected "The same model digests alike"

        (let posting =
            model.CaseSearch.Postings.Values |> Seq.find (fun posting -> posting.Count > 1) in

         posting.Remove(Seq.head posting))
        |> ignore

        Expect.notEqual (current ()) intact "A posting that disagrees with the texts"

        use other =
            IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Array.zeroCreate<byte> 32)

        Expect.notEqual
            (digestWith database other serial families people)
            expected
            "Another key gives another digest"
    }

[<Tests>]
let tests =
    testList
        "resident read model"
        [
            testCaseAsync
                "the read model digests alike at every degree, page depth and apply order"
                (run everyDegreeDigestsAlike)
            testCaseAsync
                "the read model holds what the database projection holds"
                (run matchesProjection)
            testCaseAsync
                "a change to any section's public or private content changes the digest"
                (run perturbationsChangeTheDigest)
        ]
