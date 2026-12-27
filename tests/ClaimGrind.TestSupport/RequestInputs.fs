module ClaimGrind.TestSupport.RequestInputs

open System
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire

/// A change that needs an approval, as a browser asks for one.
let approvalStart () =
    {
        ApprovalStart.Request =
            ApprovalRequest.Change
            <| Submissions.create
                "people.disable"
                (Guid.Parse "10000000-0000-7000-8000-000000000002")
                (Binding.People(
                    ActorId.create (Guid.Parse "10000000-0000-7000-8000-000000000003") |> Option.get,
                    Revision.first
                ))
                Map.empty
        ApprovalStart.Language = Some "en"
    }

let all () : IEndpointInput list =
    let targetId = Guid.Parse "10000000-0000-7000-8000-000000000001"
    let target = CaseSelector.Reference "CASE-1"
    let page: PageRequest = { AfterCursor = None; Limit = 50 }

    [
        yield EndpointValues.input Api.session ()
        yield EndpointValues.input Api.logout ()
        yield EndpointValues.input Api.startApproval (approvalStart ())
        yield EndpointValues.input Api.context ()
        yield EndpointValues.input Api.caseGet { Target = target }
        yield EndpointValues.input Api.caseAttachments { Target = target }
        yield
            EndpointValues.input
                Api.caseNotes
                {
                    Target = target
                    AfterCursor = None
                    Limit = 20
                }
        yield
            EndpointValues.input
                Api.casePayments
                {
                    Target = target
                    AfterCursor = None
                    Limit = 20
                }
        yield
            EndpointValues.input
                Api.caseList
                {
                    Traversal = None
                    Page = page
                    Filter = CaseListFilter.empty
                }
        yield
            EndpointValues.input Api.caseSummary (CaseSummaryRequest.ungrouped CaseListFilter.empty)
        yield
            EndpointValues.input
                Api.caseAssignees
                {
                    Target = target
                    AfterCursor = None
                    Limit = 50
                }
        yield
            EndpointValues.input
                Api.caseParties
                {
                    Target = target
                    AfterCursor = None
                    Limit = 20
                }
        yield
            EndpointValues.input
                Api.caseTimeline
                {
                    Target = target
                    Filter = None
                    AfterCursor = None
                    Limit = 50
                }
        yield EndpointValues.input Api.workViews WorkViewsRequest.overview
        yield
            EndpointValues.input
                Api.reminder
                {
                    Target = target
                    ReminderId = targetId
                }
        yield
            EndpointValues.input
                Api.reminders
                {
                    Traversal = None
                    Target = None
                    View = None
                    State = None
                    Kind = None
                    DeadlineOutcome = None
                    Due = None
                    Assignment = None
                    Text = None
                    AfterCursor = None
                    Limit = 50
                    IncludeInactive = None
                }
        yield
            EndpointValues.input
                Api.peopleList
                {
                    Role = None
                    Text = None
                    AfterCursor = None
                    Limit = 50
                }
        yield
            EndpointValues.input
                Api.peopleGrants
                {
                    ActorId = targetId
                    AfterCursor = None
                    Limit = 50
                }
        yield
            EndpointValues.input
                Api.peopleHistory
                {
                    TargetActorId = None
                    AfterCursor = None
                    Limit = 50
                }
        yield
            EndpointValues.input
                Api.peopleRequests
                {
                    AfterCursor = page.AfterCursor
                    Limit = page.Limit
                    Traversal = Some ListTraversal.KeepPosition
                }
        yield
            EndpointValues.input
                Api.disclosureTrail
                {
                    ActorId = ActorId.create targetId
                    CaseId = None
                    CaseReference = None
                    Kind = Some DisclosureKind.CaseRead
                    From = None
                    Until = None
                    FromDate = None
                    ThroughDate = None
                    AfterCursor = None
                    Limit = 10
                }
        yield EndpointValues.input Api.peopleRequestsSubmit ()
        yield EndpointValues.input Api.peopleRequestsDismiss DomainInputs.principal
        let requestId = OperationIds.fresh () |> OperationId.create |> Option.get

        yield
            EndpointValues.input
                Api.terminateOwnSessions
                {
                    OperationId = requestId
                    SettleOnly = None
                    ConfirmRetirement = None
                }

        yield
            EndpointValues.input
                Api.terminatePersonSessions
                {
                    ActorId = targetId
                    OperationId = requestId
                    SettleOnly = None
                    ConfirmRetirement = None
                }

        yield EndpointValues.input Api.operationGet { OperationId = targetId }

        for preview in [ true; false ] do
            let bind value =
                if preview then
                    EndpointValues.input Api.operationPreview value
                else
                    EndpointValues.input Api.operationExecute value

            let create task binding values =
                Submissions.create task (OperationIds.fresh ()) binding values |> bind

            yield
                create
                    "case.open"
                    (Binding.CaseNew Revision.zero)
                    (Submissions.fields (RegistrationInput.values DomainInputs.registration))

            yield
                create
                    "note.add"
                    (Binding.NoteNew target)
                    (Map.ofList
                        [
                            Submissions.input InputTarget.NoteText,
                            SubmissionValue.Text "Synthetic note"
                        ])

            yield
                create
                    "note.remove"
                    (Binding.Note(target, NoteId.create targetId |> Option.get))
                    Map.empty

            yield
                create
                    "people.register"
                    (Binding.PeopleNew Revision.zero)
                    (Submissions.principal (
                        PrincipalKey.human "https://issuer.example/" "synthetic"
                        |> Result.toOption
                        |> Option.get
                     )
                     |> Map.fold
                         (fun values key value -> Map.add key value values)
                         (Submissions.profile DomainInputs.actorProfile))

            yield
                create
                    "work.update"
                    (Binding.Work(target, Revision.zero))
                    (Map.ofList
                        [
                            Submissions.field BusinessField.HandlingSummary,
                            SubmissionValue.Text "Follow up"
                        ])

            yield
                create
                    "reminder.create"
                    (Binding.ReminderNew target)
                    (Map.ofList
                        [
                            Submissions.input InputTarget.ReminderAction,
                            SubmissionValue.Text "Contact claimant"
                            Submissions.input InputTarget.ReminderDueDate,
                            SubmissionValue.Text "2026-09-01"
                        ])

    ]

let values () =
    all ()
    |> List.map (fun input ->
        input.Accept
            { new IEndpointInputVisitor<Route * ClaimGrind.Json.JsonValue> with
                member _.Visit<'request, 'reply>(endpoint: Endpoint<'request, 'reply>, value) =
                    Route.describe endpoint, endpoint.Input.Write value
            })

let forEndpoint endpoint =
    values () |> List.find (fun (route, _) -> route.Token = endpoint) |> snd
