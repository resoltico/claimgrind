module ClaimGrind.IntegrationTests.PaymentPositionTests

open System
open System.Threading
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport
open ClaimGrind.Application
open Expecto

let check expected actual message =
    if expected <> actual then
        failwith message

let value =
    function
    | Ok value -> value
    | Error _ -> failwith "Authored value was refused."

let private actualPayments () =
    let database = PostgresFixture.create().GetAwaiter().GetResult()
    let fixture = database.Fixture
    let token = CancellationToken.None
    let awaitResult (pending: System.Threading.Tasks.Task<'a>) = pending.GetAwaiter().GetResult()

    let sql statement =
        use connection = database.OwnerSource.OpenConnection()
        DatabaseSession.execute connection statement [||] token |> awaitResult |> ignore

    let verified () =
        match
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token
            |> awaitResult
        with
        | VerificationResult.Verified(position, _) -> position
        | VerificationResult.Diverged finding -> failwithf "Expected verified history: %A" finding

    try
        let actor =
            ClaimGrind.TestSupport.StoreFixtures.caseWorker fixture
            |> fun pending -> pending.GetAwaiter().GetResult()

        let mutable revision = 0L
        let mutable parent = None
        let mutable first = None

        let execute identity expected taskName values =
            let input =
                StoreFixtures.requestAs fixture identity "FIN-SERVICE-51" expected taskName values

            let reply =
                ApprovedService.executeSubmission actor input CancellationToken.None
                |> fun pending -> pending.GetAwaiter().GetResult()

            input, reply

        let accepted identity taskName values =
            let input, reply = execute identity revision taskName values

            match reply.Outcome with
            | ExecuteResult.Accepted receipt ->
                match receipt.Subject with
                | ReceiptSubject.Case body ->
                    revision <- Revision.value body.Revision
                    parent <- Some body.CaseId
                    input, body
                | _ -> failwith "Expected case receipt."
            | _ -> failwithf "Expected accepted case operation, received %A" reply.Outcome

        let _, _ =
            accepted
                ((Guid.CreateVersion7()))
                "case.open"
                (ClaimGrind.TestSupport.Submissions.fields (
                    RegistrationInput.values (DomainInputs.registration)
                ))

        let _, _ =
            accepted
                ((Guid.CreateVersion7()))
                "case.decide"
                (ClaimGrind.TestSupport.Submissions.fields (
                    DecisionInput.values (
                        (DomainInputs.decisionWith
                            [
                                BusinessField.PayableAmount, "100"
                                BusinessField.PaymentDecisionDate, "2026-08-04"
                            ]
                            DomainInputs.decision)
                    )
                ))

        for index in 1..51 do
            let input, body =
                accepted
                    ((Guid.CreateVersion7()))
                    "case.recordPayment"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        PaymentInput.values (
                            (DomainInputs.paymentWith
                                [
                                    BusinessField.PaidAmount, "1"
                                    BusinessField.PaymentDate, "2026-08-05"
                                ]
                                DomainInputs.payment)
                        )
                    ))

            match body.Snapshot with
            | SnapshotDisclosure.Disclosed {
                                               Payments = [ PaymentDifference.Recorded entry ]
                                           } when index = 1 -> first <- Some(input, entry)
            | _ -> ()

        let read () =
            match
                Service.get
                    actor
                    {
                        Target = CaseSelector.Id(parent |> Option.get)
                    }
                    CancellationToken.None
                |> fun pending -> pending.GetAwaiter().GetResult()
            with
            | Outcome.Succeeded value -> value
            | other -> failwithf "Expected current case: %A" other

        let otherOperation = Guid.CreateVersion7()

        let other =
            ApprovedService.executeSubmission
                actor
                ((ClaimGrind.TestSupport.Submissions.createRaw
                    "case.open"
                    (otherOperation)
                    (ClaimGrind.Application.Contracts.OperationBinding.CaseNew(0L))
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (DomainInputs.registration)
                    ))))
                CancellationToken.None
            |> fun pending -> pending.GetAwaiter().GetResult()

        let otherId =
            match other.Outcome with
            | ExecuteResult.Accepted { Subject = ReceiptSubject.Case value } -> value.CaseId
            | _ -> failwith "Second authorized case required."

        let mutable cursor = None
        let mutable pages = 0
        let mutable entries = []
        let mutable running = true

        while running do
            let page =
                Service.payments
                    actor
                    {
                        CasePaymentsRequest.Target = CaseSelector.Id(parent |> Option.get)
                        AfterCursor = cursor
                        Limit = 20
                    }
                    CancellationToken.None
                |> fun pending -> pending.GetAwaiter().GetResult()

            match page with
            | Outcome.Succeeded page ->
                pages <- pages + 1
                check (if pages < 3 then 20 else 11) page.Items.Length "Bounded page size mismatch."

                if pages = 1 then
                    check true page.NextCursor.IsSome "Expected continuation after first twenty."

                    let foreign =
                        Service.payments
                            actor
                            {
                                CasePaymentsRequest.Target = CaseSelector.Id otherId
                                AfterCursor = page.NextCursor
                                Limit = 20
                            }
                            CancellationToken.None
                        |> fun pending -> pending.GetAwaiter().GetResult()

                    match foreign with
                    | Outcome.Rejected Refusal.InvalidCursor -> ()
                    | _ -> failwith "Cursor crossed its case binding."

                    let unknown =
                        PrincipalKey.human "https://issuer.example/" "unregistered-payment-reader"
                        |> value

                    let denied = ClaimGrind.TestSupport.StoreFixtures.core fixture unknown

                    let hidden =
                        Service.payments
                            denied
                            {
                                CasePaymentsRequest.Target = CaseSelector.Id(parent |> Option.get)
                                AfterCursor = Some "invalid-cursor"
                                Limit = 20
                            }
                            CancellationToken.None
                        |> fun pending -> pending.GetAwaiter().GetResult()

                    match hidden with
                    | Outcome.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable) -> ()
                    | _ -> failwith "Cursor validation disclosed a protected case."

                entries <- entries @ page.Items
                cursor <- page.NextCursor
                running <- cursor.IsSome
            | _ -> failwith "Expected authorized bounded payment page."

        check 3 pages "Expected three bounded pages for fifty-one active entries."
        check 51 entries.Length "Paging omitted an active entry."

        check
            51
            (entries
             |> List.map (fun item -> PaymentEntry.id item.Entry)
             |> Set.ofList
             |> Set.count)
            "Paging repeated an entry."

        check
            true
            (entries
             |> List.pairwise
             |> List.forall (fun (left, right) -> left.Position > right.Position))
            "Stable effect ordering was not retained."

        check
            true
            (entries
             |> List.forall (fun item ->
                 item.Actions =
                     [
                         TaskId.ofLiteral "case.removePayment"
                         TaskId.ofLiteral "case.correctPayment"
                     ]))
            "Each selected payment independently supplies both exact owned action identities."

        // The caller keeps ReadCase through its separate handler role, while both payment
        // capabilities are freshly checked after revocation rather than inferred from old controls.
        let paymentRole active =
            StoreFixtures.grant
                actor
                (Guid.CreateVersion7())
                fixture.Owner
                {
                    Role = Role.PaymentRecorder
                    Scope = GrantTarget.Installation
                }
                active
            |> awaitResult
            |> StoreFixtures.acceptedPeople

        paymentRole false

        match
            Service.payments
                actor
                {
                    CasePaymentsRequest.Target = CaseSelector.Id(parent |> Option.get)
                    AfterCursor = None
                    Limit = 1
                }
                token
            |> awaitResult
        with
        | Outcome.Succeeded page ->
            check 1 page.Items.Length "Read-only payment visibility remains available."

            check
                []
                page.Items.Head.Actions
                "Fresh authority supplies neither payment task after payment rights are revoked."
        | other -> failwithf "Expected read-only payment page: %A" other

        paymentRole true

        let current = read ()
        let financial = CaseState.fields current.Snapshot.State |> Option.get |> _.Finance
        check 51L financial.PaymentCount "Fifty-one payments were not retained."
        check "51" (CaseFixtures.netPaid "EUR" financial) "Paid total mismatch."

        check 3 current.LatestPayments.Length "Case latest slice is not bounded to three."

        let original, entry = first |> Option.get

        accepted
            ((Guid.CreateVersion7()))
            "case.removePayment"
            (Map.ofList
                [
                    TaskInputId.Target InputTarget.PaymentId,
                    ClaimGrind.Application.Contracts.SubmissionValue.Text(
                        ((OperationId.value (PaymentEntry.id entry))).ToString("D")
                    )
                ])
        |> ignore

        let replay =
            ApprovedService.executeSubmission actor original CancellationToken.None
            |> fun pending -> pending.GetAwaiter().GetResult()

        match replay.Outcome with
        | ExecuteResult.AlreadyAccepted _ -> ()
        | _ -> failwith "Removed payment identity was not recognized as accepted."

        let after =
            read () |> _.Snapshot.State |> CaseState.fields |> Option.get |> _.Finance

        check 50L after.PaymentCount "Replay recreated a removed payment."
        check "50" (CaseFixtures.netPaid "EUR" after) "Removal aggregate mismatch."

        let checkpoint = verified ()

        MaintenanceChanges.change
            database.AdminSource
            database.MasterKey
            (MaintenanceChange.Acquire(0L, System.Guid.Parse "10000000-0000-4000-8000-000000000099"))
            token
        |> awaitResult
        |> ignore

        let rows () =
            use connection = database.OwnerSource.OpenConnection()

            DatabaseSession.rows
                connection
                "SELECT row_to_json(t)::text FROM claimgrind.case_payments t ORDER BY payment_id"
                [||]
                token
            |> awaitResult

        let originalRows = rows ()

        for damage in
            [
                "UPDATE claimgrind.case_payments SET paid_amount=paid_amount+1"
                "UPDATE claimgrind.case_payments SET payment_date=payment_date+1"
                "UPDATE claimgrind.case_payments SET removed=NOT removed"
                "UPDATE claimgrind.case_payments SET accepting_sequence=1,effect_index=0 WHERE payment_id=(SELECT payment_id FROM claimgrind.case_payments ORDER BY payment_id LIMIT 1)"
                "UPDATE claimgrind.case_payments p SET case_id=(SELECT c.case_id FROM claimgrind.cases c WHERE c.case_id<>p.case_id)"
                "DELETE FROM claimgrind.case_payments"
            ] do
            sql damage

            let recovered =
                ApprovedService.executeSubmission actor original token |> awaitResult

            match recovered.Outcome with
            | ExecuteResult.AlreadyAccepted _ -> ()
            | _ -> failwith "Current payment corruption or maintenance blocked exact replay."

            match
                Verification.verify
                    database.AdminSource
                    database.MasterKey
                    None
                    None
                    System.DateTimeOffset.UtcNow
                    token
                |> awaitResult
            with
            | VerificationResult.Diverged finding ->
                check
                    VerificationFinding.CasePaymentsProjection
                    finding.Finding
                    "Wrong payment corruption finding."
            | _ -> failwith "Payment projection damage was not detected."

            ProjectionRebuild.rebuild
                database.AdminSource
                database.MasterKey
                (InstallationCheckpoint.create fixture.InstallationId checkpoint None
                 |> Option.get)
                (ClaimGrind.Application.Contracts.MaintenanceHandle.create
                    1L
                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                 |> Option.get)
                token
            |> awaitResult
            |> value
            |> ignore

            check
                originalRows
                (rows ())
                "Rebuild changed original accepting positions or private payment facts."

            check checkpoint (verified ()) "Projection repair changed the ledger checkpoint."

        MaintenanceChanges.change
            database.AdminSource
            database.MasterKey
            (MaintenanceChange.Resume(
                MaintenanceHandle.create
                    1L
                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                |> Option.get
            ))
            token
        |> awaitResult
        |> ignore

        StoreFixtures.grant
            actor
            (Guid.CreateVersion7())
            fixture.Owner
            {
                Role = Role.DataSteward
                Scope = GrantTarget.Installation
            }
            true
        |> awaitResult
        |> fun reply ->
            match reply.Outcome with
            | ExecuteResult.Accepted _ -> ()
            | _ -> failwith "Data steward grant refused."

        accepted ((Guid.CreateVersion7())) "case.erase" (Map.empty) |> ignore
        let erasedCheckpoint = verified ()
        let erasedRows = rows ()
        use connection = database.OwnerSource.OpenConnection()

        let privateRows =
            DatabaseSession.rows
                connection
                "SELECT count(*) FROM claimgrind.case_payments WHERE payment_date IS NOT NULL OR paid_amount IS NOT NULL"
                [||]
                token
            |> awaitResult

        check
            0L
            (DatabaseSession.value<int64> 0 privateRows.Head)
            "Erasure retained private payment facts."

        check 51 erasedRows.Length "Erasure discarded accepted payment identities."

        let removedMarkers =
            DatabaseSession.rows
                connection
                "SELECT count(*) FROM claimgrind.case_payments WHERE removed"
                [||]
                token
            |> awaitResult

        check
            1L
            (DatabaseSession.value<int64> 0 removedMarkers.Head)
            "Erasure retains the exact accepted removal marker."


        MaintenanceChanges.change
            database.AdminSource
            database.MasterKey
            (MaintenanceChange.Acquire(2L, System.Guid.Parse "10000000-0000-4000-8000-000000000099"))
            token
        |> awaitResult
        |> ignore

        sql "DELETE FROM claimgrind.case_payments"

        ProjectionRebuild.rebuild
            database.AdminSource
            database.MasterKey
            (InstallationCheckpoint.create fixture.InstallationId erasedCheckpoint None
             |> Option.get)
            (ClaimGrind.Application.Contracts.MaintenanceHandle.create
                3L
                (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
             |> Option.get)
            token
        |> awaitResult
        |> value
        |> ignore

        check
            erasedRows
            (rows ())
            "Rebuild resurrected erased payment content or lost accepting identities."

        check erasedCheckpoint (verified ()) "Erased reconstruction changed accepted history."

        printfn
            "PASS: 51 payments; bounded pages; removed-ID replay; six corruptions detected and repaired; erased content stays erased."
    finally
        fixture.Dispose()

let private lockedBounds () =
    let database = PostgresFixture.create().GetAwaiter().GetResult()
    let fixture = database.Fixture
    let token = CancellationToken.None
    let awaitResult (pending: System.Threading.Tasks.Task<'a>) = pending.GetAwaiter().GetResult()

    try
        let actor = StoreFixtures.caseWorker fixture |> awaitResult
        let mutable revision = 0L

        let target () =
            StoreFixtures.caseTarget fixture "PAYMENT-BOUNDS"

        let request identity taskName values =
            StoreFixtures.requestAs fixture identity "PAYMENT-BOUNDS" revision taskName values

        let accept services identity taskName values =
            let reply =
                ApprovedService.executeSubmission services (request identity taskName values) token
                |> awaitResult

            match reply.Outcome with
            | ExecuteResult.Accepted {
                                         Subject = ReceiptSubject.Case receipt
                                     } -> revision <- Revision.value receipt.Revision
            | other -> failtestf "Expected accepted bounds witness: %A" other

        let payment day =
            DomainInputs.paymentWith
                [ BusinessField.PaymentDate, day; BusinessField.PaidAmount, "1" ]
                DomainInputs.payment
            |> PaymentInput.values
            |> Submissions.fields

        accept
            (actor)
            ((Guid.CreateVersion7()))
            "case.open"
            (ClaimGrind.TestSupport.Submissions.fields (
                RegistrationInput.values (DomainInputs.registration)
            ))

        accept
            (actor)
            ((Guid.CreateVersion7()))
            "case.decide"
            (ClaimGrind.TestSupport.Submissions.fields (
                DecisionInput.values (
                    (DomainInputs.decisionWith
                        [
                            BusinessField.PaymentDecisionDate, "2026-08-04"
                            BusinessField.PayableAmount, "100"
                        ]
                        DomainInputs.decision)
                )
            ))

        let mutable entries =
            [
                for day in [ "2026-08-05"; "2026-08-06"; "2026-08-06"; "2026-08-08" ] ->
                    Guid.CreateVersion7(), DomainInputs.date day
            ]

        for identity, date in entries do
            accept actor identity "case.recordPayment" (payment (CalendarDate.format date))

        let rollbackCalendar =
            { new IBusinessCalendar with
                member _.TimeZoneId = actor.Calendar.TimeZoneId
                member _.CivilTime = actor.Calendar.CivilTime
                member _.DateAt _ = DateOnly(2026, 8, 4)
            }

        let rolledBack =
            { actor with
                Calendar = rollbackCalendar
            }

        let refused =
            ApprovedService.executeSubmission
                rolledBack
                (request (Guid.CreateVersion7()) "case.recordPayment" (payment "2026-08-08"))
                token
            |> awaitResult

        match refused.Outcome with
        | ExecuteResult.Rejected(Refusal.InvalidInput issues) ->
            Expect.equal
                (InputIssues.toList issues
                 |> List.map (fun issue -> issue.Target, issue.Violation))
                [ InputTarget.Field BusinessField.PaymentDate, Violation.FutureDate ]
                "A new payment cannot reuse an accepted future date"
        | other -> failtestf "Expected calendar rollback refusal: %A" other

        let earlier = Guid.CreateVersion7(), DomainInputs.date "2026-08-04"
        accept rolledBack (fst earlier) "case.recordPayment" (payment "2026-08-04")
        entries <- earlier :: entries

        let selected, established = entries |> List.last
        let corrected = Guid.CreateVersion7()

        let correctionInputs =
            Map.ofList
                [
                    Submissions.input InputTarget.PaymentId,
                    SubmissionValue.Text(selected.ToString("D"))
                    Submissions.input InputTarget.PaymentReference,
                    SubmissionValue.Text "Rollback witness"
                    Submissions.field BusinessField.PaymentDate,
                    SubmissionValue.Text(CalendarDate.format established)
                ]

        let future =
            correctionInputs
            |> Map.add
                (Submissions.field BusinessField.PaymentDate)
                (SubmissionValue.Text "2026-08-07")

        let refusedCorrection =
            ApprovedService.executeSubmission
                rolledBack
                (request (Guid.CreateVersion7()) "case.correctPayment" future)
                token
            |> awaitResult

        match refusedCorrection.Outcome with
        | ExecuteResult.Rejected(Refusal.InvalidInput issues) ->
            Expect.equal
                (InputIssues.toList issues |> List.map _.Violation)
                [ Violation.FutureDate ]
                "A changed date cannot be newly asserted beyond the business date"
        | other -> failtestf "Expected correction date refusal: %A" other

        let correction = request corrected "case.correctPayment" correctionInputs
        accept rolledBack corrected "case.correctPayment" correctionInputs

        entries <-
            entries
            |> List.map (fun (id, date) -> (if id = selected then corrected else id), date)

        let retry =
            ApprovedService.executeSubmission rolledBack correction token |> awaitResult

        match retry.Outcome with
        | ExecuteResult.AlreadyAccepted receipt ->
            Expect.equal
                (OperationId.value receipt.OperationId)
                corrected
                "Retry retains its accepting identity"
        | other -> failtestf "Expected accepted retry during calendar rollback: %A" other

        let checkPosition () =
            let current = Service.get actor { Target = target () } token |> awaitResult

            let finance =
                match current with
                | Outcome.Succeeded value ->
                    value.Snapshot.State |> CaseState.fields |> Option.get |> _.Finance
                | other -> failtestf "Expected bounds read: %A" other

            Expect.equal
                finance.PaymentCount
                (int64 entries.Length)
                "Locked removal changes count exactly once"

            Expect.equal
                (CaseFixtures.netPaid "EUR" finance)
                (string entries.Length)
                "Exact independently tracked sum"

            let paidStep =
                match current with
                | Outcome.Succeeded value ->
                    match value.Stages with
                    | CaseStageDisplay.Tracker(_, stages) ->
                        stages
                        |> List.find (fun stage -> stage.Stage = CaseStageKind.Paid)
                        |> _.Date
                    | CaseStageDisplay.Erased -> None
                | other -> failtestf "Expected payment stage: %A" other

            Expect.equal paidStep None "Coverage never displays a transfer date"

            let page =
                Service.list
                    actor
                    {
                        Traversal = None
                        Page = { AfterCursor = None; Limit = 50 }
                        Filter = CaseListFilter.empty<string>
                    }
                    token
                |> awaitResult

            match page, current with
            | Outcome.Succeeded page, Outcome.Succeeded current ->
                let row = page.Items |> List.find (fun row -> row.CaseId = current.Snapshot.CaseId)
                let latest = entries |> List.map snd |> List.sortDescending |> List.tryHead

                Expect.equal
                    row.LatestTransferDate
                    latest
                    "Latest transfer comes only from current entries"
            | other -> failtestf "Expected case list and detail: %A" other

        checkPosition ()
        let selected = [ fst earlier; fst (List.last entries) ]

        let pending =
            selected
            |> List.map (fun identity ->
                ApprovedService.executeSubmission
                    actor
                    (request
                        ((Guid.CreateVersion7()))
                        "case.removePayment"
                        (Map.ofList
                            [
                                TaskInputId.Target InputTarget.PaymentId,
                                ClaimGrind.Application.Contracts.SubmissionValue.Text(
                                    (identity).ToString("D")
                                )
                            ]))
                    token)
            |> List.toArray

        let replies = System.Threading.Tasks.Task.WhenAll pending |> awaitResult

        for selected, reply in List.zip selected (Array.toList replies) do
            match reply.Outcome with
            | ExecuteResult.Accepted {
                                         Subject = ReceiptSubject.Case receipt
                                     } ->
                revision <- max revision (Revision.value receipt.Revision)
                entries <- entries |> List.filter (fun (identity, _) -> identity <> selected)
            | other ->
                failtestf "Independent removals must both settle against the locked case: %A" other

        checkPosition ()
        // Remove earliest entries first, including the tied pair, then the sole final entry.
        for identity, _ in entries |> List.sortBy snd do
            accept
                (actor)
                ((Guid.CreateVersion7()))
                "case.removePayment"
                (Map.ofList
                    [
                        TaskInputId.Target InputTarget.PaymentId,
                        ClaimGrind.Application.Contracts.SubmissionValue.Text(
                            (identity).ToString("D")
                        )
                    ])

            entries <- entries |> List.filter (fun (existing, _) -> existing <> identity)
            checkPosition ()

        match
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token
            |> awaitResult
        with
        | VerificationResult.Verified _ -> ()
        | other ->
            failtestf
                "Accepted rollback and concurrent removal history must independently replay: %A"
                other
    finally
        fixture.Dispose()

let private closedFinancialExceptions () =
    let database = PostgresFixture.create().GetAwaiter().GetResult()
    let fixture = database.Fixture

    try
        let token = CancellationToken.None

        let actor =
            StoreFixtures.caseWorker fixture
            |> fun pending -> pending.GetAwaiter().GetResult()

        let name = "FIN-CLOSED"
        let target () = StoreFixtures.caseTarget fixture name
        let mutable revision = 0L

        let accept task fields =
            let id = Guid.CreateVersion7()
            let request = StoreFixtures.requestAs fixture id name revision task fields

            let result =
                ApprovedService.executeSubmission actor request token
                |> fun pending -> pending.GetAwaiter().GetResult()

            match result.Outcome with
            | ExecuteResult.Accepted {
                                         Subject = ReceiptSubject.Case receipt
                                     } ->
                revision <- Revision.value receipt.Revision
                id
            | other -> failtestf "Expected %s accepted: %A" task other

        let transfer direction amount =
            Submissions.fields
                [
                    BusinessField.PaymentDate, "2026-08-03"
                    BusinessField.PaidAmount, amount
                    BusinessField.PaidCurrency, "EUR"
                ]
            |> Map.add
                (Submissions.input InputTarget.PaymentDirection)
                (SubmissionValue.Text(PaymentDirection.token direction))

        let attention expected =
            let result =
                Service.list
                    actor
                    {
                        Traversal = None
                        Page = { AfterCursor = None; Limit = 50 }
                        Filter =
                            { CaseListFilter.empty<string> with
                                View = Some CaseView.NeedsAttention
                            }
                    }
                    token
                |> fun pending -> pending.GetAwaiter().GetResult()

            match result with
            | Outcome.Succeeded page ->
                let matching =
                    page.Items |> List.tryFind (fun item -> CaseSelector.Id item.CaseId = target ())

                Expect.equal
                    (matching
                     |> Option.exists (fun item ->
                         item.Attention = [ CaseAttention.PaymentsNeedReview ]
                         && item.Grouping.Outcome = Some ClosureOutcome.Settled
                         && item.Headline = CaseHeadline.Closed))
                    expected
                    "Closed financial attention follows current coverage"
            | other -> failtestf "Expected the attention list: %A" other

        accept "case.open" Map.empty |> ignore

        accept
            "case.decide"
            (Submissions.fields
                [
                    BusinessField.PaymentDecisionDate, "2026-08-02"
                    BusinessField.PayableAmount, "100"
                    BusinessField.PayableCurrency, "EUR"
                ])
        |> ignore

        accept "case.recordPayment" (transfer PaymentDirection.Paid "100") |> ignore

        accept "case.close" (Submissions.fields [ BusinessField.Outcome, "SETTLED" ])
        |> ignore

        attention false
        let returned = accept "case.recordPayment" (transfer PaymentDirection.Returned "10")
        attention true

        accept
            "case.removePayment"
            (Map.ofList
                [
                    Submissions.input InputTarget.PaymentId,
                    SubmissionValue.Text(returned.ToString("D"))
                ])
        |> ignore

        attention false

        accept
            "case.correct"
            (Map.ofList
                [

                    Submissions.input (InputTarget.Group RecordGroup.Decision),
                    SubmissionValue.Text "CLEAR"
                ])
        |> ignore

        attention true

    finally
        fixture.Dispose()

let private concurrentPosting () =
    let awaitResult (pending: System.Threading.Tasks.Task<'a>) = pending.GetAwaiter().GetResult()
    let database = PostgresFixture.create () |> awaitResult
    let fixture = database.Fixture

    use _fixture =
        { new IDisposable with
            member _.Dispose() = fixture.Dispose()
        }

    let actor = StoreFixtures.caseWorker fixture |> awaitResult
    let token = CancellationToken.None
    let reference = "PAY-RACE"

    let request name revision values =
        StoreFixtures.requestAs fixture (Guid.CreateVersion7()) reference revision name values

    let post submission =
        ApprovedService.executeSubmission actor submission token

    let opened =
        request "case.open" 0L Map.empty
        |> post
        |> awaitResult
        |> StoreFixtures.accepted

    let basis = StoreFixtures.caseReceipt opened
    let revision = Revision.value basis.Revision

    let decide =
        request
            "case.decide"
            revision
            (Submissions.fields
                [
                    BusinessField.PaymentDecisionDate, "2026-03-01"
                    BusinessField.PayableAmount, "3"
                    BusinessField.PayableCurrency, "EUR"
                ])

    let decided =
        decide
        |> post
        |> awaitResult
        |> StoreFixtures.accepted
        |> StoreFixtures.caseReceipt

    let reviewed = Revision.value decided.Revision

    let close =
        request "case.close" reviewed (Submissions.fields [ BusinessField.Outcome, "SETTLED" ])

    let payment amount =
        request
            "case.recordPayment"
            reviewed
            (Submissions.fields
                [
                    BusinessField.PaymentDate, "2026-03-01"
                    BusinessField.PaidAmount, amount
                    BusinessField.PaidCurrency, "EUR"
                ])
        |> post

    let results =
        System.Threading.Tasks.Task.WhenAll [| payment "1"; payment "2" |]
        |> awaitResult

    let revisions =
        results
        |> Array.map (
            StoreFixtures.accepted
            >> StoreFixtures.caseReceipt
            >> _.Revision
            >> Revision.value
        )
        |> Array.sort

    Expect.equal
        revisions
        [| reviewed + 1L; reviewed + 2L |]
        "Both transfers advance the case version"

    let current =
        Service.get
            actor
            {
                Target = CaseSelector.Id basis.CaseId
            }
            token
        |> awaitResult

    match current with
    | Outcome.Succeeded value ->
        let finance = CaseState.fields value.Snapshot.State |> Option.get |> _.Finance

        Expect.equal
            (CaseFixtures.netPaid "EUR" finance)
            "3"
            "Both transfers contribute to the exact total"
    | other -> failtestf "Expected the case after both transfers, got %A" other

    match (post close |> awaitResult).Outcome with
    | ExecuteResult.Rejected(Refusal.RevisionConflict conflict) ->
        Expect.equal
            (Revision.value conflict.ActualRevision)
            (reviewed + 2L)
            "The pre-payment closure is stale"
    | other -> failtestf "Expected a stale closure, got %A" other

[<Tests>]
let tests =
    testList
        "PostgreSQL financial positions"
        [
            testCase
                "independent payments both record and make a previously reviewed close stale"
                concurrentPosting
            testCase
                "real PostgreSQL payment paging, reserved identity, projection repair and erasure"
                actualPayments
            testCase
                "locked payment bounds survive ties calendar rollback and concurrent removals"
                lockedBounds
            testCase
                "closed settled financial exceptions follow current coverage"
                closedFinancialExceptions
        ]
