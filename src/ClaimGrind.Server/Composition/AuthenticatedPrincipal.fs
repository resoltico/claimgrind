namespace ClaimGrind.Server

open ClaimGrind.Domain

open ClaimGrind.Application
open ClaimGrind.Application.Contracts

/// Verified identity facts admitted by the HTTPS authentication boundary.
[<StructuralEquality; NoComparison>]
type AuthenticatedPrincipal =
    private | AuthenticatedPrincipal of PrincipalKey * RequesterClaims * VerifiedCredential option

/// Who a validated credential speaks for. A person whose sign-in stated no accepted method is known
/// by key alone, for admission limits and signing out: no application service can be made for them.
[<RequireQualifiedAccess; StructuralEquality; NoComparison>]
type SignedIn =
    | Proven of AuthenticatedPrincipal
    | Unproven of PrincipalKey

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

module SignedIn =
    let key =
        function
        | SignedIn.Proven principal -> AuthenticatedPrincipals.key principal
        | SignedIn.Unproven key -> key
