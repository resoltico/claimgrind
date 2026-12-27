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

/// Synthetic row facts for storage fakes; real rows supply their own.
let binding (principal: ClaimGrind.Domain.PrincipalKey) =
    {
        KeyDigest = String.replicate 64 "0"
        PrincipalKey = ClaimGrind.Domain.PrincipalKey.naturalKey principal
        Installation = System.Guid.Empty
        RecoveryGeneration = System.Guid.Empty
        CredentialActor = None
        CredentialGeneration = None
        AbsoluteExpiry = System.DateTimeOffset.UnixEpoch.AddYears 100
        IdleSeconds = 1800.
    }

let stored payload =
    {
        StoredSessionTicket.Binding = binding principal
        Payload = payload
    }

/// What a storage fake keeps when the adapter seals a status-only ticket for a principal.
let statusTicket principal (protect: SessionBinding -> BrowserAdmission -> byte array) =
    {
        StoredSessionTicket.Binding = binding principal
        Payload = protect (binding principal) (BrowserAdmission.Proven BrowserCredential.StatusOnly)
    }

let payload (pending: Task<SessionChanges<StoredSessionTicket option>>) =
    task {
        let! changes = pending
        return changes.Value |> Option.map _.Payload
    }
