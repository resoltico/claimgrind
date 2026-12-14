namespace ClaimGrind.Domain

open Microsoft.FSharp.Reflection

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module InputTarget =
    // A total table maps each closed input target to its boundary identity.
    let token =
        function
        | InputTarget.Field field -> BusinessField.key field
        | InputTarget.OperationId -> "operationId"
        | InputTarget.ErasureReviewToken -> "erasureReviewToken"
        | InputTarget.ExpectedRevision -> "expectedRevision"
        | InputTarget.Group group -> RecordGroup.token group
        | InputTarget.Reason -> "reason"
        | InputTarget.PrincipalKind -> "principal.kind"
        | InputTarget.PrincipalIssuer -> "principal.issuer"
        | InputTarget.PrincipalSubject -> "principal.subject"
        | InputTarget.ProfileDisplayName -> "profile.displayName"
        | InputTarget.ProfileContact -> "profile.contact"
        | InputTarget.ProfileDigestEmail -> "profile.digestEmail"
        | InputTarget.DirectorySearch -> "directorySearch"
        | InputTarget.Grants -> "grants"
        | InputTarget.Role -> "role"
        | InputTarget.Scope -> "scope"
        | InputTarget.CaseId -> "caseId"
        | InputTarget.Limit -> "limit"
        | InputTarget.Cursor -> "cursor"
        | InputTarget.NoteId -> "noteId"
        | InputTarget.AttachmentId -> "attachmentId"
        | InputTarget.AttachmentName -> "attachmentName"
        | InputTarget.AttachmentLength -> "attachmentLength"
        | InputTarget.AttachmentDigest -> "attachmentDigest"
        | InputTarget.LinkId -> "linkId"
        | InputTarget.LinkTarget -> "relatedCase"
        | InputTarget.LinkTargetReference -> "relatedCaseReference"
        | InputTarget.LinkTargetId -> "relatedCaseId"
        | InputTarget.LinkNote -> "linkNote"
        | InputTarget.NoteText -> "noteText"
        | InputTarget.Parties -> "parties"
        | InputTarget.PartyId -> "partyId"
        | InputTarget.PartyRole -> "partyRole"
        | InputTarget.PartyName -> "partyName"
        | InputTarget.PartyDetails -> "partyDetails"
        | InputTarget.ExpectedPartyRevision -> "expectedPartyRevision"
        | InputTarget.ReminderId -> "reminderId"
        | InputTarget.PaymentId -> "paymentId"
        | InputTarget.PaymentDirection -> "direction"
        | InputTarget.PaymentReference -> "reference"
        | InputTarget.PaymentPayee -> "payee"
        | InputTarget.ReminderAction -> "reminderAction"
        | InputTarget.ReminderDueDate -> "reminderDueDate"
        | InputTarget.ReminderPlanKind -> "kind"
        | InputTarget.ReminderDoneOn -> "doneOn"
        | InputTarget.ExpectedWorkRevision -> "expectedWorkRevision"
        | InputTarget.ExpectedReminderRevision -> "expectedReminderRevision"
        | InputTarget.Text -> "text"

    let private values =
        let technical =
            FSharpType.GetUnionCases typeof<InputTarget>
            |> Array.filter (fun case -> case.GetFields().Length = 0)
            |> Array.map (fun case ->
                (FSharpValue.MakeUnion(case, [||]) |> nonNull) :?> InputTarget)
            |> Array.toList

        (CaseFields.declarations
         |> List.filter _.IsAuthored
         |> List.map (fun row -> InputTarget.Field row.Field))
        @ (Vocabulary.all RecordGroup.vocabulary |> List.map InputTarget.Group)
        @ technical

    let vocabulary = Vocabulary.define "field" values token
    let all = values |> List.map (fun value -> value, token value)

    let private orderedTargets =
        [
            yield InputTarget.OperationId
            yield InputTarget.Field BusinessField.CaseReference
            yield InputTarget.ExpectedRevision
            for group in Vocabulary.all RecordGroup.vocabulary do
                yield InputTarget.Group group
                yield! CaseFields.ofGroup group |> List.map InputTarget.Field
            yield InputTarget.Field BusinessField.ResponsibleActor
            yield InputTarget.Field BusinessField.HandlingSummary
            yield InputTarget.Reason
        ]

    let order target =
        orderedTargets
        |> List.tryFindIndex ((=) target)
        |> Option.defaultValue orderedTargets.Length
