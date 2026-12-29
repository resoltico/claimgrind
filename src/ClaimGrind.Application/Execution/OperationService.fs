namespace ClaimGrind.Application.Execution

open System
open System.Threading
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Inputs
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Storage

/// Delivery wrappers bind the shared engine to one authorized store snapshot or write transaction.
module internal OperationService =
    let private mutationFailure =
        function
        | StoreFailure.Cancelled -> ExecuteResult.Failed CoreFault.StoreUnavailable
        | StoreFailure.CommitOutcomeUnknown -> ExecuteResult.OutcomeUnknown
        | StoreFailure.CommittedUnanchored -> ExecuteResult.CommittedUnanchored
        | failure -> ExecuteResult.Failed(QueryResults.fault failure)

    let private context (services: ServiceContext) (tx: ReadTx) commit =
        task {
            let! maintenance = RegisterReads.maintenance tx ()
            let! frontier = RegisterReads.expiredBefore tx ()

            return
                {
                    DecisionContext.BusinessDate = Some(services.Calendar.DateAt tx.ObservedAt)
                    ObservedAt = tx.ObservedAt
                    Principal = services.Principal
                    Access = AccessView.empty
                    Maintenance = maintenance.Active
                    Lifetime =
                        if commit then
                            DecisionLifetime.Execution frontier
                        else
                            DecisionLifetime.Preview frontier
                }
        }

    let private replayReceipt (services: ServiceContext) (tx: ReadTx) record =
        task {
            let! access = ExecutionEnvironment.requester tx services.Principal

            let! receipt =
                ReceiptReads.read
                    (ServiceContext.basis services tx.ObservedAt)
                    services.Principal
                    access
                    tx
                    record

            return
                match DisclosureReads.receiptTarget record.Changes.Head with
                | Some(caseId, attachment) ->
                    DisclosureReads.capturedCaseRead
                        services.Principal
                        access
                        DisclosureKind.OperationPreview
                        caseId
                        attachment
                        receipt
                | None -> receipt, None
        }

    let private explainRefusal services (tx: ReadTx) binding refusal =
        task {
            match refusal with
            | Refusal.RevisionConflict _ ->
                let selected =
                    match binding with
                    | Binding.Case(target, expected)

                    | Binding.CaseErase(target, expected, _) ->
                        Some(target, ChangeEntity.Case, expected)
                    | Binding.Work(target, expected) -> Some(target, ChangeEntity.Work, expected)
                    | Binding.Reminder(target, id, expected) ->
                        Some(target, ChangeEntity.Reminder id, expected)
                    | Binding.Party(target, id, expected) ->
                        Some(target, ChangeEntity.Party id, expected)
                    | _ -> None

                match selected with
                | None -> return Error CoreFault.StoreIntegrityError, None
                | Some(target, entity, expected) ->
                    let! current = CaseReadContext.load services tx target

                    let! explained =
                        ConflictReads.refusal
                            services
                            tx
                            current.Actor
                            current.Case
                            entity
                            (Revision.value expected)
                            refusal

                    match explained, current.Case with
                    | Ok(Refusal.RevisionConflict conflict), Some record when
                        conflict.Changes.IsSome || conflict.ReadCaseId.IsSome
                        ->
                        let result, event =
                            DisclosureReads.capturedCaseRead
                                services.Principal
                                current.Actor
                                DisclosureKind.RevisionConflict
                                record.CaseId
                                None
                                explained

                        let event =
                            match conflict.Changes with
                            | Some(ConflictChanges.Page page) ->
                                event
                                |> Option.map (fun event ->
                                    { event with
                                        Page = Some(DisclosureReads.rows page.Entries)
                                    })
                            | _ -> event

                        return result, event
                    | _ -> return explained, None
            | _ -> return Ok refusal, None
        }

    let private requesterId plan =
        match plan.Frame.Header.Authority with
        | Authority.Actor id -> ActorId.value id
        | Authority.Operator -> invalidOp "A command of the host has no requester."

    /// Refuses a plan that lacks the approval it needs. The fingerprint is computed from the request
    /// that the plan records, never taken from the caller.
    let private approved (services: ServiceContext) (tx: WriteTx) operation binding inputs plan =
        if not plan.Frame.Declaration.RequiresApproval then
            Ok plan
        else
            let fingerprint =
                ApprovalFingerprint.ofRequest
                    services.InstallationId
                    services.Principal
                    operation
                    plan.Frame.Declaration.Id
                    binding
                    inputs

            let refuse problem =
                Error(ExecutionStop.Unapproved(requesterId plan, problem))

            match services.Approval with
            | PresentedApproval.Missing -> refuse None
            | PresentedApproval.Unusable problem -> refuse (Some problem)
            | PresentedApproval.Verified approval ->
                match Approvals.problem services.Principal tx.ObservedAt fingerprint approval with
                | None -> Ok plan
                | problem -> refuse problem

    /// The only source of a plan that can be committed. The approval is checked last: a repeated
    /// request needs none, and a request refused for another reason never asks for one.
    let private decide services (tx: WriteTx) selected operation binding inputs verified =
        task {
            let! decisionContext = context services tx true

            let! plan =
                task {
                    match!
                        Engine.prepare
                            tx
                            tx.Head
                            decisionContext
                            selected
                            operation
                            binding
                            inputs
                            verified
                    with
                    | Ok(PreparedDecision.Opening(frame, facts)) ->
                        return! Engine.acceptOpening tx frame facts
                    | Ok(PreparedDecision.Ordinary(plan, _)) -> return Ok plan
                    | Error stop -> return Error stop
                }

            return plan |> Result.bind (approved services tx operation binding inputs)
        }

    let private inTransaction
        (services: ServiceContext)
        (tx: WriteTx)
        selected
        operation
        binding
        inputs
        =
        task {
            let! proposed = decide services tx selected operation binding inputs None

            match proposed with
            | Error(ExecutionStop.Refused refusal) -> return Verdict.Refuse refusal
            | Error(ExecutionStop.Unapproved _) -> return Verdict.Refuse Refusal.ApprovalRequired
            | Error(ExecutionStop.Failed fault) -> return Verdict.Fail fault
            | Error(ExecutionStop.AlreadyAccepted record) ->
                let! receipt, _ = replayReceipt services tx record
                return receipt |> Result.map Verdict.Replay |> Result.defaultWith Verdict.Fail
            | Ok plan ->
                let! accepted = Engine.commit tx plan

                match accepted with
                | Error fault -> return Verdict.Fail fault
                | Ok record ->
                    let! receipt =
                        ReceiptReads.read
                            (ServiceContext.basis services tx.ObservedAt)
                            services.Principal
                            plan.Frame.Requester
                            tx
                            record

                    return receipt |> Result.map Verdict.Proceed |> Result.defaultWith Verdict.Fail
        }

    let private duplicateReview tx (plan: DecisionPlan) =
        match plan.Changes with
        | [ {
                Aggregate = AggregateReference.Family caseId
                Value = PartValue.Attachment(AttachmentEffect.Added(true, Some descriptor))
            } ] -> AttachmentStorage.findMetadataMatch tx caseId descriptor.Intent
        | _ -> System.Threading.Tasks.Task.FromResult None

    let private inSnapshot
        (services: ServiceContext)
        (tx: ReadTx)
        selected
        operation
        binding
        inputs
        attachmentNameChange
        =
        task {
            let! decisionContext = context services tx false
            let! head = OperationStorage.position tx.Connection tx.CancellationToken

            let! proposed =
                Engine.prepare tx head decisionContext selected operation binding inputs None

            match proposed with
            | Error(ExecutionStop.Refused refusal) ->
                let! explained, disclosure = explainRefusal services tx binding refusal

                return
                    (explained |> Result.map Outcome.Rejected |> Result.defaultWith Outcome.Failed),
                    disclosure
            | Error(ExecutionStop.Unapproved _) ->
                return Outcome.Rejected Refusal.ApprovalRequired, None
            | Error(ExecutionStop.Failed fault) -> return Outcome.Failed fault, None
            | Error(ExecutionStop.AlreadyAccepted record) ->
                let! receipt, disclosure = replayReceipt services tx record

                return
                    (receipt
                     |> Result.map (Previewed.AlreadyAccepted >> Outcome.Succeeded)
                     |> Result.defaultWith Outcome.Failed),
                    disclosure
            | Ok(PreparedDecision.Opening(frame, facts)) ->
                return
                    Outcome.Succeeded(
                        Previewed.Reviewed
                            {
                                OperationReview.Task = frame.Declaration.Id
                                Target = ReviewTarget.Opening
                                References = { Actors = []; Cases = [] }
                                Binding = frame.Binding
                                Changes = []
                                Opening = Some(Registry.openCase.Preview facts)
                                ReviewFacts = Registry.openingReviewFacts facts
                                ChangesOwnSignInIdentity = false
                                PaymentPayees = []
                                PaymentCurrencyMismatch = None
                                AttachmentNameChange = None
                                PeopleAccess = None
                                Context = ServiceContext.runtime services tx.ObservedAt
                            }
                    ),
                    None
            | Ok(PreparedDecision.Ordinary(plan, descriptions)) ->
                let! duplicate = duplicateReview tx plan

                match duplicate with
                | Some(RetainedAttachmentMetadataMatch id) ->
                    match plan.Changes.Head.Aggregate with
                    | AggregateReference.Family caseId ->
                        let _, evidence =
                            DisclosureReads.capturedCaseRead
                                services.Principal
                                plan.Frame.Requester
                                DisclosureKind.OperationPreview
                                caseId
                                (Some id)
                                (Ok())

                        return Outcome.Rejected(Refusal.AttachmentDuplicate id), evidence
                    | _ -> return Outcome.Failed CoreFault.StoreIntegrityError, None
                | None ->
                    let target =
                        match plan.Before, plan.After with
                        | _, AggregateState.Family(Some family) ->
                            ReviewTarget.Case(family.Id, family.Reference)
                        | AggregateState.Person before, AggregateState.Person _ ->
                            ReviewTarget.Person(
                                before
                                |> Option.map (fun person -> Actor.currentReference person.Actor)
                            )
                        | _ -> invalidOp "An admitted decision has no resulting aggregate."

                    let targets =
                        descriptions
                        |> List.collect (fun part ->
                            match part.Description with
                            | ClaimGrind.Domain.Changes.PartDescription.Link link ->
                                [ link.Before; link.After ] |> List.choose (Option.map _.Target)
                            | _ -> [])
                        |> List.distinct

                    let! visible = CaseLinkStorage.visibleTargets tx services.Principal targets

                    let descriptions =
                        descriptions
                        |> List.filter (fun part ->
                            match part.Description with
                            | ClaimGrind.Domain.Changes.PartDescription.Link link ->
                                [ link.Before; link.After ]
                                |> List.choose id
                                |> List.forall (fun content -> Set.contains content.Target visible)
                            | _ -> true)

                    let! references =
                        ChangeReferenceReads.read tx plan.Changes.Head.Aggregate descriptions

                    let! payees =
                        match target with
                        | ReviewTarget.Case(id, _) ->
                            let payments =
                                descriptions
                                |> List.choose (fun part ->
                                    match part.Description with
                                    | PartDescription.Payment description -> description.Entry
                                    | _ -> None)

                            PaymentStorage.payees tx.Connection id payments tx.CancellationToken
                        | _ -> System.Threading.Tasks.Task.FromResult []

                    let paymentCurrencyMismatch =
                        match plan.After with
                        | AggregateState.Family(Some family) ->
                            family.Case.Value.Content
                            |> Option.bind (fun case ->
                                descriptions
                                |> List.tryPick (fun part ->
                                    match part.Description with
                                    | PartDescription.Payment payment when
                                        (payment.Removed |> Option.bind _.After) = Some false
                                        ->
                                        payment.Entry
                                        |> Option.bind (fun entry ->
                                            FinancialPosition.paymentCurrencyMismatch
                                                (PaymentEntry.money entry |> Money.currencyValue)
                                                case.Finance)
                                    | _ -> None))
                        | _ -> None

                    let peopleAccess =
                        match plan.Before, plan.After with
                        | AggregateState.Person before, AggregateState.Person after ->
                            let proposed = after |> Option.map Person.access

                            let assignments =
                                descriptions
                                |> List.collect (fun part ->
                                    match part.Description with
                                    | PartDescription.Person person -> person.Grants
                                    | _ -> [])

                            Some
                                {
                                    AssignmentChanged =
                                        if assignments.IsEmpty then
                                            None
                                        else
                                            Some(
                                                assignments
                                                |> List.exists (fun grant ->
                                                    grant.Before <> grant.After)
                                            )
                                    Capabilities =
                                        Access.review
                                            (before |> Option.map Person.access)
                                            proposed
                                            (assignments |> List.map _.Grant)
                                    RestrictedGrants =
                                        proposed
                                        |> Option.toList
                                        |> List.collect (fun actor ->
                                            let kind, _, _ = PrincipalKey.parts actor.Principal

                                            assignments
                                            |> List.filter _.After
                                            |> List.map _.Grant
                                            |> GrantRestriction.forGrants kind)
                                }
                        | _ -> None

                    let changesOwnSignInIdentity =
                        plan.Frame.Requester.Actor
                        |> Option.exists (fun actor ->
                            descriptions
                            |> List.exists (fun part ->
                                match part.Description with
                                | ClaimGrind.Domain.Changes.PartDescription.Person description ->
                                    part.PartId = ActorId.value actor.ActorId
                                    && ClaimGrind.Domain.Changes
                                        .PersonDescription.changesSignInIdentity
                                        description
                                | _ -> false))

                    return
                        Outcome.Succeeded(
                            Previewed.Reviewed
                                {
                                    OperationReview.Task = plan.Frame.Declaration.Id
                                    Target = target
                                    References = references
                                    Binding =
                                        match binding with
                                        | Binding.CaseErase(_, _, ErasureReview.Token token) ->
                                            match plan.Frame.Binding with
                                            | Binding.CaseErase(target, revision, _) ->
                                                Binding.CaseErase(
                                                    target,
                                                    revision,
                                                    ErasureReview.Token token
                                                )
                                            | _ -> invalidOp "Reviewed erasure lost its binding."
                                        | _ -> plan.Frame.Binding
                                    Changes = descriptions
                                    Opening = None
                                    ReviewFacts =
                                        Registry.reviewFacts plan.Frame.Declaration.Id descriptions
                                    ChangesOwnSignInIdentity = changesOwnSignInIdentity
                                    PaymentPayees = payees
                                    PaymentCurrencyMismatch = paymentCurrencyMismatch
                                    AttachmentNameChange = attachmentNameChange
                                    PeopleAccess = peopleAccess
                                    Context = ServiceContext.runtime services tx.ObservedAt
                                }
                        ),
                        None
        }

    let private identified (submission: OperationSubmission) =
        match
            OperationId.create submission.OperationId,
            ClaimGrind.Domain.Tasks.Registry.find submission.Task,
            submission.Operation
        with
        | _, _, Error refusal -> Error refusal
        | Some operation, Some selected, Ok input when
            (Task.declaration selected).Exposure = TaskExposure.Client
            ->
            Ok(selected, operation, input)
        | None, _, _ ->
            Error(Refusal.invalidInput (InputTarget.OperationId, Violation.OperationIdRequired))
        | _ -> Error(Refusal.Access AccessRefusal.ResourceUnavailable)

    let private admitted submission =
        // Check delivery framing here. The task admits authored values in the decision snapshot.
        match OperationSubmission.deliverySyntax submission with
        | Some issues -> Error(Refusal.InvalidInput issues)
        | None -> identified submission

    let private uploadRequired =
        Refusal.invalidInput (InputTarget.AttachmentDigest, Violation.AttachmentPayloadRequired)

    let private canonical selected (input: SubmittedOperation) =
        match (Task.declaration selected).Execution with
        | TaskExecution.Structured -> Ok(input, None)
        | TaskExecution.AttachmentUpload ->
            AttachmentInputs.intent input.Inputs
            |> Result.map (fun intent ->
                { input with
                    Inputs = AttachmentInputs.canonicalInputs input.Inputs intent
                },
                Some intent)

    let attachmentUploadIntent submission =
        // Inspect the typed length before generic input diagnostics can erase its admission kind.
        match identified submission with
        | Ok(selected, _, input) when
            (Task.declaration selected).Execution = TaskExecution.AttachmentUpload
            ->
            match AttachmentInputs.declaredLength input.Inputs with
            | Error problem -> Error problem
            | Ok _ ->
                AttachmentInputs.intent input.Inputs
                |> Result.mapError (fun _ -> AttachmentInputs.AttachmentLengthProblem.Invalid)
        | _ -> Error AttachmentInputs.AttachmentLengthProblem.Invalid

    let private settle (services: ServiceContext) token selected operation binding inputs verified =
        task {
            // The transaction may run again, so what its last run observed is reported after it ends.
            let observed = ref None

            let observe event requester problem =
                observed.Value <-
                    Some(
                        event,
                        SecurityEventDetail.Approval(
                            ApprovedRequest.Change(
                                OperationId.value operation,
                                (Task.declaration selected).Id
                            ),
                            requester,
                            problem
                        )
                    )

            let! result =
                services.Store.Write
                    {
                        RequiresEncryption = true
                        Requester = services.RequesterResolved
                        CancellationToken = token
                        Work =
                            fun tx ->
                                task {
                                    observed.Value <- None

                                    match!
                                        decide
                                            services
                                            tx
                                            selected
                                            operation
                                            binding
                                            inputs
                                            verified
                                    with
                                    | Error(ExecutionStop.Refused refusal) ->
                                        return Verdict.Refuse refusal
                                    | Error(ExecutionStop.Unapproved(requester, problem)) ->
                                        if problem.IsSome then
                                            observe SecurityEvent.ApprovalRefused requester problem

                                        return Verdict.Refuse Refusal.ApprovalRequired
                                    | Error(ExecutionStop.Failed fault) -> return Verdict.Fail fault
                                    | Error(ExecutionStop.AlreadyAccepted _) ->
                                        return Verdict.Replay()
                                    | Ok plan ->
                                        match! Engine.commit tx plan with
                                        | Ok _ ->
                                            if plan.Frame.Declaration.RequiresApproval then
                                                observe
                                                    SecurityEvent.ApprovalUsed
                                                    (requesterId plan)
                                                    None

                                            return Verdict.Proceed()
                                        | Error fault -> return Verdict.Fail fault
                                }
                    }

            match result, observed.Value with
            | Ok _, Some(event, detail) -> SecurityEvents.reportWith event [ detail ]
            | _ -> ()

            return result
        }

    let private releaseReceipt (services: ServiceContext) operation replayed token =
        task {
            let! result =
                services.Store.Read
                    {
                        Requester = services.RequesterResolved
                        CancellationToken = token
                        Work =
                            fun tx ->
                                task {
                                    let! access =
                                        ExecutionEnvironment.requester tx services.Principal

                                    let! entry =
                                        OperationStorage.find
                                            tx.Connection
                                            tx.Cipher
                                            operation
                                            tx.CancellationToken

                                    match access.Actor, entry with
                                    | Some requester, Some record when
                                        Access.validActor services.Principal access
                                        && (record.Root.Header.Authority =
                                                Authority.Actor requester.ActorId
                                            || Engine.canObserve
                                                services.Principal
                                                access
                                                record.Changes.Head.Aggregate)
                                        ->
                                        let! receipt =
                                            ReceiptReads.read
                                                (ServiceContext.basis services tx.ObservedAt)
                                                services.Principal
                                                access
                                                tx
                                                record

                                        let caseId, attachment =
                                            DisclosureReads.receiptTarget record.Changes.Head
                                            |> Option.map (fun (id, attachment) ->
                                                Some id, attachment)
                                            |> Option.defaultValue (None, None)

                                        return
                                            DisclosureReads.observe
                                                services.Principal
                                                access
                                                DisclosureKind.OperationReceipt
                                                caseId
                                                attachment
                                                (Outcome.ofResult receipt)
                                    | _ ->
                                        return
                                            QueryResults.unavailable,
                                            DisclosureReads.refused
                                                services.Principal
                                                access
                                                DisclosureKind.OperationReceipt
                                }
                    }

            let! released = DisclosureReads.complete services token result
            return DisclosureRelease.executeReceipt replayed released
        }

    let private releaseRefusal (services: ServiceContext) observe token =
        task {
            let! result =
                services.Store.Read
                    {
                        Requester = services.RequesterResolved
                        CancellationToken = token
                        Work = observe
                    }

            let! released = DisclosureReads.complete services token result
            return DisclosureRelease.executeRefusal released
        }

    let private observeConflict services binding refusal tx =
        task {
            let! explained, disclosure = explainRefusal services tx binding refusal

            return
                explained |> Result.map Outcome.Rejected |> Result.defaultWith Outcome.Failed,
                disclosure
        }

    let private observeDuplicate services selected operation binding inputs verified id tx =
        task {
            let! decisionContext = context services tx true
            let! head = OperationStorage.position tx.Connection tx.CancellationToken

            let! decision =
                Engine.prepare tx head decisionContext selected operation binding inputs verified

            match binding, decision with
            | Binding.AttachmentNew target,
              Error(ExecutionStop.Refused(Refusal.AttachmentDuplicate current)) when current = id ->
                let! subject = CaseReadContext.load services tx target

                match subject.Case with
                | Some record ->
                    let _, evidence =
                        DisclosureReads.capturedCaseRead
                            services.Principal
                            subject.Actor
                            DisclosureKind.OperationReceipt
                            record.CaseId
                            (Some id)
                            (Ok())

                    return Outcome.Rejected(Refusal.AttachmentDuplicate id), evidence
                | None -> return Outcome.Failed CoreFault.StoreIntegrityError, None
            | _ ->
                let! access = ExecutionEnvironment.requester tx services.Principal

                return
                    QueryResults.unavailable,
                    DisclosureReads.refused
                        services.Principal
                        access
                        DisclosureKind.OperationReceipt
        }

    let private execute
        (services: ServiceContext)
        (submission: OperationSubmission)
        (payload: ReadOnlyMemory<byte> option)
        (ct: CancellationToken)
        =
        task {
            let! outcome =
                task {
                    if ct.IsCancellationRequested then
                        return
                            DisclosureRelease.safeExecute (
                                ExecuteResult.Failed CoreFault.StoreUnavailable
                            )
                    else
                        let prepared =
                            admitted submission
                            |> Result.bind (fun (selected, operation, input) ->
                                canonical selected input
                                |> Result.bind (fun (input, intent) ->
                                    match intent, payload with
                                    | None, None -> Ok(selected, operation, input, None)
                                    | Some intent, Some payload ->
                                        VerifiedAttachment.verify intent payload
                                        |> Option.map (fun verified ->
                                            Ok(
                                                selected,
                                                operation,
                                                input,
                                                Some
                                                    {
                                                        Verified = verified
                                                        PreviewCandidate =
                                                            AttachmentPreviewProfile.eligible
                                                                verified
                                                        KeyedDigest =
                                                            services.Store.KeyAttachment verified
                                                    }
                                            ))
                                        |> Option.defaultValue (
                                            Error(
                                                Refusal.invalidInput (
                                                    InputTarget.AttachmentDigest,
                                                    Violation.AttachmentPayloadMismatch
                                                )
                                            )
                                        )
                                    | _ -> Error uploadRequired))

                        match prepared with
                        | Error refusal ->
                            match! RequestRefusals.write services ct refusal with
                            | Ok(Verdict.Refuse refusal) ->
                                return
                                    DisclosureRelease.safeExecute (ExecuteResult.Rejected refusal)
                            | Ok(Verdict.Fail fault) ->
                                return DisclosureRelease.safeExecute (ExecuteResult.Failed fault)
                            | Ok _ ->
                                return
                                    DisclosureRelease.safeExecute (
                                        ExecuteResult.Failed CoreFault.StoreIntegrityError
                                    )
                            | Error failure ->
                                return DisclosureRelease.safeExecute (mutationFailure failure)
                        | Ok(selected, operation, input, verified) ->
                            match!
                                settle
                                    services
                                    ct
                                    selected
                                    operation
                                    input.Binding
                                    input.Inputs
                                    verified
                            with
                            | Ok(Verdict.Proceed()) ->
                                return! releaseReceipt services operation false ct
                            | Ok(Verdict.Replay()) ->
                                return! releaseReceipt services operation true ct
                            | Ok(Verdict.Refuse(Refusal.RevisionConflict _ as refusal)) ->
                                return!
                                    releaseRefusal
                                        services
                                        (observeConflict services input.Binding refusal)
                                        ct
                            | Ok(Verdict.Refuse(Refusal.AttachmentDuplicate id)) ->
                                return!
                                    releaseRefusal
                                        services
                                        (observeDuplicate
                                            services
                                            selected
                                            operation
                                            input.Binding
                                            input.Inputs
                                            verified
                                            id)
                                        ct
                            | Ok(Verdict.Refuse refusal) ->
                                return
                                    DisclosureRelease.safeExecute (ExecuteResult.Rejected refusal)
                            | Ok(Verdict.Fail fault) ->
                                return DisclosureRelease.safeExecute (ExecuteResult.Failed fault)
                            | Error failure ->
                                return DisclosureRelease.safeExecute (mutationFailure failure)
                }

            return DisclosureRelease.execute submission.OperationId outcome
        }

    let executeSubmission services submission ct = execute services submission None ct

    let executeAttachmentUpload services submission bytes ct =
        execute services submission (Some bytes) ct

    let private previewObservation services tx selected operation binding inputs nameChange =
        task {
            let! outcome, earlier =
                inSnapshot services tx selected operation binding inputs nameChange

            match earlier with
            | Some _ -> return outcome, earlier
            | None ->
                let! access = ExecutionEnvironment.requester tx services.Principal

                let subject =
                    match outcome with
                    | Outcome.Succeeded(Previewed.Reviewed { Target = ReviewTarget.Case(id, _) }) ->
                        Some id
                    | _ -> None

                return
                    DisclosureReads.observe
                        services.Principal
                        access
                        DisclosureKind.OperationPreview
                        subject
                        None
                        outcome
        }

    let previewSubmission
        (services: ServiceContext)
        (submission: OperationSubmission)
        (ct: CancellationToken)
        =
        task {
            let! outcome =
                task {
                    if ct.IsCancellationRequested then
                        return
                            DisclosureRelease.safeOutcome (
                                Outcome.Failed CoreFault.StoreUnavailable
                            )
                    else
                        let prepared =
                            admitted submission
                            |> Result.bind (fun (selected, operation, input) ->
                                canonical selected input
                                |> Result.map (fun (canonical, intent) ->
                                    selected,
                                    operation,
                                    canonical,
                                    (intent
                                     |> Option.bind (AttachmentInputs.nameChange input.Inputs))))

                        match prepared with
                        | Error refusal -> return! RequestRefusals.protectedRead services ct refusal
                        | Ok(selected, operation, input, nameChange) ->
                            let! result =
                                services.Store.Read
                                    {
                                        Requester = services.RequesterResolved
                                        CancellationToken = ct
                                        Work =
                                            fun tx ->
                                                previewObservation
                                                    services
                                                    tx
                                                    selected
                                                    operation
                                                    input.Binding
                                                    input.Inputs
                                                    nameChange
                                    }

                            return! DisclosureReads.complete services ct result
                }

            return DisclosureRelease.preview submission.OperationId outcome
        }

    let private initialOwnerInput (services: ServiceContext) (profile: ActorProfileInput) roles =
        let kind, issuer, subject = PrincipalKey.parts services.Principal

        let text input value =
            TaskInputId.Target input, InputValue.Text value

        let values =
            [
                text InputTarget.PrincipalKind (Vocabulary.token PrincipalKind.vocabulary kind)
                text InputTarget.PrincipalIssuer issuer
                text InputTarget.PrincipalSubject subject
                text InputTarget.ProfileDisplayName profile.DisplayName
                match profile.Contact with
                | Some contact -> text InputTarget.ProfileContact contact
                | None -> ()
            ]
            |> Map.ofList

        let grants =
            roles
            |> List.map (fun role ->
                Map.ofList
                    [
                        text InputTarget.Role (Role.token role)
                        TaskInputId.Scope, InputValue.GrantScope GrantTarget.Installation
                    ])

        InputMap.create values (Map.ofList [ TaskCollectionId.PeopleGrants, grants ])

    let internal provisionOwnerInTransaction services tx operationId profile roles =
        task {
            match OperationId.create operationId, initialOwnerInput services profile roles with
            | None, _ ->
                return
                    Verdict.Refuse(
                        Refusal.invalidInput (
                            InputTarget.OperationId,
                            Violation.OperationIdRequired
                        )
                    )
            | _, None ->
                return
                    Verdict.Refuse(
                        Refusal.invalidInput (
                            InputTarget.Grants,
                            Violation.GrantCountRange PeopleAdmission.MaximumGrants
                        )
                    )
            | Some operation, Some inputs ->
                let selected = ClaimGrind.Domain.Tasks.Registry.provisionOwner

                return!
                    inTransaction
                        services
                        tx
                        selected
                        operation
                        (Binding.PeopleNew Revision.zero)
                        inputs
        }

    let internal provisionOwner services operationId profile roles token =
        services.Store.Write
            {
                WriteOperation.RequiresEncryption = true
                Requester = services.RequesterResolved
                CancellationToken = token
                Work = fun tx -> provisionOwnerInTransaction services tx operationId profile roles
            }

    let internal recoverOwnerInTransaction (services: ServiceContext) tx operation binding name =
        let _, issuer, subject = PrincipalKey.parts services.Principal

        let values =
            [
                TaskInputId.Target InputTarget.PrincipalIssuer, InputValue.Text issuer
                TaskInputId.Target InputTarget.PrincipalSubject, InputValue.Text subject
                match name with
                | Some name ->
                    TaskInputId.Target InputTarget.ProfileDisplayName, InputValue.Text name
                | None -> ()
            ]
            |> Map.ofList

        let inputs = InputMap.create values Map.empty |> Option.get

        inTransaction
            services
            tx
            ClaimGrind.Domain.Tasks.Registry.recoverOwner
            operation
            binding
            inputs

    let internal endAccessInTransaction (services: ServiceContext) tx operation binding =
        inTransaction
            services
            tx
            ClaimGrind.Domain.Tasks.Registry.endAccess
            operation
            binding
            InputMap.empty
