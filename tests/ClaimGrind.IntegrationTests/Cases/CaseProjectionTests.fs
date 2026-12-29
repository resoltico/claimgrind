module ClaimGrind.IntegrationTests.CaseProjectionTests

open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application
open ClaimGrind.RecordFormat

let private installation = Guid.Parse "80000000-0000-4000-8000-000000000001"

let private snapshot (reference: string) : CaseSnapshot =
    let reference = CaseFixtures.reference reference

    {
        CaseId = CaseFixtures.caseId (System.Guid.Parse "20000000-0000-4000-8000-000000000001")
        Reference = reference
        Revision = CaseFixtures.revision 1L
        State =
            CaseState.Active(
                {
                    Handling = Handling.Open
                    Registration = CaseFixtures.registration DomainInputs.registration
                    Finance = FinancialPosition.undecided
                }
            )
    }

let private stored (snapshot: CaseSnapshot) : StoredCase =
    {
        CaseId = snapshot.CaseId
        Snapshot = snapshot
        Index = CaseIndex.create DateTimeOffset.UnixEpoch snapshot None None None []
        ReportDates = CaseReportDates.record (CalendarDate.ofDate DateOnly.MinValue) None None
        SnapshotBytes = CaseRecord.encodeSnapshot snapshot
    }

let private history (snapshot: CaseSnapshot) = stored snapshot

let private mismatch =
    Error
        {
            Sequence = None
            Finding = VerificationFinding.CaseProjection
            Attachment = None
        }

let private compare histories rows =
    ProjectionVerification.rows
        VerificationFinding.CaseProjection
        (fun (row: StoredCase) -> row.CaseId)
        histories
        rows

let private collection () =
    let a = stored (snapshot "synthetic-a")

    let b =
        stored
            { snapshot "synthetic-b" with
                CaseId = CaseFixtures.caseId (Guid.Parse "20000000-0000-4000-8000-000000000002")
            }

    let histories =
        Map.ofList [ a.CaseId, history a.Snapshot; b.CaseId, history b.Snapshot ]

    Expect.equal (compare Map.empty []) (Ok()) "Empty coverage"

    for rows in [ [ a; b ]; [ b; a ] ] do
        Expect.equal (compare histories rows) (Ok()) "Exact unordered coverage"

    for rows in [ [ a; a ]; [ a ]; [ a; b; a ]; [ a; stored (snapshot "unknown") ] ] do
        Expect.equal (compare histories rows) mismatch "Exact collection finding"

let private liveState () =
    Expect.isNone
        (CaseId.create Guid.Empty)
        "An empty projected case identity is refused before construction"

    let a = stored (snapshot "synthetic-a")
    let histories = Map.ofList [ a.CaseId, history a.Snapshot ]

    let fields =
        match a.Snapshot.State with
        | (CaseState.Active(fields) | CaseState.Voided(fields)) -> fields
        | _ -> failtest "Live fixture"

    for changed in
        [
            { a with
                Snapshot =
                    { a.Snapshot with
                        Reference = CaseFixtures.reference "another"
                    }
            }
            { a with
                Snapshot =
                    { a.Snapshot with
                        Revision = CaseFixtures.revision 2L
                    }
            }
            { a with
                Snapshot =
                    { a.Snapshot with
                        State = CaseState.Erased
                    }
            }
            { a with
                Snapshot =
                    { a.Snapshot with
                        State = CaseState.Voided(fields)
                    }
            }
            { a with
                Snapshot =
                    { a.Snapshot with
                        State =
                            CaseState.Active(
                                { fields with
                                    Registration =
                                        (ClaimGrind.TestSupport.DomainInputs.registrationStateWith
                                            [
                                                BusinessField.ClaimedAmount,
                                                Admitted.Amount(
                                                    Money.amount (
                                                        CaseFixtures.money "2000.00" "EUR"
                                                    )
                                                )
                                                BusinessField.ClaimedCurrency,
                                                Admitted.Currency(
                                                    Money.currencyValue (
                                                        CaseFixtures.money "2000.00" "EUR"
                                                    )
                                                )
                                            ]
                                            (fields.Registration))
                                }
                            )
                    }
            }
        ] do
        Expect.equal (compare histories [ changed ]) mismatch "Live mismatch"

let private erasedState () =
    Expect.isNone (CaseId.create Guid.Empty) "Erased cases also require admitted identity"
    let live = snapshot "synthetic-erased"

    let erased =
        { live with
            Revision = CaseFixtures.revision 2L
            State = CaseState.Erased
        }

    let row = stored erased

    let accepted = stored erased

    let check (expected: StoredCase) (row: StoredCase) =
        compare (Map.ofList [ row.CaseId, expected ]) [ row ]

    Expect.equal (check accepted row) (Ok()) "Erased identity and revision remain covered"

    for changed in
        [
            { row with
                Snapshot =
                    { erased with
                        Reference = CaseFixtures.reference "another"
                    }
            }
            { row with
                Snapshot =
                    { erased with
                        Revision = CaseFixtures.revision 1L
                    }
            }
            { row with Snapshot = live }
        ] do
        Expect.equal (check accepted changed) mismatch "Erased identity revision and state refuse"


