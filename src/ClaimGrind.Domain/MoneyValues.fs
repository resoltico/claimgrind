namespace ClaimGrind.Domain

open System
open System.Globalization

[<Struct; System.Runtime.CompilerServices.IsReadOnly>]
type Amount = private Amount of decimal

module Amount =
    [<Literal>]
    let MaximumIntegerDigits = 18

    let MaximumFractionalDigits = CurrencyMinorUnits.maximumOffered

    let Grammar =
        "(0|[1-9][0-9]{0,"
        + (MaximumIntegerDigits - 1).ToString(CultureInfo.InvariantCulture)
        + "})(\\.[0-9]{1,"
        + MaximumFractionalDigits.ToString(CultureInfo.InvariantCulture)
        + "})?"

    let descriptor =
        {
            Text = ScalarText.descriptor (Some Grammar) None
            Grammar = Grammar
            MaximumIntegerDigits = MaximumIntegerDigits
            MaximumFractionalDigits = MaximumFractionalDigits
        }

    let value (Amount value) = value

    let format (Amount value) =
        value.ToString(
            "0." + String.replicate MaximumFractionalDigits "#",
            CultureInfo.InvariantCulture
        )

    let parse raw =
        ScalarText.parse None 0 raw
        |> Result.bind (fun text ->
            if not (ScalarText.matches Grammar text) then
                Error(Violation.DecimalFormat(MaximumIntegerDigits, MaximumFractionalDigits))
            else
                match
                    Decimal.TryParse(
                        text,
                        NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture
                    )
                with
                | true, value -> Ok(Amount value)
                | _ ->
                    Error(Violation.DecimalFormat(MaximumIntegerDigits, MaximumFractionalDigits)))

    let admit (value: Amount) = Ok value

[<Struct; System.Runtime.CompilerServices.IsReadOnly>]
type Currency = private Currency of string

module Currency =
    [<Literal>]
    let Characters = 3

    let Grammar = "[A-Z]{" + Characters.ToString(CultureInfo.InvariantCulture) + "}"

    let descriptor =
        {
            Text = ScalarText.descriptor (Some Grammar) None
            Grammar = Grammar
            ExactCharacters = Characters
        }

    let format (Currency value) = value

    let parse raw =
        ScalarText.token Grammar Violation.CurrencyFormat raw
        |> Result.bind (fun code ->
            if CodeVocabularies.containsCurrency code then
                Ok(Currency code)
            else
                Error Violation.CurrencyFormat)

    let admit (value: Currency) = Ok value

[<Struct; System.Runtime.CompilerServices.IsReadOnly>]
type Money = private Money of Amount * Currency

type MoneyDescriptor =
    {
        Amount: AmountScalarRule
        Currency: CurrencyScalarRule
    }

module Money =
    let value (Money(amount, _)) = Amount.value amount
    let format (Money(amount, _)) = Amount.format amount
    let currency (Money(_, currency)) = Currency.format currency
    let amount (Money(amount, _)) = amount
    let currencyValue (Money(_, currency)) = currency
    let MaximumIntegerDigits = Amount.MaximumIntegerDigits
    let MaximumFractionalDigits = Amount.MaximumFractionalDigits
    let CurrencyCharacters = Currency.Characters

    let minimumDisplayScale currency =
        Map.find (Currency.format currency) CurrencyMinorUnits.all

    let create amount currency =
        let maximum = minimumDisplayScale currency
        let value = Amount.value amount

        if Decimal.Round(value, maximum) = value then
            Ok(Money(amount, currency))
        elif maximum = 0 then
            Error(Violation.MoneyWholeNumbers(Currency.format currency))
        else
            Error(Violation.MoneyFractionDigits maximum)

    let displayScale money =
        minimumDisplayScale (currencyValue money)

    let descriptor =
        {
            Amount = Amount.descriptor
            Currency = Currency.descriptor
        }
