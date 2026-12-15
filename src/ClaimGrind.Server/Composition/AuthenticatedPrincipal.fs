namespace ClaimGrind.Server

open ClaimGrind.Domain

open ClaimGrind.Application
open ClaimGrind.Application.Contracts

/// Verified identity facts admitted by the HTTPS authentication boundary.
[<StructuralEquality; NoComparison>]
type AuthenticatedPrincipal =
    private | AuthenticatedPrincipal of PrincipalKey * RequesterClaims * VerifiedCredential option

module AuthenticatedPrincipals =
    let human issuer subject =
        PrincipalKey.human issuer subject
        |> Result.map (fun key -> AuthenticatedPrincipal(key, RequesterClaims.empty, None))
        |> Result.mapError (fun _ -> AuthenticationFailure.ActorPrincipalInvalid)

    let service issuer subject =
        PrincipalKey.service issuer subject
        |> Result.map (fun key -> AuthenticatedPrincipal(key, RequesterClaims.empty, None))
        |> Result.mapError (fun _ -> AuthenticationFailure.ActorPrincipalInvalid)

    let internal key (AuthenticatedPrincipal(principal, _, _)) = principal
    let internal claims (AuthenticatedPrincipal(_, claims, _)) = claims

    let internal withClaims claims (AuthenticatedPrincipal(principal, _, credential)) =
        AuthenticatedPrincipal(principal, claims, credential)

    let internal withCredential credential (AuthenticatedPrincipal(principal, claims, _)) =
        AuthenticatedPrincipal(principal, claims, Some credential)

    let internal serviceContext (AuthenticatedPrincipal(_, claims, credential)) core =
        match credential with
        | Some proof -> core |> Service.withClaims claims |> Service.withCredential proof
        | None -> invalidOp "An HTTP principal has no verified credential."
