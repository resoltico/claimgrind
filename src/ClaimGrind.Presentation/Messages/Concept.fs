namespace ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes

[<RequireQualifiedAccess>]
type Concept =
    | Case
    | Party
    | Reminder
    | PaymentDecision
    | Receipt
    | ReceivedDate
    | Incident
    | Account
    | Person
    | ResponsiblePerson
    | HandlingSummary
    | Version
    | ProductVersion
    | Change
    | OperationId
    | SignInId
    | SignInProvider
    | SignInIdentity
    | RoleAssignment
    | Register
    | Installation
    | Erase
    | Remove
    | Withdraw
    | Void
    | PaymentCoverage
    | Digest
    | Payment
    | Work
    | Note
    | Attachment
    | RelatedCase
    | Owner
    | CaseReader
    | CaseRegistrar
    | CaseHandler
    | PaymentRecorder
    | DataSteward
    | Auditor
    | Cancel
    | Clear
    | Summary
    | Copy
    | FollowUp
    | Approval

module Concept =
    let private vocabulary =
        Vocabulary.ofUnion<Concept> "concept" TokenCasing.CamelCase None

    let all = Vocabulary.all vocabulary
    let token = Vocabulary.token vocabulary

    let part =
        function
        | PartKind.Case -> Concept.Case
        | PartKind.Payment -> Concept.Payment
        | PartKind.Work -> Concept.Work
        | PartKind.Reminder -> Concept.Reminder
        | PartKind.Note -> Concept.Note
        | PartKind.Attachment -> Concept.Attachment
        | PartKind.Party -> Concept.Party
        | PartKind.Link -> Concept.RelatedCase
        | PartKind.Person -> Concept.Account

    let aggregate =
        function
        | AggregateKind.Family -> Concept.Case
        | AggregateKind.Person -> Concept.Account

    let role =
        function
        | Role.Owner -> Concept.Owner
        | Role.CaseReader -> Concept.CaseReader
        | Role.CaseRegistrar -> Concept.CaseRegistrar
        | Role.CaseHandler -> Concept.CaseHandler
        | Role.PaymentRecorder -> Concept.PaymentRecorder
        | Role.DataSteward -> Concept.DataSteward
        | Role.Auditor -> Concept.Auditor
