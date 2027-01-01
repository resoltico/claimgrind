namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain

[<RequireQualifiedAccess>]
type QueryTaskId =
    | CaseGet
    | CaseAssignees
    | CaseParties
    | CaseList
    | CaseSummary
    | CaseTimeline
    | CaseNotes
    | CaseAttachments
    | CasePayments
    | ReminderList
    | ReminderGet
    | WorkViews
    | OperationGet
    | PeopleList
    | PeopleGrants
    | PeopleHistory
    | PeopleRequests
    | DisclosureTrail
    | Context

/// What a read tells about. Who read which record is itself worth hiding from a stolen session.
[<RequireQualifiedAccess>]
type ReadSubject =
    | Register
    | Readers

/// What a person needs before a read is answered at all.
[<RequireQualifiedAccess>]
type ReadEntry =
    /// The read covers the register, and needs this capability.
    | Register of Capability
    /// The read is about one case. Which rights count depends on the case, and one that the person
    /// may not see is answered like one that does not exist.
    | SelectedCase
    /// The read is about the requester: who they are, or a change they may look up.
    | Requester

module QueryTaskId =
    let vocabulary =
        Vocabulary.ofEntries
            "queryTask"
            [
                QueryTaskId.CaseGet, "case.get"
                QueryTaskId.CaseAssignees, "case.assignees"
                QueryTaskId.CaseParties, "case.parties"
                QueryTaskId.CaseList, "case.list"
                QueryTaskId.CaseSummary, "case.summary"
                QueryTaskId.CaseTimeline, "case.timeline"
                QueryTaskId.CaseNotes, "case.notes"
                QueryTaskId.CaseAttachments, "case.attachments"
                QueryTaskId.CasePayments, "case.payments"
                QueryTaskId.ReminderList, "reminder.list"
                QueryTaskId.ReminderGet, "reminder.get"
                QueryTaskId.WorkViews, "work.views"
                QueryTaskId.OperationGet, "operation.get"
                QueryTaskId.PeopleList, "people.list"
                QueryTaskId.PeopleGrants, "people.grants"
                QueryTaskId.PeopleHistory, "people.history"
                QueryTaskId.PeopleRequests, "people.requests"
                QueryTaskId.DisclosureTrail, "disclosure.trail"
                QueryTaskId.Context, "context"
            ]

    let all = Vocabulary.all vocabulary
    let key = Vocabulary.token vocabulary

    let subject =
        function
        | QueryTaskId.CaseGet
        | QueryTaskId.CaseAssignees
        | QueryTaskId.CaseParties
        | QueryTaskId.CaseList
        | QueryTaskId.CaseSummary
        | QueryTaskId.CaseTimeline
        | QueryTaskId.CaseNotes
        | QueryTaskId.CaseAttachments
        | QueryTaskId.CasePayments
        | QueryTaskId.ReminderList
        | QueryTaskId.ReminderGet
        | QueryTaskId.WorkViews
        | QueryTaskId.OperationGet
        | QueryTaskId.PeopleList
        | QueryTaskId.PeopleGrants
        | QueryTaskId.PeopleHistory
        | QueryTaskId.PeopleRequests
        | QueryTaskId.Context -> ReadSubject.Register
        | QueryTaskId.DisclosureTrail -> ReadSubject.Readers

    let entry =
        function
        | QueryTaskId.CaseList
        | QueryTaskId.CaseSummary
        | QueryTaskId.ReminderList
        | QueryTaskId.WorkViews -> ReadEntry.Register Capability.ReadCase
        | QueryTaskId.PeopleList
        | QueryTaskId.PeopleGrants
        | QueryTaskId.PeopleHistory -> ReadEntry.Register Capability.ReadAccess
        | QueryTaskId.PeopleRequests -> ReadEntry.Register Capability.ManageAccess
        | QueryTaskId.DisclosureTrail -> ReadEntry.Register Capability.ReadDisclosureTrail
        | QueryTaskId.CaseGet
        | QueryTaskId.CaseAssignees
        | QueryTaskId.CaseParties
        | QueryTaskId.CaseTimeline
        | QueryTaskId.CaseNotes
        | QueryTaskId.CaseAttachments
        | QueryTaskId.CasePayments
        | QueryTaskId.ReminderGet -> ReadEntry.SelectedCase
        | QueryTaskId.OperationGet
        | QueryTaskId.Context -> ReadEntry.Requester

    /// The reads of the register that a person is refused, with the capability each one lacks.
    let refused admits =
        all
        |> List.choose (fun task ->
            match entry task with
            | ReadEntry.Register capability when not (admits capability) -> Some(task, capability)
            | ReadEntry.Register _
            | ReadEntry.SelectedCase
            | ReadEntry.Requester -> None)

    /// Whether a person must approve the read by signing in again.
    let requiresApproval task = subject task = ReadSubject.Readers

[<RequireQualifiedAccess>]
type CommandTaskId =
    | RequestAccess
    | DismissAccessRequest
    | TerminateOwnSessions
    | TerminatePersonSessions

module CommandTaskId =
    let private cases =
        Vocabulary.ofUnion<CommandTaskId> "commandTaskCase" TokenCasing.CamelCase None
        |> Vocabulary.all

    let vocabulary =
        Vocabulary.define "commandTask" cases (function
            | CommandTaskId.RequestAccess -> "people.requests.submit"
            | CommandTaskId.DismissAccessRequest -> "people.requests.dismiss"
            | CommandTaskId.TerminateOwnSessions -> "session.terminateOwn"
            | CommandTaskId.TerminatePersonSessions -> "people.terminateSessions")

    let all = Vocabulary.all vocabulary
    let key = Vocabulary.token vocabulary
    let parse = Vocabulary.tryParse vocabulary

    /// Only the writer's operations check an approval, so a request with another effect belongs in
    /// the task registry. Ending sessions takes no right away: the person can sign in again. It stays
    /// free so that it works while nobody can sign in to approve anything.
    let accessEffect =
        function
        | CommandTaskId.RequestAccess
        | CommandTaskId.DismissAccessRequest
        | CommandTaskId.TerminateOwnSessions
        | CommandTaskId.TerminatePersonSessions -> AccessEffect.Unaffected

/// Operational requests are complete at the control boundary; they have no ledger identity.
[<RequireQualifiedAccess>]
type CommandRequest =
    | RequestAccess
    | DismissAccessRequest of PrincipalKey
    | TerminateOwnSessions
    | TerminatePersonSessions of ActorId

module CommandRequest =
    let task =
        function
        | CommandRequest.RequestAccess -> CommandTaskId.RequestAccess
        | CommandRequest.DismissAccessRequest _ -> CommandTaskId.DismissAccessRequest
        | CommandRequest.TerminateOwnSessions -> CommandTaskId.TerminateOwnSessions
        | CommandRequest.TerminatePersonSessions _ -> CommandTaskId.TerminatePersonSessions
