namespace ClaimGrind.Wire

open ClaimGrind.ValueFormat
open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts

open ClaimGrind.Json


module ReplyCodecs =
    open Codec

    let private data codec = record id |> field "data" id codec

    let readReply name (codec: Codec<'T>) : Codec<Outcome<Presented<'T>>> =
        let outcome =
            tagged
                (name + ".Outcome")
                [
                    variant
                        "SUCCEEDED"
                        Outcome.Succeeded
                        (function
                        | Outcome.Succeeded value -> Some value
                        | _ -> None)
                        ((record (fun data view -> { Presented.Data = data; View = view })
                         : Fields<Presented<'T>, _>)
                         |> field "data" _.Data codec
                         |> field "view" _.View ScreenCodecs.screen)
                    variant
                        "REJECTED"
                        Outcome.Rejected
                        (function
                        | Outcome.Rejected value -> Some value
                        | _ -> None)
                        (record id |> field "rejection" id DiagnosticCodecs.diagnostic)
                    |> namedTaggedVariant "DataRejected"
                    variant
                        "FAILED"
                        Outcome.Failed
                        (function
                        | Outcome.Failed value -> Some value
                        | _ -> None)
                        (record id |> field "fault" id DiagnosticCodecs.fault)
                    |> namedTaggedVariant "Failed"
                ]

        record id |> field "outcome" id outcome |> build |> named name

    let dataReadReply name (codec: Codec<'value>) : Codec<Outcome<'value>> =
        let outcome =
            tagged
                (name + ".Outcome")
                [
                    variant
                        "SUCCEEDED"
                        Outcome.Succeeded
                        (function
                        | Outcome.Succeeded value -> Some value
                        | _ -> None)
                        (data codec)
                    variant
                        "REJECTED"
                        Outcome.Rejected
                        (function
                        | Outcome.Rejected value -> Some value
                        | _ -> None)
                        (record id |> field "rejection" id DiagnosticCodecs.diagnostic)
                    |> namedTaggedVariant "DataRejected"
                    variant
                        "FAILED"
                        Outcome.Failed
                        (function
                        | Outcome.Failed value -> Some value
                        | _ -> None)
                        (record id |> field "fault" id DiagnosticCodecs.fault)
                    |> namedTaggedVariant "Failed"
                ]

        record id |> field "outcome" id outcome |> build |> named name

    let operationReply name outcome =
        (record (fun operationId value ->
            {
                OperationReply.OperationId = operationId
                Outcome = value
            })
        : Fields<OperationReply<'value>, _>)
        |> field "operationId" _.OperationId uuid
        |> flatten _.Outcome (record id |> field "outcome" id outcome)
        |> build
        |> named name

    let private target =
        tagged
            "ReviewTarget"
            [
                variant
                    "CASE"
                    (fun (id, reference) -> ReviewTarget.Case(id, reference))
                    (function
                    | ReviewTarget.Case(id, reference) -> Some(id, reference)
                    | _ -> None)
                    (record (fun id reference -> id, reference)
                     |> field "caseId" fst ResponseScalars.caseId
                     |> field "caseReference" snd ResponseScalars.caseReference)
                unitVariant "OPENING" ReviewTarget.Opening
                variant
                    "PERSON"
                    ReviewTarget.Person
                    (function
                    | ReviewTarget.Person value -> Some value
                    | _ -> None)
                    (record id |> field "actor" id (nullable ActorCodecs.actorRef))
            ]

    let private reviewedScope =
        tagged
            "ReviewedAccessScope"
            [
                unitVariant "INSTALLATION" ReviewedAccessScope.Installation
                variant
                    "SELECTED_CASE"
                    ReviewedAccessScope.SelectedCase
                    (function
                    | ReviewedAccessScope.SelectedCase id -> Some id
                    | _ -> None)
                    (record id |> field "caseId" id ResponseScalars.caseId)
                unitVariant "OTHER_CASE_ASSIGNMENTS" ReviewedAccessScope.OtherCaseAssignments
            ]

    let private reviewedCapability =
        (record (fun scope capability before after ->
            {
                ReviewedCapability.Scope = scope
                Capability = capability
                Before = before
                After = after
            })
        : Fields<ReviewedCapability, _>)
        |> field "scope" _.Scope reviewedScope
        |> field "capability" _.Capability (VocabularyCodec.create Capability.vocabulary)
        |> field "before" _.Before boolean
        |> field "after" _.After boolean
        |> build
        |> named "ReviewedCapability"

    let private reviewedAccess =
        (record (fun changed capabilities restricted ->
            {
                ReviewedPeopleAccess.AssignmentChanged = changed
                Capabilities = capabilities
                RestrictedGrants = restricted
            })
        : Fields<ReviewedPeopleAccess, _>)
        |> optionalField "assignmentChanged" _.AssignmentChanged boolean
        |> field
            "capabilities"
            _.Capabilities
            (list ((PeopleAdmission.MaximumGrants + 2) * Capability.all.Length) reviewedCapability)
        |> field
            "restrictedGrants"
            _.RestrictedGrants
            (list PeopleAdmission.MaximumGrants PartDescriptionCodecs.grantRestriction)
        |> build
        |> named "ReviewedPeopleAccess"

    let private paymentCurrencyMismatch =
        record (fun entry decision ->
            {
                PaymentCurrencyMismatch.EntryCurrency = entry
                DecisionCurrency = decision
            })
        |> field "entryCurrency" _.EntryCurrency ResponseScalars.currencyCode
        |> field "decisionCurrency" _.DecisionCurrency ResponseScalars.currencyCode
        |> build

    let private attachmentNameChange =
        record (fun supplied stored ->
            {
                AttachmentNameChange.Supplied = supplied
                Stored = stored
            })
        |> field "supplied" _.Supplied (boundedUtf8Text 0 AttachmentName.MaximumCandidateBytes)
        |> field "stored" _.Stored AttachmentCodecs.name
        |> build

    /// The declaration decides; a reply that says otherwise comes from another contract.
    let private stated requiresApproval (review: OperationReview) =
        if review.RequiresApproval = defaultArg requiresApproval false then
            Ok review
        else
            Error "The review contradicts its task's declaration."

    let review =
        (record
            (fun
                task
                target
                references
                binding
                changes
                opening
                reviewFacts
                context
                changesOwnSignInIdentity
                payees
                paymentCurrency
                nameChange
                access
                requiresApproval ->
                {
                    OperationReview.Task = task
                    Target = target
                    References = references
                    Binding = binding
                    Changes = changes
                    Opening = opening
                    ReviewFacts = defaultArg reviewFacts []
                    Context = context
                    ChangesOwnSignInIdentity = defaultArg changesOwnSignInIdentity false
                    PaymentPayees = defaultArg payees []
                    PaymentCurrencyMismatch = paymentCurrency
                    AttachmentNameChange = nameChange
                    PeopleAccess = access
                }
                |> stated requiresApproval)
        : Fields<OperationReview, _>)
        |> field "task" _.Task TaskVocabulary.codec
        |> field "target" _.Target target
        |> field "references" _.References PartDescriptionCodecs.references
        |> field "binding" _.Binding ClaimGrind.ValueFormat.BindingCodecs.reviewBinding
        |> field "changes" _.Changes (list 50 PartDescriptionCodecs.part)
        |> optionalField "opening" _.Opening PartDescriptionCodecs.opening
        |> optionalField
            "reviewFacts"
            (fun review ->
                if review.ReviewFacts.IsEmpty then
                    None
                else
                    Some review.ReviewFacts)
            (list
                (Vocabulary.all ReviewFact.vocabulary).Length
                (VocabularyCodec.create ReviewFact.vocabulary))
        |> field "context" _.Context ResponseCodecs.runtimeContext
        |> optionalField
            "changesOwnSignInIdentity"
            (fun review -> if review.ChangesOwnSignInIdentity then Some true else None)
            boolean
        |> optionalField
            "paymentPayees"
            (fun review ->
                if review.PaymentPayees.IsEmpty then
                    None
                else
                    Some review.PaymentPayees)
            (list 2 PaymentCodecs.payee)
        |> optionalField "paymentCurrencyMismatch" _.PaymentCurrencyMismatch paymentCurrencyMismatch
        |> optionalField "attachmentNameChange" _.AttachmentNameChange attachmentNameChange
        |> optionalField "peopleAccess" _.PeopleAccess reviewedAccess
        |> optionalField
            "requiresApproval"
            (fun review -> if review.RequiresApproval then Some true else None)
            boolean
        |> buildResult (fun path reason -> { Path = path; Reason = reason })
        |> named "OperationReview"

    let private reviewed = record id |> field "review" id review |> build

    let private previewResult =
        tagged
            "PreviewResult"
            [
                variant
                    "REVIEWED"
                    (Previewed.Reviewed >> Outcome.Succeeded)
                    (function
                    | Outcome.Succeeded(Previewed.Reviewed value) -> Some value
                    | _ -> None)
                    (data reviewed)
                variant
                    "ALREADY_ACCEPTED"
                    (Previewed.AlreadyAccepted >> Outcome.Succeeded)
                    (function
                    | Outcome.Succeeded(Previewed.AlreadyAccepted value) -> Some value
                    | _ -> None)
                    (data ReceiptCodecs.receipt)
                variant
                    "REJECTED"
                    Outcome.Rejected
                    (function
                    | Outcome.Rejected value -> Some value
                    | _ -> None)
                    (record id |> field "rejection" id DiagnosticCodecs.diagnostic)
                |> namedTaggedVariant "DataRejected"
                variant
                    "FAILED"
                    Outcome.Failed
                    (function
                    | Outcome.Failed value -> Some value
                    | _ -> None)
                    (record id |> field "fault" id DiagnosticCodecs.fault)
                |> namedTaggedVariant "Failed"
            ]

    let preview =
        (record (fun id outcome ->
            {
                PreviewReply.OperationId = id
                Outcome = outcome
            })
        : Fields<PreviewReply, _>)
        |> field "operationId" _.OperationId Codec.uuid
        |> field "outcome" _.Outcome previewResult
        |> build
        |> named "DataPreviewReply"

    let private executeResult =
        tagged
            "ExecuteResult"
            [
                variant
                    "ACCEPTED"
                    ExecuteResult.Accepted
                    (function
                    | ExecuteResult.Accepted value -> Some value
                    | _ -> None)
                    (data ReceiptCodecs.receipt)
                variant
                    "ALREADY_ACCEPTED"
                    ExecuteResult.AlreadyAccepted
                    (function
                    | ExecuteResult.AlreadyAccepted value -> Some value
                    | _ -> None)
                    (data ReceiptCodecs.receipt)
                variant
                    "REJECTED"
                    ExecuteResult.Rejected
                    (function
                    | ExecuteResult.Rejected value -> Some value
                    | _ -> None)
                    (record id |> field "rejection" id DiagnosticCodecs.diagnostic)
                |> namedTaggedVariant "DataRejected"
                variant
                    "FAILED"
                    ExecuteResult.Failed
                    (function
                    | ExecuteResult.Failed value -> Some value
                    | _ -> None)
                    (record id |> field "fault" id DiagnosticCodecs.fault)
                |> namedTaggedVariant "Failed"
                variant
                    "RECEIPT_UNAVAILABLE"
                    (fun () -> ExecuteResult.ReceiptUnavailable)
                    (function
                    | ExecuteResult.ReceiptUnavailable -> Some()
                    | _ -> None)
                    (data nullValue)
                variant
                    "OUTCOME_UNKNOWN"
                    (fun () -> ExecuteResult.OutcomeUnknown)
                    (function
                    | ExecuteResult.OutcomeUnknown -> Some()
                    | _ -> None)
                    (data nullValue)
                variant
                    "COMMITTED_UNANCHORED"
                    (fun () -> ExecuteResult.CommittedUnanchored)
                    (function
                    | ExecuteResult.CommittedUnanchored -> Some()
                    | _ -> None)
                    (data nullValue)
            ]

    let execute =
        (record (fun id outcome ->
            {
                ExecuteReply.OperationId = id
                Outcome = outcome
            })
        : Fields<ExecuteReply, _>)
        |> field "operationId" _.OperationId Codec.uuid
        |> field "outcome" _.Outcome executeResult
        |> build
        |> named "DataExecuteReply"
