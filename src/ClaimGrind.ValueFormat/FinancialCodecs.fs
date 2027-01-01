namespace ClaimGrind.ValueFormat

open ClaimGrind.Domain
open ClaimGrind.Json

/// The bounded financial representation is shared by retained cases and machine projections.
module FinancialCodecs =
    open Codec

    let private amount =
        patternedText
            1
            (Amount.MaximumIntegerDigits + Amount.MaximumFractionalDigits + 1)
            ("^(?:" + Amount.Grammar + ")$")
            None
        |> interpret
            (fun path value ->
                Amount.parse value
                |> Result.mapError (fun _ ->
                    {
                        Path = path
                        Reason = ProblemReason.Rejected "Invalid exact amount."
                    }))
            Amount.format

    let private date =
        patternedText 10 10 ("^(?:" + CalendarDate.Grammar + ")$") (Some "date")
        |> interpret
            (fun path value ->
                CalendarDate.parse value
                |> Result.mapError (fun _ ->
                    {
                        Path = path
                        Reason = ProblemReason.Rejected "Invalid calendar date."
                    }))
            CalendarDate.format

    let private currency = ValueScalars.scalar Currency.parse Currency.format

    let private money =
        (record Money.create: Fields<Money, _>)
        |> field "amount" Money.amount amount
        |> field "currency" Money.currencyValue currency
        |> buildResult (fun path _ ->
            {
                Path = path
                Reason = ProblemReason.Rejected "Invalid currency precision."
            })

    let private direction = VocabularyCodec.create PaymentDirection.vocabulary

    let entryDetails fields =
        fields
        |> field "direction" PaymentEntry.direction direction
        |> field "money" PaymentEntry.money money
        |> field "paymentDate" PaymentEntry.date date
        |> field
            "reference"
            PaymentEntry.reference
            (nullable (ValueScalars.scalar Identifier.parse Identifier.format))
        |> field
            "payee"
            PaymentEntry.payee
            (nullable (ValueScalars.identifier PartyId.create PartyId.value))
        |> buildResult Problem.rejected

    let entry =
        (record PaymentEntry.create: Fields<PaymentEntry, _>)
        |> field "paymentId" PaymentEntry.id ValueScalars.operationId
        |> entryDetails
        |> named "PaymentEntry"

    let difference =
        tagged
            "PaymentDifference"
            [
                variant
                    "RECORDED"
                    PaymentDifference.Recorded
                    (function
                    | PaymentDifference.Recorded value -> Some value
                    | _ -> None)
                    (record id |> field "entry" id entry)
                variant
                    "REMOVED"
                    PaymentDifference.Removed
                    (function
                    | PaymentDifference.Removed value -> Some value
                    | _ -> None)
                    (record id |> field "entry" id entry)
            ]

    let private decimalTotal =
        patternedText
            1
            (DecimalTotal.MaximumIntegerDigits + DecimalTotal.MaximumFractionalDigits + 1)
            ("^(?:" + DecimalTotal.Grammar + ")$")
            None
        |> interpret
            (fun path raw ->
                match DecimalTotal.parse raw with
                | Ok value when DecimalTotal.format value = raw -> Ok value
                | _ ->
                    Error
                        {
                            Path = path
                            Reason = ProblemReason.Rejected "Invalid canonical payment total."
                        })
            DecimalTotal.format

    let private currencyTotals =
        (record (fun currency paid returned ->
            currency,
            {
                CurrencyPaymentTotals.Paid = paid
                Returned = returned
            })
        : Fields<Currency * CurrencyPaymentTotals, _>)
        |> field "currency" fst currency
        |> field "paid" (snd >> _.Paid) decimalTotal
        |> field "returned" (snd >> _.Returned) decimalTotal
        |> build

    let position decision =
        (record (fun decision totals count ->
            let indexed = Map.ofList totals

            if indexed.Count <> List.length totals then
                Error FinancialPositionIssue.InconsistentAggregate
            else
                FinancialPosition.create decision indexed count)
        : Fields<FinancialPosition, _>)
        |> field "decision" _.Decision (nullable decision)
        |> field "totals" (_.CurrencyTotals >> Map.toList) (list 17576 currencyTotals)
        |> field "paymentCount" _.PaymentCount (integer 0L SafeInteger.Maximum)
        |> buildResult (fun path _ ->
            {
                Path = path
                Reason = ProblemReason.Rejected "Invalid financial aggregate."
            })
        |> named "FinancialPosition"
