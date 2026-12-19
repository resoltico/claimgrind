namespace ClaimGrind.Application


open System
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

/// Installation opening failures shared by persistence and the composition root.
[<RequireQualifiedAccess>]
type RuntimeOpenFault =
    | InvalidTransport
    | UnsupportedServer
    | UnsupportedDatabase
    | UnsafeRole
    | SchemaMismatch
    | WitnessMismatch
    | InstallationInvalid
    | DataKeyInvalid
    | LedgerKeyMismatch
    | HeadMismatch
    | Unavailable
    | Cancelled

[<RequireQualifiedAccess; NoComparison>]
type internal Verdict<'proceed> =
    | Proceed of 'proceed
    | Replay of 'proceed
    | Refuse of Refusal
    | Fail of CoreFault

type IBusinessCalendar =
    abstract TimeZoneId: string
    abstract CivilTime: BusinessTime.Zone
    abstract DateAt: instant: DateTimeOffset -> DateOnly


[<NoEquality; NoComparison>]
type internal LedgerWriteContext =
    {
        Head: LedgerPosition
        NewPayloadNonce: unit -> byte array
    }
