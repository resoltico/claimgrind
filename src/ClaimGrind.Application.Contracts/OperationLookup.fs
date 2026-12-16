namespace ClaimGrind.Application.Contracts

open System

/// PENDING and NOT_ACCEPTED describe IDs absent from the ledger. An undisclosed entry is refused.
[<RequireQualifiedAccess>]
type OperationLookupResult =
    | Accepted of receipt: OperationReceipt * byRequester: bool
    | Pending of finalAt: DateTimeOffset
    | NotAccepted