let private projectionFields: CaseFields =
    {
        Handling =
            Handling.Closed
                {
                    Outcome = ClosureOutcome.Settled
                    Note = None
                }
        Registration =
            CaseFixtures.registration (
                ClaimGrind.TestSupport.DomainInputs.registrationWith
                    [
                        BusinessField.PolicyNumber, ("Synthetic claimant")
                        BusinessField.InsurerClaimReference, ("Synthetic insurer")
                        BusinessField.ClaimedAmount, ("1234.56")
                    ]
                    (DomainInputs.registration)
            )
        Finance =
            ClaimGrind.TestSupport.CaseFixtures.finance
                (Some(
                    ClaimGrind.TestSupport.DomainInputs.decisionStateFrom
                        [
                            BusinessField.PaymentDecisionDate,
                            Admitted.Date(CaseFixtures.date "2026-08-04")
                            BusinessField.PayableAmount,
                            Admitted.Amount(Money.amount (CaseFixtures.money "987.65" "USD"))
                            BusinessField.PayableCurrency,
                            Admitted.Currency(
                                Money.currencyValue (CaseFixtures.money "987.65" "USD")
                            )
                        ]
                ))
                [
                    CaseFixtures.paymentEntry
                        (System.Guid.Parse "20000000-0000-7000-8000-000000000003")
                        (DomainInputs.paymentFrom
                            [
                                BusinessField.PaymentDate, "2026-08-05"
                                BusinessField.PaidAmount, "987.65"
                                BusinessField.PaidCurrency, "USD"
                            ])
                ]
    }


let private namedRow (columns: Map<string, obj>) =
    use table = new System.Data.DataTable()

    for name, _ in Map.toList columns do
        table.Columns.Add(name, typeof<obj>) |> ignore

    table.Rows.Add(columns |> Map.toArray |> Array.map snd) |> ignore
    use reader = table.CreateDataReader()
    let read = DatabaseSession.namedRow reader
    Expect.isTrue (reader.Read()) "Independent projection columns contain a row"
    read ()

let private projectionBindings () =
    let snapshot =
        {
            CaseId = CaseFixtures.caseId (System.Guid.Parse "20000000-0000-4000-8000-000000000001")
            Reference = CaseFixtures.reference "CC-55KW-SSJ4-8HMS-G1BH-73"
            Revision = CaseFixtures.revision 4L
            State = CaseState.Voided projectionFields
        }

    let expected = stored snapshot

    let row =
        Map.ofList
            [
                "case_id", box (CaseId.value expected.CaseId)
                "reserved_reference", box "CC-55KW-SSJ4-8HMS-G1BH-73"
                "case_reference", box "CC-55KW-SSJ4-8HMS-G1BH-73"
                "revision", box 4L
                "state", box "VOIDED"
                "snapshot", box expected.SnapshotBytes
                "status", box "CLOSED"
                "progress", box "PAID"
                "changed_at", box "1970-01-01T00:00:00.000000Z AD"
                "search_text",
                box "synthetic claimant\u001fsynthetic insurer\u001fcc-55kw-ssj4-8hms-g1bh-73"
                "work_search_text", box DBNull.Value
                "received_on", box "2026-08-03 AD"
                "responsible_actor", box DBNull.Value
                "follow_up", box DBNull.Value
                "deadline_due", box DBNull.Value
                "claimed_amount", box "1234.56"
                "claimed_currency", box "EUR"
                "payable_amount", box "987.65"
                "payable_currency", box "USD"
                "payment_review", box false
                "outcome", box "SETTLED"
                "registered_on", box "0001-01-01 AD"
                "closed_on", box DBNull.Value
                "last_activity_on", box "0001-01-01 AD"
            ]

    let row = row |> Map.map (fun _ value -> nonNull value)

    Expect.equal
        (Projections.caseRow installation (namedRow row))
        expected
        "Snapshot bytes round-trip with their independent metadata"

    for name, value in
        [
            "case_reference", box "different"
            "revision", box 5L
            "state", box "ACTIVE"
            "case_id", box (Guid.NewGuid())
            "snapshot", box [| 0uy |]
            "status", box "UNKNOWN"
            "progress", box "UNKNOWN"
            "payment_review", box "TRUE"
            "outcome", box "UNKNOWN"
            "changed_at", box "invalid"
            "search_text", box 44
            "work_search_text", box 44
            "responsible_actor", box Guid.Empty
            "follow_up", box "invalid"
            "deadline_due", box "invalid"
        ] do
        Expect.throwsT<RecordCorruptException>
            (fun () ->
                Projections.caseRow installation (namedRow (Map.add name (nonNull value) row))
                |> ignore)
            "Every identity and snapshot mismatch is an integrity fault"

    let histories = Map.ofList [ expected.CaseId, history snapshot ]

    let noncanonical = Array.append [| byte ' ' |] expected.SnapshotBytes

    Expect.isOk
        (CaseRecord.decodeSnapshot snapshot.Reference noncanonical)
        "Whitespace retains snapshot meaning"

    Expect.equal
        (compare
            histories
            [
                { expected with
                    SnapshotBytes = noncanonical
                }
            ])
        mismatch
        "Verification compares stored bytes, not only decoded values"

