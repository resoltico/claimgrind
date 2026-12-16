namespace ClaimGrind.Domain

[<RequireQualifiedAccess>]
type Violation =
    | TextRequired
    | ChoiceRequired
    | MalformedUnicode
    | SurroundingWhitespace
    | TooLong of maximumCharacters: int
    | ControlCharacters
    | FormattingCharacter
    | ReferenceFormat
    | CountryFormat
    | PrincipalFormat
    | CaseIdRequired
    | CaseSelectionInvalid
    | RelatedCaseRequired
    | ActorIdRequired
    | ReminderIdRequired
    | NoteIdRequired
    | AttachmentIdRequired
    | AttachmentNameInvalid
    | AttachmentTypeRefused
    | AttachmentLengthInvalid
    | AttachmentDigestInvalid
    | AttachmentPayloadRequired
    | AttachmentPayloadMismatch
    | PartyIdRequired
    | PartyRoleRequired
    | PartyContentRequired
    | PartyCountRange
    | OpeningContentTooLarge
    | LinkIdRequired
    | EmailAddressInvalid
    | UpdateRequired
    | CalendarDateRequired
    | FutureDate
    | ReceivedDateFuture
    | DecimalFormat of integerDigits: int * fractionDigits: int
    | MoneyFractionDigits of maximumFractionalDigits: int
    | MoneyWholeNumbers of currency: string
    | AmountCurrencyPairRequired
    | CurrencyFormat
    | OperationIdRequired
    | ExpectedRevisionRange
    | PageLimitRange of maximumPageSize: int
    | GrantCountRange of maximumGrants: int
    | DuplicateGrant
    | PaymentCountLimit
    | PaymentAmountPositive
    | PaymentDirectionFormat
    | PaymentTotalRange
    | PayeeIdRequired
    | PayeeUnavailable
    | ClosureOutcomeFormat
    | PaymentIdRequired
