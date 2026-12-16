namespace ClaimGrind.Domain

/// Reviewed target and concurrency facts. Authored task values belong to InputMap.
[<RequireQualifiedAccess>]
type ErasureReview =
    | Token of string
    | Accepted of familySequence: Sequence * tokenCommitment: string

module ErasureReview =
    [<Literal>]
    let MaximumTokenCharacters = 155

    [<Literal>]
    let CommitmentCharacters = 64

[<RequireQualifiedAccess>]
type Binding =
    | CaseNew of Revision
    | Case of CaseSelector * Revision
    | PaymentNew of CaseSelector
    | CasePayment of CaseSelector * OperationId
    | CaseErase of CaseSelector * Revision * ErasureReview
    | Work of CaseSelector * Revision
    | ReminderNew of CaseSelector
    | Reminder of CaseSelector * ReminderId * Revision
    | NoteNew of CaseSelector
    | Note of CaseSelector * NoteId
    | AttachmentNew of CaseSelector
    | Attachment of CaseSelector * AttachmentId
    | PartyNew of CaseSelector
    | Party of CaseSelector * PartyId * Revision
    | LinkNew of CaseSelector
    | Link of CaseSelector * LinkId
    | PeopleNew of Revision
    | People of ActorId * Revision

module Binding =
    let caseTarget =
        function
        | Binding.Case(target, _)
        | Binding.PaymentNew target
        | Binding.CasePayment(target, _)
        | Binding.CaseErase(target, _, _)
        | Binding.Work(target, _)
        | Binding.ReminderNew target
        | Binding.Reminder(target, _, _)
        | Binding.NoteNew target
        | Binding.Note(target, _)
        | Binding.AttachmentNew target
        | Binding.Attachment(target, _)
        | Binding.PartyNew target
        | Binding.Party(target, _, _)
        | Binding.LinkNew target
        | Binding.Link(target, _) -> Some target
        | _ -> None

[<RequireQualifiedAccess>]
type BindingShape =
    | CaseNew
    | Case
    | PaymentNew
    | CasePayment
    | CaseErase
    | Work
    | ReminderNew
    | Reminder
    | NoteNew
    | Note
    | AttachmentNew
    | Attachment
    | PartyNew
    | Party
    | LinkNew
    | Link
    | PeopleNew
    | People

module BindingShape =
    let all =
        Vocabulary.ofUnion<BindingShape> "bindingShape" TokenCasing.ScreamingSnake None
        |> Vocabulary.all

    let ofValue =
        function
        | Binding.CaseNew _ -> BindingShape.CaseNew
        | Binding.Case _ -> BindingShape.Case
        | Binding.PaymentNew _ -> BindingShape.PaymentNew
        | Binding.CasePayment _ -> BindingShape.CasePayment
        | Binding.CaseErase _ -> BindingShape.CaseErase
        | Binding.Work _ -> BindingShape.Work
        | Binding.ReminderNew _ -> BindingShape.ReminderNew
        | Binding.Reminder _ -> BindingShape.Reminder
        | Binding.NoteNew _ -> BindingShape.NoteNew
        | Binding.Note _ -> BindingShape.Note
        | Binding.AttachmentNew _ -> BindingShape.AttachmentNew
        | Binding.Attachment _ -> BindingShape.Attachment
        | Binding.PartyNew _ -> BindingShape.PartyNew
        | Binding.Party _ -> BindingShape.Party
        | Binding.LinkNew _ -> BindingShape.LinkNew
        | Binding.Link _ -> BindingShape.Link
        | Binding.PeopleNew _ -> BindingShape.PeopleNew
        | Binding.People _ -> BindingShape.People