let private storedRead (database: PostgresFixture.Database) =
    let id =
        CaseFixtures.caseId (ClaimGrind.TestSupport.StoreFixtures.id database.Fixture 10)

    database.Fixture.Store.Read
        {
            Work = (fun tx -> FamilyReads.findCase tx id)
            Requester = ignore
            CancellationToken = VerificationSupport.token
        }

let private corruptReads database =
    task {
        let! _ = VerificationSupport.populated database
        let! original = storedRead database
        let record = original |> Result.defaultWith (string >> failtest) |> Option.get

        let wrongIdentity =
            { record.Snapshot with
                CaseId = CaseFixtures.caseId (Guid.Parse "10000000-0000-4000-8000-000000000099")
            }

        let wrongState =
            { record.Snapshot with
                State = CaseState.Voided(CaseState.fields record.Snapshot.State |> Option.get)
            }

        for bytes in
            [
                [| 0uy |]
                CaseRecord.encodeSnapshot wrongIdentity
                CaseRecord.encodeSnapshot
                    { record.Snapshot with
                        Revision = CaseFixtures.revision 2L
                    }
                CaseRecord.encodeSnapshot wrongState
            ] do
            do!
                VerificationSupport.sql
                    database
                    "UPDATE claimgrind.cases SET snapshot=$1"
                    [| box bytes |]

            let! read = storedRead database

            Expect.equal
                read
                (Error StoreFailure.Integrity)
                "Real store read rejects corrupt bytes or metadata disagreement"

            do! VerificationSupport.finding VerificationFinding.CaseProjection database

        let noncanonical = Array.append [| byte ' ' |] record.SnapshotBytes

        do!
            VerificationSupport.sql
                database
                "UPDATE claimgrind.cases SET snapshot=$1"
                [| box noncanonical |]

        let! decoded = storedRead database

        Expect.equal
            (decoded |> Result.map (Option.map _.Snapshot))
            (Ok(Some record.Snapshot))
            "The read can decode an equivalent representation"

        do! VerificationSupport.finding VerificationFinding.CaseProjection database
    }

let private roundTrips database =
    task {
        let! actor = VerificationSupport.populated database

        let! grant =
            ClaimGrind.TestSupport.StoreFixtures.grant
                actor
                (ClaimGrind.TestSupport.StoreFixtures.id database.Fixture 920000)
                database.Fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        ClaimGrind.TestSupport.StoreFixtures.acceptedPeople grant

        let check expectedState revision =
            task {
                let! result = storedRead database
                let record = result |> Result.defaultWith (string >> failtest) |> Option.get

                Expect.equal
                    (CaseState.token record.Snapshot.State)
                    expectedState
                    "Round-trip lifecycle"

                Expect.equal
                    (Revision.value record.Snapshot.Revision)
                    revision
                    "Round-trip revision"

                Expect.equal
                    record.SnapshotBytes
                    (CaseRecord.encodeSnapshot record.Snapshot)
                    "Projection retains the exact committed snapshot bytes"

                let! _ = VerificationSupport.verified database
                return ()
            }

        do! check "ACTIVE" 1L

        for number, revision, taskName, values, state in
            [
                11,
                1L,
                "case.amendRegistration",
                Submissions.updates (
                    RegistrationUpdateInput.values (
                        DomainInputs.registrationUpdate (
                            DomainInputs.registrationWith
                                [ BusinessField.PolicyNumber, "Changed synthetic" ]
                                DomainInputs.registration
                        )
                    )
                ),
                "ACTIVE"
                12,
                2L,
                "case.void",
                Map.ofList
                    [
                        Submissions.input InputTarget.Reason,
                        SubmissionValue.Text "Synthetic correction"
                    ],
                "VOIDED"
                13, 3L, "case.erase", Map.empty, "ERASED"
            ] do
            let! result =
                ApprovedService.executeSubmission
                    actor
                    (StoreFixtures.request
                        database.Fixture
                        number
                        "synthetic-a"
                        revision
                        taskName
                        values)
                    VerificationSupport.token

            StoreFixtures.accepted result |> ignore

            do! check state (revision + 1L)
    }

[<Tests>]
let tests =
    testList
        "case projection collection"
        [
            testCase
                "decodes snapshots and checks every projection identity column"
                projectionBindings
            testCaseAsync
                "real reads reject corrupted and mismatched snapshots while verification compares exact bytes"
                (VerificationSupport.run corruptReads)
            testCaseAsync
                "insert update void and erase round-trip exact snapshot bytes"
                (VerificationSupport.run roundTrips)
            testCase "requires complete unique case membership" collection
            testCase "preserves live identity revision state and snapshot checks" liveState
            testCase "preserves erased identity revision and state checks" erasedState
        ]
