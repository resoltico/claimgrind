namespace ClaimGrind.Wire

open ClaimGrind.ValueFormat
open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

open ClaimGrind.Json


module ReceiptCodecs =
    open Codec
    open ResponseScalars

    let disclosure =
        tagged
            "SnapshotDisclosure"
            [
                variant
                    "DISCLOSED"
                    SnapshotDisclosure.Disclosed
                    (function
                    | SnapshotDisclosure.Disclosed value -> Some value
                    | _ -> None)
                    ((record (fun state disposition reopenReason fields payment balances ->
                        {
                            DisclosedCaseReceipt.State = state
                            Disposition = disposition
                            ReopenReason = reopenReason
                            RecordedFields = fields
                            Payments = payment
                            Balances = balances
                        })
                     : Fields<DisclosedCaseReceipt, _>)
                     |> field "state" _.State ResponseCodecs.liveState
                     |> field "disposition" _.Disposition (nullable CaseStateCodecs.disposition)
                     |> optionalField "reopenReason" _.ReopenReason CaseStateCodecs.reason
                     |> field
                         "recordedFields"
                         _.RecordedFields
                         (list
                             (Vocabulary.all BusinessField.vocabulary).Length
                             (VocabularyCodec.create BusinessField.vocabulary))
                     |> field "payments" _.Payments (list 2 PaymentCodecs.entryDifference)
                     |> field "balances" _.Balances (PaymentCodecs.balances 0))
                unitVariant "WITHHELD" SnapshotDisclosure.Withheld
                unitVariant "ERASED" SnapshotDisclosure.Erased
            ]

    let private caseFields =
        (record (fun id reference revision act snapshot ->
            {
                CaseReceipt.CaseId = id
                Reference = reference
                Revision = revision
                Act = act
                Snapshot = snapshot
            })
        : Fields<CaseReceipt, _>)
        |> field "caseId" _.CaseId caseId
        |> field (BusinessField.key BusinessField.CaseReference) _.Reference caseReference
        |> field "revision" _.Revision positiveRevision
        |> field "act" _.Act (TaskVocabulary.forSubject ActSubject.Case)
        |> field "snapshot" _.Snapshot disclosure

    let private peopleEffect =
        (record (fun act id position assignmentChanged ->
            {
                PeopleReceiptEffect.Act = act
                Id = id
                Position = position
                AssignmentChanged = assignmentChanged
            })
        : Fields<PeopleReceiptEffect, _>)
        |> field "act" _.Act (TaskVocabulary.forSubject ActSubject.People)
        |> field "id" _.Id LedgerCodecs.effectId
        |> field "position" _.Position LedgerCodecs.effectPosition
        |> optionalField "assignmentChanged" _.AssignmentChanged boolean
        |> build
        |> named "PeopleReceiptEffect"

    let private peopleTarget =
        tagged
            "PeopleTargetDisclosure"
            [
                variant
                    "DISCLOSED"
                    PeopleTargetDisclosure.Disclosed
                    (function
                    | PeopleTargetDisclosure.Disclosed actor -> Some actor
                    | _ -> None)
                    (record id |> field "actor" id ActorCodecs.actorRef)
                variant
                    "WITHHELD"
                    PeopleTargetDisclosure.Withheld
                    (function
                    | PeopleTargetDisclosure.Withheld actor -> Some actor
                    | _ -> None)
                    (record id |> field "actorId" id actorId)
            ]

    let private peopleFields =
        (record (fun target act grants restrictions effects ->
            {
                PeopleReceipt.TargetActor = target
                Act = act
                Grants = defaultArg grants []
                RestrictedGrants = defaultArg restrictions []
                Effects = effects
            })
        : Fields<PeopleReceipt, _>)
        |> field "targetActor" _.TargetActor peopleTarget
        |> field "act" _.Act (TaskVocabulary.forSubject ActSubject.People)
        |> optionalField
            "grants"
            (fun receipt -> if receipt.Grants.IsEmpty then None else Some receipt.Grants)
            (list PeopleAdmission.MaximumGrants PartDescriptionCodecs.grant)
        |> optionalField
            "restrictedGrants"
            (fun receipt ->
                if receipt.RestrictedGrants.IsEmpty then
                    None
                else
                    Some receipt.RestrictedGrants)
            (list PeopleAdmission.MaximumGrants PartDescriptionCodecs.grantRestriction)

        |> field "effects" _.Effects (list PeopleReceipt.MaximumEffects peopleEffect)

    let private caseVariant =
        variant
            (ActSubject.token ActSubject.Case)
            ReceiptSubject.Case
            (function
            | ReceiptSubject.Case value -> Some value
            | _ -> None)
            caseFields

    let private workDisclosure =
        tagged
            "WorkDisclosure"
            [
                variant
                    "DISCLOSED"
                    WorkDisclosure.Disclosed
                    (function
                    | WorkDisclosure.Disclosed value -> Some value
                    | _ -> None)
                    (record id |> field "view" id WorkCodecs.workReadModel)
                unitVariant "WITHHELD" WorkDisclosure.Withheld
                unitVariant "ERASED" WorkDisclosure.Erased
            ]

    let private reminderDisclosure =
        tagged
            "ReminderDisclosure"
            [
                variant
                    "DISCLOSED"
                    ReminderDisclosure.Disclosed
                    (function
                    | ReminderDisclosure.Disclosed value -> Some value
                    | _ -> None)
                    (record id |> field "view" id WorkCodecs.reminder)
                unitVariant "WITHHELD" ReminderDisclosure.Withheld
                unitVariant "ERASED" ReminderDisclosure.Erased
            ]

    let private reminderVersion =
        (record (fun id revision snapshot ->
            {
                ReminderVersion.ReminderId = id
                Revision = revision
                Snapshot = snapshot
            })
        : Fields<ReminderVersion, _>)
        |> field "reminderId" _.ReminderId reminderId
        |> field "revision" _.Revision positiveRevision
        |> field "snapshot" _.Snapshot reminderDisclosure
        |> build
        |> named "ReminderVersion"

    let private reminderEffects =
        tagged
            "ReminderReceiptEffects"
            [
                variant
                    "SINGLE"
                    ReminderReceiptEffects.Single
                    (function
                    | ReminderReceiptEffects.Single value -> Some value
                    | _ -> None)
                    (record id |> field "reminder" id reminderVersion)
                variant
                    "COMPLETED_AND_PLANNED"
                    (fun (completed, next) ->
                        ReminderReceiptEffects.CompletedAndPlanned(completed, next))
                    (function
                    | ReminderReceiptEffects.CompletedAndPlanned(completed, next) ->
                        Some(completed, next)
                    | _ -> None)
                    (record (fun completed next -> completed, next)
                     |> field "completed" fst reminderVersion
                     |> field "next" snd reminderVersion)
            ]

    let private workReceiptFields =
        (record (fun parent reference revision act snapshot ->
            {
                WorkReceipt.CaseId = parent
                Reference = reference
                Revision = revision
                Act = act
                Snapshot = snapshot
            })
        : Fields<WorkReceipt, _>)
        |> field "caseId" _.CaseId caseId
        |> field "caseReference" _.Reference caseReference
        |> field "revision" _.Revision positiveRevision
        |> field "act" _.Act (TaskVocabulary.forSubject ActSubject.Work)
        |> field "snapshot" _.Snapshot workDisclosure

    let private attachmentDisclosure =
        tagged
            "AttachmentDisclosure"
            [
                variant
                    "DISCLOSED"
                    AttachmentDisclosure.Disclosed
                    (function
                    | AttachmentDisclosure.Disclosed value -> Some value
                    | _ -> None)
                    (record id |> field "view" id AttachmentCodecs.display)
                unitVariant "WITHHELD" AttachmentDisclosure.Withheld
                unitVariant "ERASED" AttachmentDisclosure.Erased
            ]

    let private attachmentReceiptFields =
        (record (fun parent reference id act snapshot ->
            {
                AttachmentReceipt.CaseId = parent
                Reference = reference
                AttachmentId = id
                Act = act
                Snapshot = snapshot
            })
        : Fields<AttachmentReceipt, _>)
        |> field "caseId" _.CaseId caseId
        |> field "caseReference" _.Reference caseReference
        |> field "attachmentId" _.AttachmentId AttachmentCodecs.id
        |> field "act" _.Act (TaskVocabulary.forSubject ActSubject.Attachment)
        |> field "snapshot" _.Snapshot attachmentDisclosure

    let private noteDisclosure =
        tagged
            "NoteDisclosure"
            [
                variant
                    "DISCLOSED"
                    NoteDisclosure.Disclosed
                    (function
                    | NoteDisclosure.Disclosed value -> Some value
                    | _ -> None)
                    (record id |> field "view" id WorkCodecs.note)
                unitVariant "WITHHELD" NoteDisclosure.Withheld
                unitVariant "ERASED" NoteDisclosure.Erased
            ]

    let private noteReceiptFields =
        (record (fun parent reference id act snapshot ->
            {
                NoteReceipt.CaseId = parent
                Reference = reference
                NoteId = id
                Act = act
                Snapshot = snapshot
            })
        : Fields<NoteReceipt, _>)
        |> field "caseId" _.CaseId caseId
        |> field "caseReference" _.Reference caseReference
        |> field "noteId" _.NoteId noteId
        |> field "act" _.Act (TaskVocabulary.forSubject ActSubject.Note)
        |> field "snapshot" _.Snapshot noteDisclosure

    let private partyDisclosure =
        tagged
            "PartyDisclosure"
            [
                variant
                    "DISCLOSED"
                    PartyDisclosure.Disclosed
                    (function
                    | PartyDisclosure.Disclosed value -> Some value
                    | _ -> None)
                    (record id |> field "content" id partyContent)
                unitVariant "WITHHELD" PartyDisclosure.Withheld
                unitVariant "ERASED" PartyDisclosure.Erased
            ]

    let private partyReceiptFields =
        (record (fun parent reference id revision act snapshot ->
            {
                PartyReceipt.CaseId = parent
                Reference = reference
                PartyId = id
                Revision = revision
                Act = act
                Snapshot = snapshot
            })
        : Fields<PartyReceipt, _>)
        |> field "caseId" _.CaseId caseId
        |> field "caseReference" _.Reference caseReference
        |> field "partyId" _.PartyId partyId
        |> field "revision" _.Revision positiveRevision
        |> field "act" _.Act (TaskVocabulary.forSubject ActSubject.Party)
        |> field "snapshot" _.Snapshot partyDisclosure

    let private linkReceiptFields =
        (record (fun parent reference id act ->
            {
                LinkReceipt.CaseId = parent
                Reference = reference
                LinkId = id
                Act = act
            })
        : Fields<LinkReceipt, _>)
        |> field "caseId" _.CaseId caseId
        |> field "caseReference" _.Reference caseReference
        |> field "linkId" _.LinkId linkId
        |> field "act" _.Act (TaskVocabulary.forSubject ActSubject.Link)

    let private reminderReceiptFields =
        (record (fun parent reference act effects ->
            {
                ReminderReceipt.CaseId = parent
                Reference = reference
                Act = act
                Effects = effects
            })
        : Fields<ReminderReceipt, _>)
        |> field "caseId" _.CaseId caseId
        |> field "caseReference" _.Reference caseReference
        |> field "act" _.Act (TaskVocabulary.forSubject ActSubject.Reminder)
        |> field "effects" _.Effects reminderEffects

    let subject =
        tagged
            "ReceiptSubject"
            [
                caseVariant
                variant
                    "WORK"
                    ReceiptSubject.Work
                    (function
                    | ReceiptSubject.Work value -> Some value
                    | _ -> None)
                    workReceiptFields
                variant
                    "ATTACHMENT"
                    ReceiptSubject.Attachment
                    (function
                    | ReceiptSubject.Attachment value -> Some value
                    | _ -> None)
                    attachmentReceiptFields
                variant
                    "NOTE"
                    ReceiptSubject.Note
                    (function
                    | ReceiptSubject.Note value -> Some value
                    | _ -> None)
                    noteReceiptFields
                variant
                    "PARTY"
                    ReceiptSubject.Party
                    (function
                    | ReceiptSubject.Party value -> Some value
                    | _ -> None)
                    partyReceiptFields
                variant
                    "RECORDED_CASE"
                    ReceiptSubject.RecordedCase
                    (function
                    | ReceiptSubject.RecordedCase value -> Some value
                    | _ -> None)
                    ((record (fun caseId reference ->
                        {
                            RecordedCaseReceipt.CaseId = caseId
                            Reference = reference
                        })
                     : Fields<RecordedCaseReceipt, _>)
                     |> field "caseId" _.CaseId caseId
                     |> field "caseReference" _.Reference caseReference)
                variant
                    "LINK"
                    ReceiptSubject.Link
                    (function
                    | ReceiptSubject.Link value -> Some value
                    | _ -> None)
                    linkReceiptFields
                variant
                    "REMINDER"
                    ReceiptSubject.Reminder
                    (function
                    | ReceiptSubject.Reminder value -> Some value
                    | _ -> None)
                    reminderReceiptFields
                variant
                    (ActSubject.token ActSubject.People)
                    ReceiptSubject.People
                    (function
                    | ReceiptSubject.People value -> Some value
                    | _ -> None)
                    peopleFields
            ]

    let private header subjectCodec =
        (record (fun id position at by subject basis ->
            {
                OperationId = id
                Position = position
                RecordedAt = at
                RecordedBy = by
                Subject = subject
                Basis = basis
            })
        : Fields<OperationReceipt, _>)
        |> field "operationId" _.OperationId operationId
        |> field "position" _.Position ResponseCodecs.position
        |> field "recordedAt" _.RecordedAt Codec.instant
        |> field "recordedBy" _.RecordedBy ActorCodecs.authorityRef
        |> field "subject" _.Subject subjectCodec
        |> field "basis" _.Basis workDateBasis
        |> build

    let private valid (receipt: OperationReceipt) =
        let reminder parent (version: ReminderVersion) =
            match version.Snapshot with
            | ReminderDisclosure.Disclosed value ->
                Reminder.id value = version.ReminderId
                && Reminder.revision value = version.Revision
                && Reminder.caseId value = parent
            | ReminderDisclosure.Withheld
            | ReminderDisclosure.Erased -> true

        let state expected (version: ReminderVersion) =
            match version.Snapshot with
            | ReminderDisclosure.Disclosed value -> Reminder.state value = expected
            | ReminderDisclosure.Withheld
            | ReminderDisclosure.Erased -> true

        match receipt.Subject with
        | ReceiptSubject.Work value ->
            match value.Snapshot with
            | WorkDisclosure.Disclosed work ->
                work.CaseId = value.CaseId && work.Revision = value.Revision
            | _ -> true
        | ReceiptSubject.Attachment value ->
            let creates =
                (ClaimGrind.Domain.Tasks.Registry.findDeclaration value.Act |> Option.get).Creates

            if creates then
                value.AttachmentId = AttachmentId.ofOperationId receipt.OperationId
            else
                match value.Snapshot with
                | AttachmentDisclosure.Disclosed _ -> false
                | _ -> true
        | ReceiptSubject.Note value ->
            let creates =
                (ClaimGrind.Domain.Tasks.Registry.findDeclaration value.Act |> Option.get).Creates

            (not creates || value.NoteId = NoteId.ofOperationId receipt.OperationId)
            && (match value.Snapshot with
                | NoteDisclosure.Disclosed note ->
                    Note.caseId note = value.CaseId
                    && Note.id note = value.NoteId
                    && ((Note.text note).IsSome = creates)
                | _ -> true)
        | ReceiptSubject.Link value ->
            let declaration =
                ClaimGrind.Domain.Tasks.Registry.findDeclaration value.Act |> Option.get

            not declaration.Creates
            || value.LinkId = LinkId.ofOperationId receipt.OperationId
        | ReceiptSubject.Reminder value ->
            match value.Effects with
            | ReminderReceiptEffects.CompletedAndPlanned(completed, next) ->
                completed.ReminderId <> next.ReminderId
                && next.ReminderId = ReminderId.ofOperationId receipt.OperationId
                && next.Revision = Revision.first
                && state ReminderState.Completed completed
                && state ReminderState.Pending next
                && reminder value.CaseId completed
                && reminder value.CaseId next
            | ReminderReceiptEffects.Single version ->
                reminder value.CaseId version
                && (not
                        (ClaimGrind.Domain.Tasks.Registry.findDeclaration value.Act |> Option.get)
                            .Creates
                    || (version.ReminderId = ReminderId.ofOperationId receipt.OperationId
                        && version.Revision = Revision.first))
        | _ -> true

    let receipt =
        header subject
        |> interpret
            (fun path value ->
                if valid value then
                    Ok value
                else
                    Error
                        {
                            Path = path
                            Reason =
                                ProblemReason.Rejected
                                    "Receipt effects disagree with their parent, operation, act or version."
                        })
            id
        |> named "OperationReceipt"
