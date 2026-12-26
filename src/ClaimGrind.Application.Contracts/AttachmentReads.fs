namespace ClaimGrind.Application.Contracts

open System
open ClaimGrind.Domain

type AttachmentReadRequest =
    {
        Target: CaseSelector
        AttachmentId: AttachmentId
    }

type AttachmentContent =
    {
        /// The person whom the read was authorized for.
        AuthorizedFor: ActorId
        CaseId: CaseId
        AttachmentId: AttachmentId
        Bytes: VerifiedAttachment
        Preview: AttachmentPreview option
    }

type AttachmentRow =
    {
        AttachmentId: AttachmentId
        Delivery: AttachmentIntent
        RecordedAt: DateTimeOffset
        RecordedBy: ActorRef
        CanWithdraw: bool
        CanPreview: bool
    }

    member row.Name = AttachmentIntent.name row.Delivery
    member row.Length = AttachmentIntent.length row.Delivery

/// A case can have at most AttachmentLimits.RetainedFiles current attachments.
type AttachmentPage =
    {
        Basis: WorkDateBasis
        CaseId: CaseId
        CaseReference: CaseReference
        Disclosure: Sequence
        Items: AttachmentRow list
        CanAdd: bool
    }
