namespace ClaimGrind.Application.Execution

open System
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Tasks
open ClaimGrind.RecordFormat

[<RequireQualifiedAccess>]
type internal FoldProblem =
    | Link
    | Identity
    | Task
    | Executor of ExecutorIssue
    | Decision
    | State of RecordViolation
    | NaturalKey
    | Nonce
    | Erasure
    | ErasureIncomplete
    | TargetHumanRequired

/// The fold retains decision state and accepted part values, never a second task interpreter.
type internal FoldState =
    {
        Head: LedgerPosition
        Families: Map<CaseId, CaseFamily>
        People: Map<ActorId, Person>
        /// People by principal, so a requester lookup does not scan every person.
        Principals: Map<PrincipalKey, Set<ActorId>>
        Parts: Map<CompartmentOwner, Map<PartKind * Guid, PartChange>>
        Origins: Map<PartKind * Guid, SubjectStamp>
        Summaries: Map<CaseId, Attribution>
        ReportDates: Map<CaseId, CaseReportDates>
        Accepted: Set<OperationId>
        NaturalKeys: Map<PartKind * string, Guid>
        /// Each accepted compartment nonce, by Fold.nonceKey.
        Nonces: Set<UInt128>
        Missing: Map<CompartmentOwner, EffectPosition list>
        Present: Map<CompartmentOwner, EffectPosition list>
    }

