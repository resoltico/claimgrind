namespace ClaimGrind.Wire

open ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

[<RequireQualifiedAccess>]
type HostFailureCode =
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
    | Internal
    | ResponseFailed

/// Fixed transport policy; each reason owns its code, status and dispatch phase together.
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module HostFailureCode =
    let vocabulary =
        Vocabulary.ofUnion<HostFailureCode> "host" TokenCasing.ScreamingSnake None


type Session =
    {
        Authenticated: bool
        ContractIdentity: string
        AntiforgeryToken: string option
        /// Tells one browser session from the next in the same browser. It opens nothing.
        SessionName: string option
    }

[<RequireQualifiedAccess>]
type LocalSignOutReason =
    | NoProviderSession
    | IdentityProviderUnavailable
    | IdentityProviderUntrusted

module LocalSignOutReason =
    let vocabulary =
        Vocabulary.ofUnion<LocalSignOutReason> "localSignOutReason" TokenCasing.ScreamingSnake None

[<RequireQualifiedAccess>]
type LogoutHandoff =
    | Provider of location: string
    | LocalOnly of reason: LocalSignOutReason

/// What a browser asks the person to approve, exactly as it will be sent.
[<RequireQualifiedAccess>]
type ApprovalRequest =
    | Change of OperationSubmission
    | DisclosureTrail of approvalId: System.Guid * DisclosureTrailRequest

[<RequireQualifiedAccess>]
type ApprovalStart =
    {
        Request: ApprovalRequest
        /// The language of the page, for the provider's sign-in.
        Language: string option
    }

/// Where the person signs in to approve.
[<RequireQualifiedAccess>]
type ApprovalHandoff = { Location: string }

[<RequireQualifiedAccess>]
type HostInputHeader =
    | Installation
    | Representation

module HostInputHeader =
    let name =
        function
        | HostInputHeader.Installation -> HttpNames.InstallationHeader
        | HostInputHeader.Representation -> Representation.HeaderName

    let vocabulary =
        Vocabulary.define
            "hostInputHeader"
            [ HostInputHeader.Installation; HostInputHeader.Representation ]
            name

[<RequireQualifiedAccess>]
type HeaderProblemReason =
    | Missing
    | Duplicate
    | Invalid

[<RequireQualifiedAccess>]
type BodyProblemReason =
    | NotJson
    | Bom
    | Encoding
    | Duplicate
    | Depth
    | Number
    | Unicode
    | MemberUnknown
    | MemberMissing
    | Schema

[<RequireQualifiedAccess>]
type HostInputProblem =
    | Header of HostInputHeader * HeaderProblemReason
    | Body of pointer: string * BodyProblemReason

/// A host failure reports closed protocol facts without submitted values.
type HostFailure =
    {
        Code: HostFailureCode
        Phase: ExecutionPhase option
        Problem: HostInputProblem option
    }
