namespace ClaimGrind.Domain

[<RequireQualifiedAccess>]
type TaskExposure =
    | Client
    | Operator

[<RequireQualifiedAccess>]
type AggregateKind =
    | Family
    | Person

[<RequireQualifiedAccess>]
type TaskExecution =
    | Structured
    | AttachmentUpload

type TaskSelection = { PromptId: string; From: string }

/// Business declarations are owned by the task, independently of any client or transport.
type TaskDeclaration =
    {
        Id: TaskId
        Exposure: TaskExposure
        Aggregate: AggregateKind
        Target: ActSubject
        Creates: bool
        Selection: TaskSelection option
        Family: ActFamily
        Consequence: Consequence
        AccessEffect: AccessEffect
        Review: TaskReview
        RequiresErasureReview: bool
        Execution: TaskExecution
        // Potential capability needs; input-dependent requirements stay with the task.
        Capabilities: Capability list
        ActivitySubject: ActivitySubjectKind
        Inputs: TaskInputDeclaration list
        Collections: TaskCollectionDeclaration list
    }

    member this.RequiresHumanRequester =
        not this.Capabilities.IsEmpty
        && List.forall Access.humanOnlyCapability this.Capabilities

    /// Whoever requests such a command signs in again for that one command. Operator commands run on
    /// the host, where no sign-in exists.
    member this.RequiresApproval =
        this.Exposure = TaskExposure.Client
        && (this.AccessEffect <> AccessEffect.Unaffected
            || this.Consequence = Consequence.Irreversible)

    member this.ActivityHeadline = "task." + TaskId.token this.Id + ".activity"

module TaskDeclaration =
    let editableInputs (declaration: TaskDeclaration) =
        (declaration.Inputs
         |> List.filter (fun input -> input.Source = InputSource.Authored)
         |> List.map _.Input)
        @ (declaration.Collections
           |> List.map (fun collection -> TaskCollectionId.input collection.Collection))

    let bindingShape (declaration: TaskDeclaration) =
        let binds input =
            declaration.Inputs
            |> List.exists (fun value ->
                value.Input = TaskInputId.Target input && value.Source = InputSource.Binding)

        match declaration.Target, declaration.Creates with
        | ActSubject.Case, true -> BindingShape.CaseNew
        | ActSubject.Case, false when binds InputTarget.PaymentId -> BindingShape.CasePayment
        | ActSubject.Case, false when declaration.ActivitySubject = ActivitySubjectKind.Payment ->
            BindingShape.PaymentNew
        | ActSubject.Case, false when declaration.RequiresErasureReview -> BindingShape.CaseErase
        | ActSubject.Case, false -> BindingShape.Case
        | ActSubject.Work, _ -> BindingShape.Work
        | ActSubject.Reminder, true -> BindingShape.ReminderNew
        | ActSubject.Reminder, false -> BindingShape.Reminder
        | ActSubject.Note, true -> BindingShape.NoteNew
        | ActSubject.Note, false -> BindingShape.Note
        | ActSubject.Attachment, true -> BindingShape.AttachmentNew
        | ActSubject.Attachment, false -> BindingShape.Attachment
        | ActSubject.Party, true -> BindingShape.PartyNew
        | ActSubject.Party, false -> BindingShape.Party
        | ActSubject.Link, true -> BindingShape.LinkNew
        | ActSubject.Link, false -> BindingShape.Link
        | ActSubject.People, true -> BindingShape.PeopleNew
        | ActSubject.People, false -> BindingShape.People

    let bindingShapes declaration =
        match bindingShape declaration, declaration.Exposure with
        | BindingShape.People, TaskExposure.Operator ->
            [ BindingShape.People; BindingShape.PeopleNew ]
        | shape, _ -> [ shape ]

namespace ClaimGrind.Domain

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes

[<RequireQualifiedAccess>]
type Rejection =
    | Input of TaskInputIssues
    | Refused of Refusal
    | InvalidState of RecordViolation

module Rejection =
    let ofRefusal =
        function
        | Refusal.InvalidInput issues ->
            Rejection.Input(
                InputIssues.toList issues
                |> List.map TaskInputIssue.ofDomain
                |> TaskInputIssues.ofList
                |> Option.get
            )
        | refusal -> Rejection.Refused refusal

/// Decisions need both current admission facts and the accepting operation's explicit attribution.
[<NoComparison>]
type TaskContext =
    {
        Decision: DecisionContext
        Stamp: SubjectStamp
    }

module TaskContext =
    let changes (context: TaskContext) (values: PartChange list) =
        values
        |> List.mapi (fun index change ->
            let position =
                EffectPosition.create (EffectPosition.sequence context.Stamp.Position) index
                |> Option.get

            { change with
                Stamp =
                    { context.Stamp with
                        Position = position
                    }
            })

type Availability =
    {
        Seeds: Map<TaskInputId, InputValue>
        // Fixed authored selections supplied by this task for current rows.
        Selections: Set<Map<TaskInputId, InputValue>>
        Editable: TaskInputId list
        Choices: Map<TaskInputId, string list>
        Applicable: bool
        Blocked: Refusal option
        Recommendation: int option
    }

