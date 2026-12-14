namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain


open System

type RuntimeContext =
    {
        ProductVersion: string
        Basis: WorkDateBasis
    }

/// A disclosed work version uses current account labels without changing its retained facts.
type CaseWorkReadModel =
    {
        CaseId: CaseId
        Revision: Revision
        Responsible: ActorRef option
        Summary: HandlingSummary option
    }

type CaseWorkView =
    {
        Revision: Revision
        ChangedAt: DateTimeOffset option
        RecordedBy: ActorRef option
        Summary: HandlingSummary option
        SummaryChangedAt: DateTimeOffset option
        SummaryRecordedBy: ActorRef option
        NextReminder: ReminderAction option
        PendingReminders: int64
        OverdueReminders: int64
        NeedsNextReminder: bool
        CanUpdateSummary: bool
        CanAssign: bool
        CanCreateReminder: bool
        Responsible: ActorRef option
        NextReminderDate: CalendarDate option
        NextReminderTiming: NextReminderTiming
        Basis: WorkDateBasis
    }

[<RequireQualifiedAccess>]
type View =
    | Cases
    | People
    | Operations

[<RequireQualifiedAccess>]
type InstallationOffer =
    | Open of editable: TaskInputId list
    | PeopleAct of TaskId

type CaseTaskRefusal = { Act: TaskId; Reason: Refusal }

type CaseAdvice =
    private
        {
            MaintenanceState: RegisterMaintenance
            OfferedActs: TaskId list
            HistoryVisibility: HistoryAccess
            RecommendedAct: TaskId option
            BlockedActs: CaseTaskRefusal list
            TaskOffers: TaskOffer list
        }

    member this.Maintenance = this.MaintenanceState
    member this.Acts = this.OfferedActs
    member this.History = this.HistoryVisibility
    member this.Recommended = this.RecommendedAct
    member this.Blocked = this.BlockedActs
    member this.Offers = this.TaskOffers

module CaseAdvice =
    let private availabilityReason =
        function
        | Refusal.Case(CaseRefusal.NotOffered _)
        | Refusal.Access _
        | Refusal.RegisterMaintenance -> true
        | _ -> false

    let taskIds =
        ClaimGrind.Domain.Tasks.Registry.clientDeclarations
        |> List.filter (fun declaration ->
            declaration.Target = ActSubject.Case && not declaration.Creates)
        |> List.map _.Id

    let create acts history blocked =
        let offered = Set.ofList acts
        let applicable = Set.ofList taskIds

        if blocked |> List.exists (fun blocked -> not (availabilityReason blocked.Reason)) then
            Error "An unavailable act requires a permission, maintenance or state reason."
        elif
            not (Set.isSubset offered applicable)
            || offered.Count <> List.length acts
            || (blocked |> List.map _.Act |> Set.ofList) <> Set.difference applicable offered
            || (blocked |> List.map _.Act |> List.distinct |> List.length)
               <> List.length blocked
        then
            Error
                "Every unavailable act must have exactly one reason, and offered acts must have none."
        else
            Ok
                {
                    MaintenanceState = RegisterMaintenance.initial
                    OfferedActs = acts
                    HistoryVisibility = history
                    RecommendedAct = None
                    TaskOffers = []
                    BlockedActs = blocked
                }

    let withOffers offers (advice: CaseAdvice) = { advice with TaskOffers = offers }

    let withRecommendation recommended (advice: CaseAdvice) =
        if recommended |> Option.exists (fun act -> not (List.contains act advice.Acts)) then
            Error "The recommended act must be offered."
        else
            Ok
                { advice with
                    RecommendedAct = recommended
                }

    let duringMaintenance maintenance (advice: CaseAdvice) =
        { advice with
            MaintenanceState = maintenance
            OfferedActs = if maintenance.Active then [] else advice.Acts
            TaskOffers =
                advice.Offers
                |> List.map (function
                    | TaskOffer.Available(task, binding, available) when maintenance.Active ->
                        let blocked =
                            match available.Blocked with
                            | Some(Refusal.Access _) -> available.Blocked
                            | _ -> Some Refusal.RegisterMaintenance

                        TaskOffer.Available(
                            task,
                            binding,
                            { available with
                                Blocked = blocked
                                Recommendation = None
                            }
                        )
                    | offer -> offer)
            RecommendedAct = if maintenance.Active then None else advice.Recommended
            BlockedActs =
                if maintenance.Active then
                    (advice.Blocked
                     |> List.map (fun blocked ->
                         { blocked with
                             Reason =
                                 match blocked.Reason with
                                 | Refusal.Access _ as refusal -> refusal
                                 | _ -> Refusal.RegisterMaintenance
                         }))
                    @ (advice.Acts
                       |> List.distinct
                       |> List.map (fun act ->
                           {
                               Act = act
                               Reason = Refusal.RegisterMaintenance
                           }))
                else
                    advice.Blocked
        }

    let createDuringMaintenance (maintenance: RegisterMaintenance) acts history blocked =
        if maintenance.Active && not (List.isEmpty acts) then
            Error "Maintenance advice cannot offer register writes."
        elif
            maintenance.Active
            && (blocked
                |> List.exists (fun blocked ->
                    match blocked.Reason with
                    | Refusal.Access _
                    | Refusal.RegisterMaintenance -> false
                    | _ -> true))
        then
            Error "Maintenance advice requires maintenance or permission reasons."
        else
            create acts history blocked |> Result.map (duringMaintenance maintenance)

