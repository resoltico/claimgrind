namespace ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ScreenEntries

module PaymentsScreen =
    let progressCaptionId = "label.paymentProgress"

    [<Literal>]
    let ProgressMaximum = 1000

    let coverageNotice position =
        if FinancialPosition.hasOtherCurrencyNet position then
            [
                region
                    RegionRole.PaymentCoverage
                    None
                    (RegionContent.Notice
                        [
                            {
                                MessageId = "notice.otherCurrencyCoverage"
                                Arguments = Map.empty
                                Reason = None
                                Tone = NoticeTone.Info
                            }
                        ])
            ]
        else
            []

    let private meter (assessment: FinancialAssessment) =
        if assessment.NeedsReview then
            None
        else
            assessment.Comparison
            |> Option.bind (fun comparison ->
                let payable = DecimalTotal.ofAmount (Money.amount comparison.Payable)

                if payable = DecimalTotal.zero then
                    None
                else
                    Some
                        {
                            PresentedMoneyMeter.Position =
                                DecimalTotal.progress ProgressMaximum comparison.NetPaid payable
                            Maximum = ProgressMaximum
                            Description =
                                {
                                    MessageId = progressCaptionId
                                    Arguments =
                                        Map.ofList
                                            [
                                                "paid",
                                                PresentedValue.moneyTotal
                                                    (Money.currencyValue comparison.Payable)
                                                    comparison.NetPaid
                                                "payable", PresentedValue.money comparison.Payable
                                            ]
                                }
                        })

    let reference entry =
        PaymentEntry.reference entry
        |> optional (Identifier.format >> PresentedValue.Identifier)

    let identity entry =
        PresentedValue.Identifier(OperationId.format (PaymentEntry.id entry))

    let payee (payees: PaymentPayee list) entry =
        PaymentEntry.payee entry
        |> optional (fun party ->
            payees
            |> List.tryFind (fun payee -> payee.Id = party)
            |> Option.bind _.Name
            |> Option.map PresentedValue.Party
            |> Option.defaultValue (PresentedValue.Identifier(PartyId.format party)))

    let removedPayee (payees: PaymentPayee list) entry =
        PaymentEntry.payee entry
        |> Option.exists (fun party ->
            payees |> List.exists (fun payee -> payee.Id = party && payee.Removed))

    let tableWithControls
        select
        controls
        (position: FinancialPosition)
        outcome
        (payees: PaymentPayee list)
        entries
        =
        let assessment = FinancialAssessment.ofPosition outcome position

        let definitions =
            [
                column
                    "paymentDate"
                    "field.paymentDate.label"
                    Prominence.Primary
                    false
                    (select >> PaymentEntry.date >> PresentedValue.Date)
                column
                    "paidAmount"
                    "field.paidAmount.label"
                    Prominence.Primary
                    true
                    (select >> PaymentEntry.money >> PresentedValue.money)
                column
                    "direction"
                    "field.direction.label"
                    Prominence.Secondary
                    false
                    (select >> PaymentEntry.direction >> code PaymentDirection.vocabulary)
                column
                    "reference"
                    "field.reference.label"
                    Prominence.Secondary
                    false
                    (select >> reference)
                column
                    "paymentId"
                    "field.paymentId.label"
                    Prominence.Secondary
                    false
                    (select >> identity)
            ]

        let table =
            ScreenEntries.tableWithControls
                (select >> PaymentEntry.id >> OperationId.format)
                (fun row ->
                    let entry = select row

                    PaymentEntry.payee entry
                    |> Option.map (fun _ ->
                        {
                            Summary = None
                            Highlights = []
                            Sections =
                                [
                                    section
                                        "label.technicalDetails"
                                        [
                                            value
                                                "payee"
                                                "field.payee.label"
                                                Prominence.Secondary
                                                (payee payees entry)
                                            if removedPayee payees entry then
                                                value
                                                    "payeeState"
                                                    "field.payee.label"
                                                    Prominence.Secondary
                                                    (PresentedValue.Message "label.removedPayee")
                                        ]
                                ]
                        }))
                definitions
                controls
                entries

        let decision =
            section
                "group.decision.label"
                ([
                    value
                        "paymentDecisionDate"
                        "field.paymentDecisionDate.label"
                        Prominence.Primary
                        (position.Decision
                         |> Option.map Decision.date
                         |> optional PresentedValue.Date)
                    value
                        "payable"
                        "field.payableAmount.label"
                        Prominence.Primary
                        (assessment.Comparison
                         |> Option.map _.Payable
                         |> optional PresentedValue.money)
                    value
                        "decisionBasis"
                        "field.decisionBasis.label"
                        Prominence.Detail
                        (position.Decision
                         |> Option.bind Decision.basis
                         |> optional (NoteText.format >> PresentedValue.Narrative))
                 ]
                 |> recorded)

        let paymentTotals =
            section
                "label.paymentTotals"
                [
                    for KeyValue(currency, net) in FinancialPosition.actualBalances position do
                        value
                            ("netPaid." + Currency.format currency)
                            "label.netPaid"
                            Prominence.Primary
                            (PresentedValue.moneyTotal currency net)
                    match assessment.Overpayment with
                    | Some(currency, excess) ->
                        value
                            "overpayment"
                            "label.paymentOverpayment"
                            Prominence.Primary
                            (PresentedValue.moneyTotal currency excess)
                    | None -> ()
                    for KeyValue(currency, net) in assessment.NegativeBalances do
                        value
                            ("negativeBalance." + Currency.format currency)
                            "label.paymentNegativeBalance"
                            Prominence.Primary
                            (PresentedValue.moneyTotal currency net)
                    if assessment.SettledWithoutCoverage then
                        value
                            "settledWithoutCoverage"
                            "label.settledWithoutCoverage"
                            Prominence.Primary
                            (PresentedValue.Message "attention.PAYMENTS_NEED_REVIEW.label")
                    match assessment.Comparison with
                    | Some comparison when PayableComparison.noPaymentDue comparison ->
                        value
                            "coverage"
                            "caseStage.PAID.label"
                            Prominence.Primary
                            (PresentedValue.Message "headline.NO_PAYMENT_DUE.label")
                    | _ -> ()
                ]

        { table with
            Meter = meter assessment
            Sections =
                [
                    paymentTotals
                    { decision with
                        EmptyMessageId = Some "empty.paymentDecision"
                    }
                ]
        }

    let table position entries =
        tableWithControls id (fun _ -> None, []) position None [] entries

    /// Receipts retain the direction and identity of every accepted payment change.
    let changes position (balances: BalanceDifference list) differences =
        let table =
            tableWithControls
                PaymentDifference.entry
                (fun _ -> None, [])
                position
                None
                []
                differences

        let columns, identifier =
            table.Columns |> List.partition (fun column -> column.Key <> "paymentId")

        let multiple = differences.Length > 1

        { table with
            Meter = None
            Sections =
                (balances
                 |> List.map (fun balance ->
                     section
                         "label.netPaid"
                         [
                             value
                                 ("balance." + Currency.format balance.Currency + ".before")
                                 "label.before"
                                 Prominence.Secondary
                                 (balance.Net.Before
                                  |> Option.map (PresentedValue.moneyTotal balance.Currency)
                                  |> Option.defaultValue (
                                      PresentedValue.AbsentBalance balance.Currency
                                  ))
                             value
                                 ("balance." + Currency.format balance.Currency + ".after")
                                 "label.after"
                                 Prominence.Primary
                                 (optional
                                     (PresentedValue.moneyTotal balance.Currency)
                                     balance.Net.After)
                         ]))
            Columns =
                columns
                @ [
                    if multiple then
                        {
                            Key = "change"
                            LabelId = "label.action"
                            Prominence = Prominence.Primary
                            IsMoney = false
                            Joins = None
                            TextJoins = None
                        }
                ]
                @ (identifier
                   |> List.map (fun column ->
                       { column with
                           Prominence = Prominence.Primary
                       }))
            Rows =
                List.map2
                    (fun row difference ->
                        let direction =
                            match difference with
                            | PaymentDifference.Recorded _ -> "task.case.recordPayment.done"
                            | PaymentDifference.Removed _ -> "task.case.removePayment.done"

                        { row with
                            Values =
                                (row.Values |> List.take columns.Length)
                                @ [
                                    if multiple then
                                        PresentedValue.Message direction
                                    difference |> PaymentDifference.entry |> identity
                                ]
                        })
                    table.Rows
                    differences
        }

    let page (value: ClaimGrind.Application.Contracts.CasePaymentPage) =
        let body =
            match CaseState.fields value.State with
            | None ->
                [
                    ScreenEntries.entryRegion
                        RegionRole.Facts
                        None
                        [
                            ScreenEntries.value
                                "lifecycle"
                                "input.lifecycle.label"
                                Prominence.Primary
                                (PresentedValue.Message "lifecycle.ERASED.label")
                        ]
                ]
            | Some position ->
                [
                    ScreenEntries.region
                        RegionRole.Payments
                        (Some "label.payments")
                        (RegionContent.Table(
                            tableWithControls
                                (fun (item: CasePaymentItem) -> item.Entry)
                                (fun item ->
                                    None,
                                    TaskAffordances.paymentEntryActions
                                        value.CaseId
                                        value.Revision
                                        item)
                                position
                                value.ClosureOutcome
                                value.Payees
                                value.Items
                        ))
                    |> ScreenEntries.withEmpty "label.noPayments"
                    |> ScreenEntries.withCount "payments" position.PaymentCount
                    yield! coverageNotice position
                ]

        Screen.create (
            [
                ScreenEntries.entryRegion
                    RegionRole.Identity
                    None
                    [
                        ScreenEntries.value
                            "caseReference"
                            "field.caseReference.label"
                            Prominence.Primary
                            (PresentedValue.Reference value.Reference)
                    ]
            ]
            @ body
        )

    let document (value: CasePaymentPage) =
        HumanDocument.snapshot
            value.Basis
            (page value)
            (DocumentSubject.Case(value.CaseId, value.Revision, value.WorkRevision))
            []
            []
            value.NextCursor
            (if CaseState.lifecycle value.State = Lifecycle.Erased then
                 HumanDisclosure.Erased
             else
                 HumanDisclosure.Current)
            None
