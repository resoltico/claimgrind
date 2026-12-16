namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain


open System


type DisclosedCaseReceipt =
    {
        State: LiveCase
        Disposition: CaseDisposition option
        ReopenReason: Reason option
        RecordedFields: BusinessField list
        Payments: PaymentDifference list
        Balances: BalanceDifference list
    }

[<RequireQualifiedAccess>]
type SnapshotDisclosure =
    | Disclosed of DisclosedCaseReceipt
    | Withheld
    | Erased

type CaseReceipt =
    {
        CaseId: CaseId
        Reference: CaseReference
        Revision: Revision
        Act: TaskId
        Snapshot: SnapshotDisclosure
    }

type PeopleReceiptEffect =
    {
        Act: TaskId
        Id: EffectId
        Position: EffectPosition
        AssignmentChanged: bool option
    }

[<RequireQualifiedAccess>]
type PeopleTargetDisclosure =
    | Disclosed of ActorRef
    | Withheld of ActorId

module PeopleTargetDisclosure =
    let actorId =
        function
        | PeopleTargetDisclosure.Disclosed actor -> actor.ActorId
        | PeopleTargetDisclosure.Withheld actor -> actor

type GrantRestriction =
    {
        Grant: ActorGrant
        Capabilities: Capability list
    }

module GrantRestriction =
    let forGrants kind grants =
        grants
        |> List.choose (fun grant ->
            match Access.restrictedGrantCapabilities kind grant with
            | [] -> None
            | capabilities ->
                Some
                    {
                        Grant = grant
                        Capabilities = capabilities
                    })

type PeopleReceipt =
    {
        Effects: PeopleReceiptEffect list
        Grants: ActorGrant list
        RestrictedGrants: GrantRestriction list
        TargetActor: PeopleTargetDisclosure
        Act: TaskId
    }

/// Historical receipt bounds follow the retained operation format, not current authoring admission.
module PeopleReceipt =
    [<Literal>]
    let MaximumEffects = 50

[<RequireQualifiedAccess>]
type WorkDisclosure =
    | Disclosed of CaseWorkReadModel
    | Withheld
    | Erased

type WorkReceipt =
    {
        Reference: CaseReference
        CaseId: CaseId
        Revision: Revision
        Act: TaskId
        Snapshot: WorkDisclosure
    }

[<RequireQualifiedAccess>]
type ReminderDisclosure =
    | Disclosed of Reminder
    | Withheld
    | Erased

type ReminderVersion =
    {
        ReminderId: ReminderId
        Revision: Revision
        Snapshot: ReminderDisclosure
    }

[<RequireQualifiedAccess>]
type ReminderReceiptEffects =
    | Single of ReminderVersion
    | CompletedAndPlanned of completed: ReminderVersion * next: ReminderVersion

type ReminderReceipt =
    {
        Reference: CaseReference
        CaseId: CaseId
        Act: TaskId
        Effects: ReminderReceiptEffects
    }

[<RequireQualifiedAccess>]
type NoteDisclosure =
    | Disclosed of Note
    | Withheld
    | Erased

type NoteReceipt =
    {
        Reference: CaseReference
        CaseId: CaseId
        NoteId: NoteId
        Act: TaskId
        Snapshot: NoteDisclosure
    }

[<RequireQualifiedAccess>]
type AttachmentDisclosure =
    | Disclosed of AttachmentDisplay
    | Withheld
    | Erased

type AttachmentReceipt =
    {
        Reference: CaseReference
        CaseId: CaseId
        AttachmentId: AttachmentId
        Act: TaskId
        Snapshot: AttachmentDisclosure
    }

type RecordedCaseReceipt =
    {
        Reference: CaseReference
        CaseId: CaseId
    }

type LinkReceipt =
    {
        Reference: CaseReference
        CaseId: CaseId
        LinkId: LinkId
        Act: TaskId
    }

[<RequireQualifiedAccess>]
type PartyDisclosure =
    | Disclosed of PartyContent
    | Withheld
    | Erased

type PartyReceipt =
    {
        Reference: CaseReference
        CaseId: CaseId
        PartyId: PartyId
        Revision: Revision
        Act: TaskId
        Snapshot: PartyDisclosure
    }

[<RequireQualifiedAccess>]
type ReceiptSubject =
    | Case of CaseReceipt
    | People of PeopleReceipt
    | Work of WorkReceipt
    | Reminder of ReminderReceipt
    | Note of NoteReceipt
    | Attachment of AttachmentReceipt
    | Party of PartyReceipt
    | Link of LinkReceipt
    | RecordedCase of RecordedCaseReceipt

type OperationReceipt =
    {
        OperationId: OperationId
        Position: LedgerPosition
        Subject: ReceiptSubject
        RecordedAt: DateTimeOffset
        RecordedBy: AuthorityRef
        Basis: WorkDateBasis
    }
