namespace ClaimGrind.Application

open System.Threading.Tasks
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Domain

/// The only code that can wrap a value for a transport. A module keeps the constructor private to
/// this file; in a namespace, `private` would admit all of ClaimGrind.Application.
///
/// The type proves that a value passed one of the functions below, not that the evidence is right:
/// `release` records the event it is given without comparing it with the value, and `releaseDigest`
/// accepts any acknowledgement task. Their callers pair value and evidence.
module DisclosureRelease =
    type Released<'value> =
        private
        | Released of 'value

        member this.Value =
            let (Released value) = this
            value

    let internal record (store: IStore) token disclosure =
        task {
            match! store.RecordDisclosure(disclosure, token) with
            | Ok() -> return Ok()
            | Error(StoreFailure.Cancelled | StoreFailure.Unavailable | StoreFailure.CommitOutcomeUnknown) ->
                return Error CoreFault.StoreUnavailable
            | Error failure -> return Error(QueryResults.fault failure)
        }

    let private needsEvidence =
        function
        | Refusal.AttachmentDuplicate _ -> true
        | Refusal.RevisionConflict conflict -> conflict.Changes.IsSome || conflict.ReadCaseId.IsSome
        | Refusal.InvalidInput _
        | Refusal.Case _
        | Refusal.Reminder _
        | Refusal.People _
        | Refusal.Access _
        | Refusal.OperationIdOutOfWindow _
        | Refusal.OperationClockUnavailable _
        | Refusal.IdempotencyConflict
        | Refusal.AttachmentCapacityReached
        | Refusal.AttachmentPreviewUnavailable
        | Refusal.NoChanges
        | Refusal.InvalidCursor
        | Refusal.TraversalChanged
        | Refusal.DisclosureDateRange
        | Refusal.CaseDateRange _
        | Refusal.RegisterMaintenance
        | Refusal.ApprovalRequired -> false

    let internal safeOutcome =
        function
        | Outcome.Rejected refusal when not (needsEvidence refusal) ->
            Released(Outcome.Rejected refusal)
        | Outcome.Failed fault -> Released(Outcome.Failed fault)
        | _ -> Released(Outcome.Failed CoreFault.StoreIntegrityError)

    let internal release
        (services: ServiceContext)
        token
        (outcome, evidence: DisclosureEvent option)
        =
        task {
            match outcome, evidence with
            | Outcome.Succeeded _, Some event when event.Outcome <> DisclosureOutcome.Succeeded ->
                return Released(Outcome.Failed CoreFault.StoreIntegrityError)
            | Outcome.Rejected refusal, Some event when
                needsEvidence refusal && event.Outcome <> DisclosureOutcome.Succeeded
                ->
                return safeOutcome outcome
            | _, Some event ->
                match! record services.Store token event with
                | Ok() -> return Released outcome
                | Error fault -> return Released(Outcome.Failed fault)
            | _, None -> return safeOutcome outcome
        }

    let internal content (Released outcome) =
        Outcome.fold (Released >> Outcome.Succeeded) Outcome.Rejected Outcome.Failed outcome

    let internal lookup id (Released outcome) =
        Released
            {
                OperationReply.OperationId = id
                Outcome = outcome
            }

    let internal preview id (Released outcome) =
        Released
            {
                PreviewReply.OperationId = id
                Outcome = outcome
            }

    let internal execute id (Released outcome) =
        Released
            {
                ExecuteReply.OperationId = id
                Outcome = outcome
            }

    let internal safeExecute =
        function
        | ExecuteResult.Failed fault -> Released(ExecuteResult.Failed fault)
        | ExecuteResult.Rejected refusal when not (needsEvidence refusal) ->
            Released(ExecuteResult.Rejected refusal)
        | ExecuteResult.ReceiptUnavailable -> Released ExecuteResult.ReceiptUnavailable
        | ExecuteResult.OutcomeUnknown -> Released ExecuteResult.OutcomeUnknown
        | ExecuteResult.CommittedUnanchored -> Released ExecuteResult.CommittedUnanchored
        | _ -> Released(ExecuteResult.Failed CoreFault.StoreIntegrityError)

    let internal executeReceipt replayed (Released outcome) =
        match outcome with
        | Outcome.Succeeded receipt when replayed -> Released(ExecuteResult.AlreadyAccepted receipt)
        | Outcome.Succeeded receipt -> Released(ExecuteResult.Accepted receipt)
        | Outcome.Rejected _
        | Outcome.Failed _ -> Released ExecuteResult.ReceiptUnavailable

    let internal executeRefusal (Released outcome: Released<Outcome<unit>>) =
        match outcome with
        | Outcome.Rejected refusal -> Released(ExecuteResult.Rejected refusal)
        | Outcome.Failed fault -> Released(ExecuteResult.Failed fault)
        | Outcome.Succeeded _ -> Released(ExecuteResult.Failed CoreFault.StoreIntegrityError)

    let internal safeContext (outcome: Outcome<ContextReply>) =
        match outcome with
        | Outcome.Succeeded reply ->
            match reply.Requester with
            | RequesterState.NotRegistered _
            | RequesterState.AccessPending _
            | RequesterState.FormerIdentity
            | RequesterState.SignInRequired
            | RequesterState.SecondFactorRequired -> Released outcome
            | RequesterState.Active _
            | RequesterState.NoRoles _
            | RequesterState.Disabled _ -> safeOutcome outcome
        | _ -> safeOutcome outcome

    let internal safeTermination =
        function
        | SessionTerminationResult.Failed fault -> Released(SessionTerminationResult.Failed fault)
        | SessionTerminationResult.Rejected refusal when not (needsEvidence refusal) ->
            Released(SessionTerminationResult.Rejected refusal)
        | SessionTerminationResult.RetirementConfirmed ->
            Released SessionTerminationResult.RetirementConfirmed
        | SessionTerminationResult.OutcomeUnknown ->
            Released SessionTerminationResult.OutcomeUnknown
        | _ -> Released(SessionTerminationResult.Failed CoreFault.StoreIntegrityError)

    let internal bootstrapTermination (value: SessionTermination) =
        if value.Self then
            Released(SessionTerminationResult.Succeeded value)
        else
            Released(SessionTerminationResult.Failed CoreFault.StoreIntegrityError)

    let internal termination (Released outcome) =
        match outcome with
        | Outcome.Succeeded value -> Released(SessionTerminationResult.Succeeded value)
        | _ -> Released SessionTerminationResult.OutcomeUnknown

    /// The digest is the one value released on an acknowledgement, so no other type is accepted.
    let internal releaseDigest
        (acknowledge: Task<bool>)
        (candidate: EmailAddress * Map<DigestCountKind, int64>)
        =
        task {
            let! acknowledged = acknowledge
            return if acknowledged then Some(Released candidate) else None
        }

/// A value that passed `DisclosureRelease`, under the name that transports use.
type Released<'value> = DisclosureRelease.Released<'value>
