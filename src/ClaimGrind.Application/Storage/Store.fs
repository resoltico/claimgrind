namespace ClaimGrind.Application.Storage

open ClaimGrind.Application.Reads

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open System
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

[<NoEquality; NoComparison>]
type internal ReadOperation<'result> =
    {
        Work: ReadTx -> Task<'result>
        /// Receives the requester's actor once the snapshot resolves it.
        Requester: ActorId -> unit
        CancellationToken: CancellationToken
    }

[<NoEquality; NoComparison>]
type internal WriteOperation<'result> =
    {
        Work: WriteTx -> Task<Verdict<'result>>
        RequiresEncryption: bool
        /// Receives the requester's actor once the snapshot resolves it.
        Requester: ActorId -> unit
        CancellationToken: CancellationToken
    }

/// Read-only requester status in one snapshot.
[<NoEquality; NoComparison>]
type internal ContextQuery =
    {
        Principal: PrincipalKey
        Credential: (PrincipalKey * VerifiedCredential) option
        /// Receives the actor currently bound to the principal.
        Requester: ActorId -> unit
        CancellationToken: CancellationToken
    }

type internal ContextFacts =
    {
        Facts: GlobalReadFacts
        Association: PrincipalAssociation
        RequestPending: bool
        CredentialUsable: bool
        CredentialRetryAt: DateTimeOffset option
        AuthorityVersion: int64
        TerminationCutoff: DateTimeOffset option
        ObservedAt: DateTimeOffset
    }

type internal IStore =
    /// Uses the live installation equality key without a transaction or encryption reservation.
    abstract KeyAttachment: VerifiedAttachment -> byte array
    abstract Context: ContextQuery -> Task<Result<ContextFacts, StoreFailure>>
    abstract Read: ReadOperation<'result> -> Task<Result<'result, StoreFailure>>

    abstract RecordDisclosure:
        DisclosureEvent * CancellationToken -> Task<Result<unit, StoreFailure>>

    abstract Write: WriteOperation<'result> -> Task<Result<Verdict<'result>, StoreFailure>>
