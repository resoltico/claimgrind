namespace ClaimGrind.Application.Reads

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Tasks
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage

module internal Advice =
    let private history principal actor resource =
        if Access.can principal actor Capability.ReadHistoryFull resource then
            HistoryAccess.Full
        elif Access.can principal actor Capability.ReadHistory resource then
            HistoryAccess.Summary
        else
            HistoryAccess.None

    let caseRecord
        (services: ServiceContext)
        (tx: ReadTx)
        actor
        (maintenance: RegisterMaintenance)
        familySequence
        (work: CaseWorkView)
        hasPendingDueToday
        stages
        changedAt
        recordedBy
        latestPayments
        (record: StoredCase)
        =
        task {
            let! current =
                CaseFamilyAcquisition.familyForPayments
                    tx
                    record.CaseId
                    (latestPayments |> List.map PaymentEntry.id)

            let parties =
                current
                |> Option.map (fun value -> DecisionFacts.currentParties value.Facts)
                |> Option.defaultValue []

            match current, CaseRecords.current services.InstallationId parties record with
            | Some { Facts = state; Origins = origins }, Ok snapshot when
                DecisionFacts.snapshot state = Some snapshot && state.Sequence = familySequence
                ->
                let! payees =
                    PaymentStorage.payees
                        tx.Connection
                        record.CaseId
                        latestPayments
                        tx.CancellationToken

                let environment =
                    {
                        FamilyEnvironment.Requester = actor
                        RequesterPrincipal = services.Principal
                        Maintenance = maintenance.Active
                        RelatedCase = fun _ -> None
                        ReferenceOwner = fun _ -> None
                        AssigneeEligible = fun _ -> false
                    }

                let partyTasks creates binding =
                    Registry.all
                    |> List.choose (function
                        | Task.Family task when
                            task.Declaration.Target = ActSubject.Party
                            && task.Declaration.Creates = creates
                            ->
                            let offered = task.Availability environment (Some state) binding

                            if offered.Blocked.IsNone then
                                Some(TaskOffer.Available(task.Declaration.Id, binding, offered))
                            else
                                None
                        | _ -> None)

                let partyOffers = partyTasks true (Binding.PartyNew(CaseSelector.Id state.Id))

                let parties =
                    state.Parties
                    |> Map.toList
                    |> List.choose (fun (id, party) ->
                        if party.Value.Removed then
                            None
                        else
                            party.Value.Content
                            |> Option.map (fun content ->
                                (Map.find
                                    (ClaimGrind.Domain.Changes.PartKind.Party, PartyId.value id)
                                    origins)
                                    .Position,
                                {
                                    PartyId = id
                                    Revision = party.Revision
                                    Content = content
                                    Offers =
                                        partyTasks
                                            false
                                            (Binding.Party(
                                                CaseSelector.Id state.Id,
                                                id,
                                                party.Revision
                                            ))
                                }))
                    |> List.sortBy fst
                    |> List.map snd

                let! erasureReview =
                    task {
                        match actor.Actor with
                        | Some requester when
                            not maintenance.Active
                            && CaseState.lifecycle snapshot.State <> Lifecycle.Erased
                            && Access.can
                                services.Principal
                                actor
                                Capability.Steward
                                (Scope.Case state.Id)
                            ->
                            let! token =
                                CaseFamilyAcquisition.issueErasureReview
                                    tx
                                    state.Id
                                    requester.ActorId
                                    state.Sequence

                            return Some token
                        | _ -> return None
                    }

                let offers =
                    Registry.all
                    |> List.choose (function
                        | Task.Family task when List.contains task.Declaration.Id CaseAdvice.taskIds ->
                            let binding =
                                if task.Declaration.RequiresErasureReview then
                                    Binding.CaseErase(
                                        CaseSelector.Id state.Id,
                                        state.Case.Revision,
                                        ErasureReview.Token(defaultArg erasureReview "")
                                    )
                                elif
                                    TaskDeclaration.bindingShape task.Declaration =
                                        BindingShape.PaymentNew
                                then
                                    Binding.PaymentNew(CaseSelector.Id state.Id)
                                else
                                    Binding.Case(CaseSelector.Id state.Id, state.Case.Revision)
                            // Parent advice observes case eligibility. Payment-row affordances carry
                            // the additional selected payment identity before an action is emitted.
                            Some(
                                (task.Declaration, binding),
                                task.Availability environment (Some state) binding
                            )
                        | _ -> None)

                let controls =
                    offers
                    |> List.choose (fun ((declaration, binding), available) ->
                        if TaskDeclaration.bindingShape declaration = BindingShape.CasePayment then
                            None
                        elif declaration.RequiresErasureReview && erasureReview.IsNone then
                            Some(TaskOffer.Declared declaration.Id)
                        else
                            Some(TaskOffer.forBinding declaration.Id binding available))

                let offers =
                    offers
                    |> List.map (fun ((declaration, _), availability) -> declaration, availability)

                let acts =
                    offers
                    |> List.choose (fun (task, offered) ->
                        if offered.Blocked.IsNone then Some task.Id else None)

                let blocked =
                    offers
                    |> List.choose (fun (task, offered) ->
                        offered.Blocked
                        |> Option.map (fun reason ->
                            {
                                CaseTaskRefusal.Act = task.Id
                                Reason = reason
                            }))

                let recommendation = Registry.recommendation offers

                match
                    CaseAdvice.create
                        acts
                        (history services.Principal actor (Scope.Case state.Id))
                        blocked
                    |> Result.bind (CaseAdvice.withRecommendation recommendation)
                with
                | Error _ -> return Error CoreFault.StoreIntegrityError
                | Ok advice ->
                    return
                        Ok
                            {
                                Work =
                                    { work with
                                        CanUpdateSummary =
                                            CaseWorkPolicy.canEdit
                                                services.Principal
                                                actor
                                                maintenance.Active
                                                snapshot
                                        CanAssign =
                                            CaseWorkPolicy.canAssign
                                                services.Principal
                                                actor
                                                maintenance.Active
                                                snapshot
                                        CanCreateReminder =
                                            CaseWorkPolicy.canAssign
                                                services.Principal
                                                actor
                                                maintenance.Active
                                                snapshot
                                    }
                                RelatedCases = RelatedCaseLinks.empty
                                FamilySequence = familySequence
                                ErasureReviewToken = erasureReview
                                Snapshot = snapshot
                                LatestPayments = latestPayments
                                PaymentPayees = payees
                                Stages = stages
                                Disposition = None
                                NextReminders = []
                                Notes =
                                    {
                                        Items = []
                                        Count = 0L
                                        CanAdd = false
                                    }
                                Parties = parties
                                PartyOffers = partyOffers
                                ChangedAt = changedAt
                                RecordedBy = recordedBy
                                Headline = CaseHeadline.ofCase record.Snapshot.State
                                Attention =
                                    CaseAttention.at
                                        work.Basis.BusinessDate
                                        (CaseWorkReads.facts hasPendingDueToday record work)
                                Advice =
                                    advice
                                    |> CaseAdvice.withOffers controls
                                    |> CaseAdvice.duringMaintenance maintenance
                                Mine =
                                    actor.Actor
                                    |> Option.exists (fun requester ->
                                        CaseView.matches
                                            work.Basis.BusinessDate
                                            requester.ActorId
                                            CaseView.Mine
                                            (CaseWorkReads.facts hasPendingDueToday record work))
                            }
            | _ -> return Error CoreFault.StoreIntegrityError
        }

    let installationOffers principal actor =
        let hasCapability capability =
            Access.can principal actor capability Scope.Installation

        Registry.clientDeclarations
        |> List.choose (fun declaration ->
            match declaration.Creates, declaration.Target with
            | true, ActSubject.Case when
                Registry.openCase.EntryRefusal hasCapability false |> Option.isNone
                ->
                Some(InstallationOffer.Open Registry.openCase.EditableInputs)
            | true, ActSubject.People when List.forall hasCapability declaration.Capabilities ->
                Some(InstallationOffer.PeopleAct declaration.Id)
            | _ -> None)

    let actorOffers principal actor (maintenance: RegisterMaintenance) =
        if
            maintenance.Active
            || not (Access.can principal actor Capability.ManageAccess Scope.Installation)
        then
            []
        else
            Registry.clientDeclarations
            |> List.filter (fun declaration ->
                declaration.Target = ActSubject.People && not declaration.Creates)
            |> List.map _.Id

    let views principal (installation: InstallationAccessView) =
        let actor = installation.View

        [
            if Access.visibility principal installation |> Option.isSome then
                View.Cases
            if Access.can principal actor Capability.ReadAccess Scope.Installation then
                View.People
            if Access.validActor principal actor && (AccessView.inactiveRefusal actor).IsNone then
                View.Operations
        ]
