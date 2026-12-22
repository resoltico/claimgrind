namespace ClaimGrind.Wire

open ClaimGrind.Presentation


[<RequireQualifiedAccess>]
type HostFailureReason =
    | InstallationMismatch
    | ContractMismatch
    | ConnectionRejected
    | OriginRejected
    | MediaTypeRejected
    | BodyTooLarge
    | SessionRejected
    | SessionStoreUnavailable
    | LogoutUnconfirmed
    | RuntimeStopping
    | WitnessUnavailable
    | WitnessInactive
    | RegisterUnavailable
    | IdentityProviderUnavailable
    | IdentityProviderUntrusted
    | MethodRejected
    | AntiforgeryRejected
    | EndpointMissing
    | RateLimited
    | InputInvalid
    | BeforeDispatchFailed
    | DispatchUnconfirmed
    | CompletedResponseFailed