/// Compare effective values with the current facts, independent of sequence and version stamps.
module internal TaskChanges =
    let requireEffect changed =
        if changed then Ok() else Error Refusal.NoChanges

    let private check changesValue changes =
        requireEffect (List.exists changesValue changes)
        |> Result.map (fun () -> changes)
        |> Result.mapError Rejection.ofRefusal

    let private differs id parse current value =
        parse id
        |> Option.bind (fun id -> Map.tryFind id current)
        |> Option.forall (fun (part: AcceptedPart<_>) -> part.Value <> value)

    let family (before: DecisionFacts option) (changes: PartChange list) =
        let changesValue change =
            match before with
            | None -> true
            | Some state ->
                match change.Value with
                | PartValue.Case case ->
                    let prior = state.Case.Value

                    case.Lifecycle <> prior.Lifecycle
                    || case.Handling <> prior.Handling
                    || case.Content <> prior.Content
                | PartValue.Work work ->
                    let prior =
                        state.Work |> Option.bind _.Value |> Option.defaultValue CaseWork.empty

                    let next = defaultArg work CaseWork.empty
                    next <> prior
                | PartValue.Payment payment ->
                    differs change.PartId OperationId.create state.Payments payment
                | PartValue.Reminder reminder ->
                    differs change.PartId ReminderId.create state.Reminders reminder
                | PartValue.Attachment attachment ->
                    differs change.PartId AttachmentId.create state.Attachments attachment
                | PartValue.Party party -> differs change.PartId PartyId.create state.Parties party
                | PartValue.Link link -> differs change.PartId LinkId.create state.Links link
                | PartValue.Note note ->
                    NoteId.create change.PartId
                    |> Option.bind (fun id -> Map.tryFind id state.Notes)
                    |> Option.forall (fun prior -> prior.Value.Removed <> note.Removed)
                | PartValue.Person _ -> true

        check changesValue changes

    let person (before: Person option) (changes: PartChange list) =
        let changesValue change =
            match before, change.Value with
            | Some state, PartValue.Person person ->
                person.Enabled <> state.Actor.Enabled
                || person.Profile <> state.Profile
                // Stating an identity ends earlier access, also when it is the same one again.
                || person.Principal.IsSome
                || (person.Grants
                    |> List.exists (fun assignment ->
                        Map.containsKey assignment.Grant state.Grants <> assignment.Active))
            | _ -> true

        check changesValue changes

[<NoEquality; NoComparison>]
type FamilyTask =
    {
        Declaration: TaskDeclaration
        Check: InputMap -> TaskInputIssue list
        Authorize: PrincipalKey -> AccessView -> CaseId option -> InputMap -> Result<unit, Refusal>
        Availability: FamilyEnvironment -> DecisionFacts option -> Binding -> Availability
        DecisionFactsAvailable: DecisionFacts option -> Binding -> bool
        Describe:
            DecisionFacts option
                -> Map<NoteId, NoteValue>
                -> PartChange list
                -> Result<DescribedPart list, RecordViolation>
        Plan:
            TaskContext
                -> FamilyEnvironment
                -> DecisionFacts option
                -> Binding
                -> InputMap
                -> Result<PartChange list, Rejection>
        DecideRetained:
            TaskContext
                -> FamilyEnvironment
                -> DecisionFacts option
                -> Binding
                -> InputMap
                -> Result<PartChange list, Rejection>
    }

    member this.Decide context environment state binding inputs =
        this.Plan context environment state binding inputs
        |> Result.bind (TaskChanges.family state)

[<NoComparison>]
type AdmittedOpening =
    internal
        {
            Context: TaskContext
            Registration: Registration
            Parties: (int * PartyContent) list
        }

[<NoEquality; NoComparison>]
type OpeningTask =
    {
        Declaration: TaskDeclaration
        /// Advice for a known opening route from installation capabilities and maintenance.
        EntryRefusal: (Capability -> bool) -> bool -> Refusal option
        Check: InputMap -> TaskInputIssue list
        Authorize: PrincipalKey -> AccessView -> CaseId option -> InputMap -> Result<unit, Refusal>
        Availability: FamilyEnvironment -> DecisionFacts option -> Binding -> Availability
        EditableInputs: TaskInputId list
        Admit:
            TaskContext
                -> FamilyEnvironment
                -> DecisionFacts option
                -> Binding
                -> InputMap
                -> Result<AdmittedOpening, Rejection>
        Preview: AdmittedOpening -> OpeningReview
        EffectsWithoutReference: AdmittedOpening -> PartChange list
        Accept:
            CaseReference -> CaseId option -> AdmittedOpening -> Result<PartChange list, Rejection>
        Replay:
            TaskContext
                -> FamilyEnvironment
                -> DecisionFacts option
                -> Binding
                -> InputMap
                -> bool
                -> PartChange list
                -> Result<PartChange list, Rejection>
    }

[<NoEquality; NoComparison>]
type PersonTask =
    {
        Declaration: TaskDeclaration
        Check: InputMap -> TaskInputIssue list
        Authorize: PrincipalKey -> AccessView -> InputMap -> Result<unit, Refusal>
        Availability: PersonEnvironment -> Person option -> Binding -> Availability
        DecisionFactsAvailable: Person option -> Binding -> bool
        Describe: Person option -> PartChange list -> Result<DescribedPart list, RecordViolation>
        Plan:
            TaskContext
                -> PersonEnvironment
                -> Person option
                -> Binding
                -> InputMap
                -> Result<PartChange list, Rejection>
        DecideRetained:
            TaskContext
                -> PersonEnvironment
                -> Person option
                -> Binding
                -> InputMap
                -> Result<PartChange list, Rejection>
    }

    member this.Decide context environment state binding inputs =
        this.Plan context environment state binding inputs
        |> Result.bind (TaskChanges.person state)

namespace ClaimGrind.Domain.Tasks

open ClaimGrind.Domain

[<RequireQualifiedAccess; NoEquality; NoComparison>]
type Task =
    | Opening of OpeningTask
    | Family of FamilyTask
    | Person of PersonTask

module Task =
    let declaration =
        function
        | Task.Opening task -> task.Declaration
        | Task.Family task -> task.Declaration
        | Task.Person task -> task.Declaration
