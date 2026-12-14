module ClaimGrind.TestSupport.SessionResults

open System.Threading.Tasks
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification

/// Storage tests can inspect their value independently of host-owned session observations.
let value (pending: Task<SessionChanges<'value>>) =
    task {
        let! changes = pending
        return changes.Value
    }

let principal =
    ClaimGrind.Domain.PrincipalKey.human "https://issuer.example/" "synthetic"
    |> Result.toOption
    |> Option.get

let stored payload =
    {
        StoredSessionTicket.PrincipalKey = ClaimGrind.Domain.PrincipalKey.naturalKey principal
        Payload = payload
    }

let payload (pending: Task<SessionChanges<StoredSessionTicket option>>) =
    task {
        let! changes = pending
        return changes.Value |> Option.map _.Payload
    }