module internal Fold =
    /// A nonce's fixed-size identity: the first 128 bits of its SHA-256. Equal nonces always have
    /// equal keys, and distinct nonces share one only through a SHA-256 collision.
    let nonceKey (nonce: byte array) =
        let digest = Security.Cryptography.SHA256.HashData nonce
        Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(ReadOnlySpan digest)

    let initial =
        {
            Head = LedgerPosition.genesis
            Families = Map.empty
            People = Map.empty
            Principals = Map.empty
            Parts = Map.empty
            Origins = Map.empty
            Summaries = Map.empty
            ReportDates = Map.empty
            Accepted = Set.empty
            NaturalKeys = Map.empty
            Nonces = Set.empty
            Missing = Map.empty
            Present = Map.empty
        }

    let private resolveAdmittedFamily state =
        function
        | ValidatedCaseSelector.Id id -> Map.tryFind id state.Families
        | ValidatedCaseSelector.Reference reference ->
            Map.tryFind (PartKind.Case, CaseReference.identity reference) state.NaturalKeys
            |> Option.bind CaseId.create
            |> Option.bind (fun id -> Map.tryFind id state.Families)

    let resolveFamily state selector =
        CaseSelector.admit selector
        |> Result.toOption
        |> Option.bind (resolveAdmittedFamily state)

    let resolveCase state selector =
        resolveFamily state selector |> Option.map _.Id

    /// The person holding a principal; the lowest actor identity when several hold it.
    let private personOf state principal =
        Map.tryFind principal state.Principals
        |> Option.map (Set.minElement >> fun id -> state.People[id])

    let requester state principal =
        personOf state principal |> Option.map Person.access |> AccessView.ofActor

    let familyEnvironment state principal maintenance caseId =
        {
            FamilyEnvironment.Requester = requester state principal
            RequesterPrincipal = principal
            Maintenance = maintenance
            ReferenceOwner =
                fun reference ->
                    Map.tryFind (PartKind.Case, CaseReference.identity reference) state.NaturalKeys
                    |> Option.bind CaseId.create
            RelatedCase =
                fun selector ->
                    resolveAdmittedFamily state selector
                    |> Option.filter (fun family ->
                        Access.can
                            principal
                            (requester state principal)
                            Capability.ReadCase
                            (Scope.Case family.Id))
                    |> Option.map (fun family -> family.Id, family.Case.Value.Lifecycle)
            AssigneeEligible =
                fun id ->
                    Map.tryFind id state.People
                    |> Option.exists (fun person ->
                        let access = Person.access person |> Some |> AccessView.ofActor

                        caseId
                        |> Option.exists (Access.eligibleAssignee person.Actor.Principal access))
        }

    let private personEnvironment
        state
        principal
        maintenance
        inputs
        targetPrincipal
        principalOwner
        =
        let cases =
            InputSelection.grantTargets inputs
            |> List.choose (fun target ->
                GrantTarget.selector target
                |> Option.bind (resolveAdmittedFamily state)
                |> Option.map (fun family -> target, family.Id))
            |> Map.ofList

        {
            PersonEnvironment.Requester = requester state principal
            RequesterPrincipal = principal
            Maintenance = maintenance
            TargetCases = cases
            EnabledHumanOwners =
                state.People
                |> Map.values
                |> Seq.filter (fun person ->
                    let access = Person.access person

                    access.Enabled
                    && PrincipalKey.isHuman access.Principal
                    && List.contains
                        {
                            ActorGrant.Role = Role.Owner
                            Scope = Scope.Installation
                        }
                        access.Grants)
                |> Seq.length
            AnyoneRegistered = not state.People.IsEmpty
            TargetPrincipal = targetPrincipal
            PrincipalOwner = principalOwner
        }

    let private person state binding inputs =
        match binding with
        | Binding.People(id, _) -> Map.tryFind id state.People
        | Binding.PeopleNew _ -> InputSelection.principal inputs |> Option.bind (personOf state)
        | _ -> None

    let private principalOwner state principal =
        Map.tryFind
            (PartKind.Person, (PrincipalKey.naturalKey principal).ToUpperInvariant())
            state.NaturalKeys
        |> Option.bind ActorId.create

    let snapshot state principal maintenance selected binding inputs =
        match selected with
        | Task.Family task ->
            let before = Binding.caseTarget binding |> Option.bind (resolveFamily state)

            DecisionSnapshot.family
                task
                (familyEnvironment state principal maintenance (before |> Option.map _.Id))
                (before |> Option.map DecisionFacts.fromReplay)
                (before
                 |> Option.bind (fun family ->
                     Map.tryFind (CompartmentOwner.Family family.Id) state.Parts)
                 |> Option.map (Map.values >> Seq.toList)
                 |> Option.defaultValue [])
                state.Origins
        | Task.Opening _ -> invalidOp "Opening uses its own recorded evidence."
        | Task.Person task ->
            let before = person state binding inputs
            let current = before |> Option.map _.Actor.Principal

            let proposed =
                InputSelection.personPrincipal task.Declaration.Exposure current inputs

            DecisionSnapshot.person
                task
                (personEnvironment
                    state
                    principal
                    maintenance
                    inputs
                    (current |> Option.orElse proposed)
                    (proposed |> Option.bind (principalOwner state)))
                before

    let apply state changes =
        let summaries =
            ProjectionRows.summaries
                (fun id ->
                    Map.tryFind id state.Families
                    |> Option.bind (fun family -> family.Work |> Option.bind _.Value))
                state.Summaries
                changes

        changes
        |> List.fold
            (fun result (change: PartChange) ->
                result
                |> Result.bind (fun state ->
                    let applied =
                        match change.Aggregate with
                        | AggregateReference.Family id ->
                            CaseFamily.apply (Map.tryFind id state.Families) change
                            |> Result.map (fun family ->
                                { state with
                                    Families = Map.add id family state.Families
                                })
                        | AggregateReference.Person id ->
                            let previous = Map.tryFind id state.People

                            Person.apply previous change
                            |> Result.map (fun person ->
                                let without =
                                    match previous with
                                    | Some earlier ->
                                        Map.change
                                            earlier.Actor.Principal
                                            (Option.map (Set.remove id)
                                             >> Option.filter (Set.isEmpty >> not))
                                            state.Principals
                                    | None -> state.Principals

                                { state with
                                    People = Map.add id person state.People
                                    Principals =
                                        Map.change
                                            person.Actor.Principal
                                            (Option.defaultValue Set.empty >> Set.add id >> Some)
                                            without
                                })

                    applied
                    |> Result.mapError FoldProblem.State
                    |> Result.bind (fun state ->
                        let key = change.Kind, change.PartId

                        let natural =
                            change.NaturalKey
                            |> Option.map (fun value -> change.Kind, value.ToUpperInvariant())

                        if
                            natural
                            |> Option.exists (fun key -> Map.containsKey key state.NaturalKeys)
                        then
                            Error FoldProblem.NaturalKey
                        else
                            let owner = PartChange.owner change

                            let parts =
                                Map.tryFind owner state.Parts |> Option.defaultValue Map.empty

                            let parts =
                                match change.Erases with
                                | None -> parts
                                | Some _ ->
                                    parts
                                    |> Map.map (fun _ part ->
                                        { part with
                                            Value = PartValue.clear part.Value
                                        })

                            Ok
                                { state with
                                    Parts = Map.add owner (Map.add key change parts) state.Parts
                                    Origins =
                                        if Map.containsKey key state.Origins then
                                            state.Origins
                                        else
                                            Map.add key change.Stamp state.Origins
                                    NaturalKeys =
                                        natural
                                        |> Option.map (fun naturalKey ->
                                            Map.add naturalKey change.PartId state.NaturalKeys)
                                        |> Option.defaultValue state.NaturalKeys
                                })))
            (Ok state)
        |> Result.map (fun state -> { state with Summaries = summaries })

    /// Whether a record's author could make it, given each actor's principal and access just
    /// before the record. Full verification and the on-read person fold share this check.
    let authorize access (record: RetainedOperation) selected =
        let declaration = Task.declaration selected
        let header = record.Root.Header

        match declaration.Exposure, declaration.Aggregate, header.Authority with
        | TaskExposure.Operator, AggregateKind.Person, Authority.Operator -> Ok None
        | TaskExposure.Client, _, Authority.Actor actor ->
            match access actor with
            | None -> Error(FoldProblem.Executor ExecutorIssue.ActorNotEnabled)
            | Some(principal, view) ->

                let scope =
                    match record.Changes.Head.Aggregate with
                    | AggregateReference.Family id when
                        Binding.caseTarget record.Root.Structure.Binding |> Option.isSome
                        ->
                        Scope.Case id
                    | _ -> Scope.Installation

                let context =
                    {
                        DecisionContext.BusinessDate = header.BusinessDate
                        ObservedAt = header.RecordedAt
                        Principal = principal
                        Access = view
                        Maintenance = false
                        Lifetime = DecisionLifetime.Recorded
                    }

                let requiresOwner =
                    not declaration.Capabilities.IsEmpty
                    && declaration.Capabilities
                       |> List.forall (fun capability ->
                           Access.rolesFor capability = [ Role.Owner ])

                DecisionContext.executor context declaration.RequiresHumanRequester requiresOwner
                |> Result.mapError FoldProblem.Executor
                |> Result.bind (fun () ->
                    if not (Access.validActor principal view) then
                        Error(FoldProblem.Executor ExecutorIssue.ActorNotEnabled)
                    elif
                        declaration.Capabilities
                        |> List.exists (fun capability ->
                            Access.can principal view capability scope)
                    then
                        Ok(Some principal)
                    else
                        Error FoldProblem.Decision)
        | _ -> Error(FoldProblem.Executor ExecutorIssue.ActorNotEnabled)

    let private executor state record selected =
        authorize
            (fun actor ->
                Map.tryFind actor state.People
                |> Option.map (fun person ->
                    person.Actor.Principal, requester state person.Actor.Principal))
            record
            selected

    let private revisions state changes =
        changes
        |> List.fold
            (fun result (change: PartChange) ->
                result
                |> Result.bind (fun (parts, added) ->
                    let key = change.Kind, change.PartId

                    let owner = PartChange.owner change
                    let owned = Map.tryFind owner parts |> Option.defaultValue Map.empty

                    let prior =
                        Map.tryFind key owned
                        |> Option.map _.Revision
                        |> Option.defaultValue Revision.zero

                    // A known part sits in exactly one owner's parts, which are never removed,
                    // so a part keeps its owner when it is new or already among this owner's.
                    let known = Map.containsKey key state.Origins || Set.contains key added

                    if
                        (not known || Map.containsKey key owned)
                        && PartChange.successor prior change.Revision
                    then
                        Ok(Map.add owner (Map.add key change owned) parts, Set.add key added)
                    else
                        Error(FoldProblem.State RecordViolation.InvalidRevisionSequence)))
            (Ok(state.Parts, Set.empty))
        |> Result.map ignore

    let private rejected =
        function
        | Rejection.InvalidState violation -> FoldProblem.State violation
        | Rejection.Refused(Refusal.People(PeopleRefusal.HumanPrincipalRequired _)) ->
            FoldProblem.TargetHumanRequired
        | _ -> FoldProblem.Decision

    let private equalChanges (record: RetainedOperation) (expected: PartChange list) =
        expected.Length = record.Changes.Length
        && List.forall2
            (fun (expected: PartChange) (accepted: PartChange) ->
                let cleared =
                    { expected with
                        Value = PartValue.clear expected.Value
                    }

                let publicAccepted =
                    { accepted with
                        Value = PartValue.clear accepted.Value
                    }

                cleared = publicAccepted
                && (let index = expected.Stamp.Position |> EffectPosition.index

                    match record.Root.Structure.Effects[index].Compartment with
                    | None -> expected.Value = accepted.Value
                    | Some ordinal when
                        record.Root.Structure.Compartments[ordinal]
                        |> Compartment.content
                        |> Option.isSome
                        ->
                        expected.Value = accepted.Value
                    | Some _ -> true))
            expected
            record.Changes

    let private acceptedAttachmentShape (record: RetainedOperation) expected =
        match record.Changes, expected with
        | [ accepted ], [ proposed ] ->
            match accepted.Value, proposed.Value with
            | PartValue.Attachment(AttachmentEffect.Added(introduces, retained)),
              PartValue.Attachment(AttachmentEffect.Added(_, proposedDescriptor)) ->
                let value =
                    match retained, proposedDescriptor with
                    | Some retained, Some proposed ->
                        Some
                            { retained with
                                Intent = proposed.Intent
                            }
                    | _ -> proposedDescriptor

                [
                    { proposed with
                        Value = PartValue.Attachment(AttachmentEffect.Added(introduces, value))
                    }
                ]
            | _ -> expected
        | _ -> expected

    /// Validates every accepted root, including executor and structural rules after private erasure.
    let append installation state (record: RetainedOperation) =
        let header = record.Root.Header

        if
            header.InstallationId <> installation
            || Set.contains header.OperationId state.Accepted
        then
            Error FoldProblem.Identity
        elif
            Sequence.value state.Head.Sequence >= Sequence.Maximum
            || header.Sequence <> Sequence.successor state.Head.Sequence
            || header.PreviousHash <> state.Head.EntryHash
        then
            Error FoldProblem.Link
        else
            match Registry.find record.Root.Structure.Task with
            | None -> Error FoldProblem.Task
            | Some selected ->
                executor state record selected
                |> Result.bind (fun principal ->
                    // An operator's record names the identity it is about, or else the person who has it.
                    let principal =
                        principal
                        |> Option.orElseWith (fun () ->
                            InputSelection.personPrincipal
                                TaskExposure.Operator
                                None
                                (Some record.Root.Structure.Retained))
                        |> Option.orElseWith (fun () ->
                            match record.Root.Structure.Binding with
                            | Binding.People(id, _) ->
                                Map.tryFind id state.People |> Option.map _.Actor.Principal
                            | _ -> None)

                    match principal with
                    | None -> Error(FoldProblem.Executor ExecutorIssue.ActorNotEnabled)
                    | Some principal ->
                        let context =
                            {
                                TaskContext.Decision =
                                    {
                                        BusinessDate = header.BusinessDate
                                        ObservedAt = header.RecordedAt
                                        Principal = principal
                                        Access = requester state principal
                                        Maintenance = false
                                        Lifetime = DecisionLifetime.Recorded
                                    }
                                Stamp =
                                    {
                                        OperationId = header.OperationId
                                        Authority = header.Authority
                                        RecordedAt = header.RecordedAt
                                        Position =
                                            EffectPosition.create header.Sequence 0 |> Option.get
                                    }
                            }

                        let binding = record.Root.Structure.Binding

                        let decide () =
                            match selected with
                            | Task.Opening opening ->
                                let id = CaseId.ofOperationId header.OperationId

                                let before =
                                    Map.tryFind id state.Families
                                    |> Option.map DecisionFacts.fromReplay

                                let environment = familyEnvironment state principal false (Some id)

                                opening.Replay
                                    context
                                    environment
                                    before
                                    binding
                                    (defaultArg record.Inputs record.Root.Structure.Retained)
                                    record.Inputs.IsNone
                                    record.Changes
                            | _ ->
                                let current =
                                    snapshot
                                        state
                                        principal
                                        false
                                        selected
                                        binding
                                        (Some(
                                            defaultArg record.Inputs record.Root.Structure.Retained
                                        ))

                                match record.Inputs with
                                | Some inputs when current.FactsAvailable binding ->
                                    current.Decide context binding inputs
                                | _ ->
                                    current.DecideRetained
                                        context
                                        binding
                                        record.Root.Structure.Retained

                        let decision =
                            revisions state record.Changes
                            |> Result.bind (fun () ->
                                decide ()
                                |> Result.mapError rejected
                                |> Result.bind (fun expected ->
                                    if
                                        equalChanges
                                            record
                                            (acceptedAttachmentShape record expected)
                                    then
                                        Ok()
                                    else
                                        Error FoldProblem.Decision))

                        decision
                        |> Result.bind (fun () ->
                            let nonces =
                                record.Root.Structure.Compartments
                                |> List.choose (
                                    Compartment.content >> Option.map (fst >> nonceKey)
                                )

                            if
                                List.distinct nonces <> nonces
                                || List.exists
                                    (fun nonce -> Set.contains nonce state.Nonces)
                                    nonces
                            then
                                Error FoldProblem.Nonce
                            else
                                apply state record.Changes
                                |> Result.bind (fun next ->
                                    let missing, present =
                                        record.Root.Structure.Compartments
                                        |> List.fold
                                            (fun (missing, present) compartment ->
                                                let position =
                                                    EffectPosition.create header.Sequence 0
                                                    |> Option.get

                                                let add map =
                                                    Map.change
                                                        compartment.Descriptor.Owner
                                                        (fun previous ->
                                                            Some(
                                                                position
                                                                :: Option.defaultValue
                                                                    []
                                                                    previous
                                                            ))
                                                        map

                                                if compartment.RelationshipCleared then
                                                    missing, present
                                                elif
                                                    Compartment.content compartment
                                                    |> Option.isSome
                                                then
                                                    missing, add present
                                                else
                                                    add missing, present)
                                            (state.Missing, state.Present)

                                    let proof =
                                        record.Changes
                                        |> List.fold
                                            (fun result change ->
                                                result
                                                |> Result.bind (fun (missing, present) ->
                                                    match change.Erases with
                                                    | None -> Ok(missing, present)
                                                    | Some owner ->
                                                        let precedes position =
                                                            position < change.Stamp.Position

                                                        if
                                                            Map.tryFind owner present
                                                            |> Option.defaultValue []
                                                            |> List.exists precedes
                                                        then
                                                            Error FoldProblem.ErasureIncomplete
                                                        else
                                                            let unresolved =
                                                                Map.tryFind owner missing
                                                                |> Option.defaultValue []
                                                                |> List.filter (
                                                                    precedes >> not
                                                                )

                                                            Ok(
                                                                Map.add
                                                                    owner
                                                                    unresolved
                                                                    missing,
                                                                present
                                                            )))
                                            (Ok(missing, present))

                                    proof
                                    |> Result.map (fun (missing, present) ->
                                        let dates =
                                            match record.Changes.Head.Aggregate with
                                            | AggregateReference.Person _ -> next.ReportDates
                                            | AggregateReference.Family id ->
                                                let status =
                                                    next.Families[id]
                                                    |> CaseFamily.snapshot
                                                    |> Option.bind (fun snapshot ->
                                                        CaseState.fields snapshot.State)
                                                    |> Option.map _.Status

                                                let date =
                                                    CalendarDate.ofDate
                                                        header.BusinessDate.Value

                                                let previous = Map.tryFind id next.ReportDates

                                                Map.add
                                                    id
                                                    (CaseReportDates.record date status previous)
                                                    next.ReportDates

                                        { next with
                                            ReportDates = dates
                                            Head = record.Root.Position
                                            Accepted = Set.add header.OperationId next.Accepted
                                            Nonces =
                                                List.fold
                                                    (fun set nonce -> Set.add nonce set)
                                                    state.Nonces
                                                    nonces
                                            Missing = missing
                                            Present = present
                                        }))))

    let complete state =
        if state.Missing |> Map.exists (fun _ positions -> not positions.IsEmpty) then
            Error FoldProblem.Erasure
        else
            Ok state