type ActorContext =
    {
        Issuer: string
        Roles: ActorRoleSummary list
        AuthorityVersion: int64
        Self: ActorRef
        Maintenance: RegisterMaintenance
        InstallationId: Guid
        ActorId: ActorId
        Runtime: RuntimeContext
        Capability: Capability list
        View: View list
        Offers: InstallationOffer list
        HasScopedCases: bool
    }

type ReminderReadModel =
    {
        Reminder: Reminder
        Reference: CaseReference
        Claimants: PartyName list
        Responsible: ActorRef option
        RecordedAt: DateTimeOffset
        RecordedBy: ActorRef
        Offers: TaskOffer list
        Active: bool
        Timing: ReminderDue option
    }

    member this.Acts = this.Offers |> List.map TaskOffer.id

    member this.DeadlineOutcome =
        DeadlineOutcome.ofTiming (this.Timing = Some ReminderDue.Overdue) this.Reminder

type NoteReadModel =
    {
        NoteId: NoteId
        Text: NoteText
        RecordedAt: DateTimeOffset
        RecordedBy: ActorRef
        CanRemove: bool
    }

type CaseNotes =
    {
        Items: NoteReadModel list
        Count: int64
        CanAdd: bool
    }

type CaseNotesPage =
    {
        Basis: WorkDateBasis
        CaseId: CaseId
        Reference: CaseReference
        Notes: CaseNotes
        NextCursor: string option
    }

type CaseParty =
    {
        PartyId: PartyId
        Revision: Revision
        Content: PartyContent
        Offers: TaskOffer list
    }

type RelatedCaseTarget =
    {
        CaseId: CaseId
        Reference: CaseReference
        Lifecycle: Lifecycle
        Status: CaseStatus option
    }

type RelatedCaseRead =
    {
        Id: LinkId
        Case: RelatedCaseTarget
        Note: NoteText option
        CanRemove: bool
    }

type RelatedCaseLinks =
    {
        Outgoing: RelatedCaseRead list
        Detach: LinkId list
        Incoming: RelatedCaseRead list
        IncomingCount: int64
        CanAdd: bool
    }

module RelatedCaseLinks =
    let empty =
        {
            Outgoing = []
            Detach = []
            Incoming = []
            IncomingCount = 0L
            CanAdd = false
        }

type CaseReadModel =
    {
        RelatedCases: RelatedCaseLinks
        FamilySequence: Sequence
        ErasureReviewToken: string option
        Snapshot: CaseSnapshot
        LatestPayments: PaymentEntry list
        PaymentPayees: PaymentPayee list
        Advice: CaseAdvice
        Mine: bool
        Work: CaseWorkView
        Headline: CaseHeadline
        Attention: CaseAttention list
        Stages: CaseStageDisplay
        Disposition: CaseDisposition option
        NextReminders: ReminderReadModel list
        Notes: CaseNotes
        Parties: CaseParty list
        PartyOffers: TaskOffer list
        ChangedAt: DateTimeOffset
        RecordedBy: ActorRef
    }

type AdvisoryReview =
    {
        Before: CaseSnapshot option
        Proposed: CaseSnapshot
        Changes: CaseReviewChanges
        Context: RuntimeContext
    }

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module View =
    let vocabulary = Vocabulary.ofUnion<View> "view" TokenCasing.ScreamingSnake None
