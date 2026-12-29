namespace ClaimGrind.Cli

open System
open System.Threading
open System.Threading.Tasks

/// One serialized grant lifecycle, shared by all commands; the owner stops commands before disposal.
type internal MemoryTokenSession
    (
        acquire: CancellationToken -> Task<Result<AuthorizationGrant, AccessFailure>>,
        refresh:
            AuthorizationGrant
                -> CancellationToken
                -> Task<Result<AuthorizationGrant, AccessFailure>>
    ) =
    let gate = new SemaphoreSlim(1, 1)
    let mutable current: AuthorizationGrant | null = null

    let obtain token =
        task {
            let! result = acquire token
            Volatile.Write(&current, result |> Result.toOption |> Option.toObj)
            return result |> Result.map _.Access
        }

    let expired (grant: AuthorizationGrant) (token: CancellationToken) =
        task {
            match grant.Refresh with
            | None -> return! obtain token
            | Some _ ->
                match! refresh grant token with
                | Ok renewed ->
                    Volatile.Write(&current, Some renewed |> Option.toObj)
                    return Ok renewed.Access
                | Error _ when token.IsCancellationRequested ->
                    return Error AccessFailure.OidcTokenUnavailable
                | Error AccessFailure.OidcGrantInvalid ->
                    Volatile.Write(&current, null)
                    return! obtain token
                | Error failure -> return Error failure
        }

    member _.IsCurrent(access: AccessToken) =
        Volatile.Read(&current)
        |> Option.ofObj
        |> Option.exists (fun grant -> obj.ReferenceEquals(grant.Access, access) && access.CanUse)

    /// Who signed in for this access token, as the provider named them.
    member _.Subject(access: AccessToken) =
        Volatile.Read(&current)
        |> Option.ofObj
        |> Option.filter (fun grant -> obj.ReferenceEquals(grant.Access, access))
        |> Option.bind _.Subject

    member _.Token(token: CancellationToken) =
        task {
            do! gate.WaitAsync token

            try
                match Volatile.Read(&current) |> Option.ofObj with
                | Some grant when grant.Access.CanReuse -> return Ok grant.Access
                | Some grant -> return! expired grant token
                | None -> return! obtain token
            finally
                gate.Release() |> ignore
        }

    member _.Discard(token: CancellationToken) =
        task {
            do! gate.WaitAsync token

            try
                Volatile.Write(&current, null)
            finally
                gate.Release() |> ignore
        }

    interface IDisposable with
        member _.Dispose() =
            Volatile.Write(&current, null)
            gate.Dispose()
