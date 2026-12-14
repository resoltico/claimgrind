module ClaimGrind.TestSupport.PaymentEntriesContract

open System.Threading
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None

let private read =
    function
    | Outcome.Succeeded value -> value
    | other -> failtestf "Expected read: %A" other

let private execute fixture service number reference revision task values =
    Service.executeSubmission
        service
        (((request fixture number reference revision task values)))
        token

let private payment date amount currency =
    Submissions.fields
        [
            BusinessField.PaymentDate, date
            BusinessField.PaidAmount, amount
            BusinessField.PaidCurrency, currency
        ]

let private decision amount currency =
    DomainInputs.decisionFrom
        [ BusinessField.PayableAmount, amount; BusinessField.PayableCurrency, currency ]
    |> DecisionInput.values
    |> Submissions.fields

let private selected =
    { CaseListFilter.empty<string> with
        View = Some CaseView.DecidedUnpaid
    }

let internal crossCurrency fixture =
    task {
        let! owner = caseWorker fixture
        let reference = "PAY-COVERAGE"

        let! opened =
            execute
                fixture
                owner
                10
                reference
                0L
                "case.open"
                (RegistrationInput.values DomainInputs.registration |> Submissions.fields)

        let caseId = accepted opened |> caseReceipt |> _.CaseId

        let! decided =
            execute fixture owner 11 reference 1L "case.decide" (decision "100" "EUR")

        accepted decided |> ignore

        let submission =
            request fixture 12 reference 2L "case.recordPayment" (payment "2026-08-20" "25" "USD")

        let! preview = Service.previewSubmission owner submission token

        let reviewed =
            match preview.Outcome with
            | Outcome.Succeeded(Previewed.Reviewed review) -> review
            | other -> failtestf "Expected payment review, got %A" other

        Expect.equal
            (reviewed.PaymentCurrencyMismatch
             |> Option.map (fun difference ->
                 Currency.format difference.EntryCurrency,
                 Currency.format difference.DecisionCurrency))
            (Some("USD", "EUR"))
            "The review carries both currencies from the admitted decision"

        let reviewDocument =
            ClaimGrind.Presentation.HumanReviewDocument.ofSubmission submission reviewed

        Expect.exists
            reviewDocument.Document.Screen.Regions
            (fun region ->
                match region.Content with
                | ClaimGrind.Presentation.RegionContent.Notice notices ->
                    notices
                    |> List.exists (fun notice ->
                        notice.MessageId = "notice.paymentCurrencyMismatch"
                        && notice.Tone = ClaimGrind.Presentation.NoticeTone.Warning
                        && notice.Arguments =
                            Map.ofList
                                [
                                    "entry",
                                    ClaimGrind.Presentation.PresentedValue.Identifier "USD"
                                    "decision",
                                    ClaimGrind.Presentation.PresentedValue.Identifier "EUR"
                                ])
                | _ -> false)
            "The same typed currencies reach the human review consequence"

        let! recorded = Service.executeSubmission owner submission token
        accepted recorded |> ignore

        let! later =
            execute
                fixture
                owner
                13
                reference
                3L
                "case.recordPayment"
                (payment "2026-08-21" "50" "EUR")

        accepted later |> ignore

        let! stale =
            Service.previewSubmission
                owner
                (request
                    fixture
                    14
                    reference
                    2L
                    "case.recordPayment"
                    (payment "2026-08-22" "10" "EUR"))
                token

        let entries =
            match stale.Outcome with
            | Outcome.Rejected(Refusal.RevisionConflict conflict) ->
                match conflict.Changes with
                | Some(ConflictChanges.Page page) -> page.Entries
                | other -> failtestf "Expected disclosed conflict history, got %A" other
            | other -> failtestf "Expected a stale payment review, got %A" other

        let summaries =
            entries
            |> List.map (fun entry ->
                let summary = (ClaimGrind.Presentation.TimelineScreen.item entry).Summary

                let amount =
                    match summary.Arguments["amount"] with
                    | ClaimGrind.Presentation.PresentedValue.Money value ->
                        Money.amount value.Value |> Amount.format, Money.currency value.Value
                    | other -> failtestf "Expected a typed amount, got %A" other

                summary.MessageId, summary.Arguments["act"], amount)

        Expect.sequenceEqual
            summaries
            [
                "timeline.activity.payment",
                ClaimGrind.Presentation.PresentedValue.Message "task.case.recordPayment.activity",
                ("50", "EUR")
                "timeline.activity.payment",
                ClaimGrind.Presentation.PresentedValue.Message "task.case.recordPayment.activity",
                ("25", "USD")
            ]
            "Each stale review entry shows its own act and payment"

        let! reply = Service.get owner { Target = CaseSelector.Id caseId } token
        let screen = ClaimGrind.Presentation.CaseScreen.view (read reply)

        Expect.exists
            screen.Regions
            (fun region ->
                match region.Content with
                | ClaimGrind.Presentation.RegionContent.Notice notices ->
                    notices
                    |> List.exists (fun notice ->
                        notice.MessageId = "notice.otherCurrencyCoverage")
                | _ -> false)
            "The payment section reports that the recorded USD amount does not count toward EUR coverage"
    }

