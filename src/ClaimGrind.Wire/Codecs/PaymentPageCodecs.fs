namespace ClaimGrind.Wire

open ClaimGrind.ValueFormat
open ClaimGrind.Json
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

module PaymentPageCodecs =
    open Codec

    let item =
        (record (fun entry position actions ->
            {
                CasePaymentItem.Entry = entry
                Position = position
                Actions = actions
            })
        : Fields<CasePaymentItem, _>)
        |> field "entry" _.Entry PaymentCodecs.entry
        |> field "position" _.Position LedgerCodecs.effectPosition
        |> field
            "actions"
            _.Actions
            (list
                ClientCompositions.paymentActions.Length
                (VocabularyCodec.select
                    (fun task -> List.contains task ClientCompositions.paymentActions)
                    TaskVocabulary.vocabulary))
        |> build
        |> named "CasePaymentItem"

    let page =
        let state =
            CaseStateCodecs.state
                "PaymentFinancialState"
                (record id |> field "finance" id ResponseCodecs.financialPosition)

        (record (fun basis id reference revision workRevision state outcome items payees cursor ->
            {
                CasePaymentPage.Basis = basis
                CaseId = id
                Reference = reference
                Revision = revision
                WorkRevision = workRevision
                State = state
                ClosureOutcome = outcome
                Items = items
                Payees = payees
                NextCursor = cursor
            })
        : Fields<CasePaymentPage, _>)
        |> field "basis" _.Basis ResponseScalars.workDateBasis
        |> field "caseId" _.CaseId ResponseScalars.caseId
        |> field "caseReference" _.Reference ResponseScalars.caseReference
        |> field "revision" _.Revision ResponseScalars.positiveRevision
        |> field "workRevision" _.WorkRevision ResponseScalars.revision
        |> field "state" _.State state
        |> field
            "closureOutcome"
            _.ClosureOutcome
            (nullable (VocabularyCodec.create ClosureOutcome.vocabulary))
        |> field "items" _.Items (list PaymentPaging.MaximumLimit item)
        |> field "payees" _.Payees (list PaymentPaging.MaximumLimit PaymentCodecs.payee)
        |> field "nextCursor" _.NextCursor (nullable (boundedText 1 512))
        |> build
        |> named "CasePaymentPage"
