module ClaimGrind.TestSupport.Inputs

open ClaimGrind.Domain
open ClaimGrind.TestSupport.DomainInputs
open ClaimGrind.RecordFormat
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open Expecto
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

let activeContext (reply: ContextReply) =
    match reply.Requester with
    | RequesterState.Active context -> context
    | other -> failtestf "Fixture requires ACTIVE requester, observed %A" other

let unscheduledWork: CaseWorkView =
    {
        Revision = Revision.zero
        ChangedAt = None
        RecordedBy = None
        Summary = None
        SummaryChangedAt = None
        SummaryRecordedBy = None
        NextReminder = None
        PendingReminders = 0L
        OverdueReminders = 0L
        NeedsNextReminder = true
        CanUpdateSummary = true
        CanAssign = true
        CanCreateReminder = true
        Responsible = None
        NextReminderDate = None
        NextReminderTiming = NextReminderTiming.Unscheduled
        Basis = workBasis
    }

/// A fact snapshot has no authored work. Relation/work tests provide their independent work fixture.
let workView (state: CaseState<CaseFields>) : CaseWorkView =
    let fields = CaseState.fields state
    let active = CaseState.lifecycle state = Lifecycle.Active

    let actionable =
        active
        && (fields |> Option.exists (fun fields -> fields.Status = CaseStatus.Opened))

    { unscheduledWork with
        NextReminderTiming =
            NextReminderTiming.at
                workBasis.BusinessDate
                (CaseState.lifecycle state)
                (fields |> Option.map _.Status)
                None
        NeedsNextReminder = actionable
        CanUpdateSummary = active
        CanAssign = actionable
        CanCreateReminder = actionable
    }

/// A complete transport fixture; policy tests assert literal reasons from the actual service.
let caseAdvice state =
    let requirement =
        match CaseState.lifecycle state with
        | Lifecycle.Active -> CaseRequirement.Closed
        | Lifecycle.Voided -> CaseRequirement.Active
        | Lifecycle.Erased -> CaseRequirement.NotErased

    let blocked =
        CaseAdvice.taskIds
        |> List.map (fun act ->
            {
                CaseTaskRefusal.Act = act
                Reason = Refusal.Case(CaseRefusal.NotOffered requirement)
            })

    CaseAdvice.create [] HistoryAccess.None blocked |> Result.defaultWith invalidOp

let caseListPage page =
    {
        ConsistentSnapshot = None
        CaseListRequest.Page = page
        Filter = CaseListFilter.empty<string>
    }

/// Build a disclosed control for interaction tests; business availability has task-owned tests.
let offeredTask token binding seeds =
    let task = TaskId.ofLiteral token

    let declaration =
        ClaimGrind.Domain.Tasks.Registry.findDeclaration task |> Option.get

    TaskOffer.Available(
        task,
        binding,
        {
            Seeds = seeds
            Selections = Set.empty
            Editable =
                declaration.Inputs
                |> List.filter (fun input -> input.Source = InputSource.Authored)
                |> List.map _.Input
            Choices = Map.empty
            Applicable = true
            Blocked = None
            Recommendation = None
        }
    )