let internal lifecycle fixture =
    task {
        let! owner = caseWorker fixture

        let! grant =
            grant
                owner
                (id fixture 20)
                fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople grant

        let! opened =
            execute
                (fixture)
                (owner)
                (10)
                ("PAY-EUR")
                (0L)
                "case.open"
                (ClaimGrind.TestSupport.Submissions.fields (
                    RegistrationInput.values (
                        (DomainInputs.registrationWith
                            [
                                BusinessField.ClaimedAmount, "100"
                                BusinessField.ClaimedCurrency, "EUR"
                            ]
                            DomainInputs.registration)
                    )
                ))

        let receipt = accepted opened

        let caseId =
            match receipt.Subject with
            | ReceiptSubject.Case case -> case.CaseId
            | _ -> failtest "Case receipt required"

        let! decided =
            execute fixture owner 11 "PAY-EUR" 1L "case.decide" (decision "100" "EUR")

        accepted decided |> ignore

        let! first =
            execute
                fixture
                owner
                12
                "PAY-EUR"
                2L
                "case.recordPayment"
                (payment "2026-08-20" "25" "EUR")

        accepted first |> ignore

        let! second =
            execute
                fixture
                owner
                13
                "PAY-EUR"
                3L
                "case.recordPayment"
                (payment "2026-08-21" "35.25" "EUR")

        accepted second |> ignore

        let! dollars =
            execute
                (fixture)
                (owner)
                (30)
                ("PAY-USD")
                (0L)
                "case.open"
                (ClaimGrind.TestSupport.Submissions.fields (
                    RegistrationInput.values (
                        (DomainInputs.registrationWith
                            [
                                BusinessField.ClaimedAmount, "50"
                                BusinessField.ClaimedCurrency, "USD"
                            ]
                            DomainInputs.registration)
                    )
                ))

        accepted dollars |> ignore

        let! dollarDecision =
            execute fixture owner 31 "PAY-USD" 1L "case.decide" (decision "50" "USD")

        accepted dollarDecision |> ignore

        let! dollarPayment =
            execute
                fixture
                owner
                32
                "PAY-USD"
                2L
                "case.recordPayment"
                (payment "2026-08-20" "5" "USD")

        accepted dollarPayment |> ignore

        let! page =
            Service.list
                owner
                {
                    ConsistentSnapshot = None
                    Page = { AfterCursor = None; Limit = 50 }
                    Filter = selected
                }
                token

        let page = read page

        Expect.equal
            (page.Items |> List.map (fun item -> CaseSelector.Id item.CaseId) |> Set.ofList)
            (Set.ofList [ caseTarget fixture "PAY-EUR"; caseTarget fixture "PAY-USD" ])
            "Partly paid cases remain in decided, not fully paid"

        let euro =
            page.Items
            |> List.find (fun item -> CaseSelector.Id item.CaseId = caseTarget fixture "PAY-EUR")

        Expect.equal
            (euro.Contributions
             |> List.exactlyOne
             |> _.NetPaid
             |> Option.map DecimalTotal.format)
            (Some "60.25")
            "List data carries the exact independent paid sum"

        Expect.equal euro.PaymentCount 2L "Both entries are counted"

        Expect.equal
            (euro.LatestTransferDate |> Option.map CalendarDate.format)
            (Some "2026-08-21")
            "The latest payment date is retained"

        Expect.isFalse
            (List.contains CaseAttention.ReadyToClose euro.Attention)
            "Partial payment is not ready to close"

        let! totals = Service.caseSummary owner (CaseSummaryRequest.ungrouped selected) token
        let totals = read totals

        Expect.equal
            (totals.Groups
             |> List.collect _.Currencies
             |> List.choose (fun row ->
                 row.NetPaid
                 |> Option.map (fun total ->
                     Currency.format row.Currency, DecimalTotal.format total.Amount)))
            [ "EUR", "60.25"; "USD", "5" ]
            "SQL totals keep currencies separate"

        let! removed =
            execute
                (fixture)
                (owner)
                (14)
                ("PAY-EUR")
                (4L)
                "case.removePayment"
                (Map.ofList
                    [
                        TaskInputId.Target InputTarget.PaymentId,
                        ClaimGrind.Application.Contracts.SubmissionValue.Text(
                            ((id fixture 12)).ToString("D")
                        )
                    ])

        accepted removed |> ignore

        let! full =
            execute
                fixture
                owner
                15
                "PAY-EUR"
                5L
                "case.recordPayment"
                (payment "2026-08-22" "64.75" "EUR")

        accepted full |> ignore
        let! current = Service.get owner { Target = CaseSelector.Id caseId } token
        let current = read current

        Expect.contains
            current.Attention
            CaseAttention.ReadyToClose
            "Exact full payment reaches ready to close"

        let! remaining =
            Service.list
                owner
                {
                    ConsistentSnapshot = None
                    Page = { AfterCursor = None; Limit = 50 }
                    Filter = selected
                }
                token

        Expect.equal
            ((read remaining).Items |> List.map (fun row -> caseAlias fixture row.CaseId))
            [ "PAY-USD" ]
            "Fully paid EUR leaves the selection"

        let! erased =
            execute (fixture) (owner) (18) ("PAY-EUR") (6L) "case.erase" (Map.empty)

        accepted erased |> ignore
        let! erasedCase = Service.get owner { Target = CaseSelector.Id caseId } token

        Expect.equal
            (read erasedCase).Snapshot.State
            CaseState.Erased
            "Erasure removes payment facts"

        let! after =
            Service.caseSummary
                owner
                (CaseSummaryRequest.ungrouped CaseListFilter.empty<string>)
                token

        Expect.equal
            ((read after).Groups
             |> List.collect _.Currencies
             |> List.choose (fun row ->
                 row.NetPaid
                 |> Option.map (fun total ->
                     Currency.format row.Currency, DecimalTotal.format total.Amount)))
            [ "USD", "5" ]
            "Erased paid amounts disappear from totals"
    }
