namespace ClaimGrind.Wire

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Presentation
open ClaimGrind.Json

type TransferRejection =
    {
        Diagnostic: Refusal
        Advice: HumanAdvice
    }

/// Adapt already authorized outcomes to human messages; never load or decide a second result.
module HumanReplies =
    let private arguments values =
        values
        |> List.map (fun (name, value) ->
            name,
            match value with
            | JsonValue.Integer value -> PresentedValue.Count value
            | JsonValue.String value -> PresentedValue.Text value
            | _ -> invalidOp "Diagnostic arguments are declared scalar values.")
        |> Map.ofList

    let private message code values =
        {
            PresentedMessage.MessageId = DiagnosticCode.key code
            Arguments = arguments values
        }

    let private refusalAdvice refusal =
        let message =
            match refusal with
            | Refusal.Access(AccessRefusal.NotAuthorized required) ->
                PresentedMessage.authorization required
            | Refusal.Access(AccessRefusal.RequesterNotActive state) ->
                {
                    MessageId = RequesterGuidance.meaningId state
                    Arguments = Map.empty
                }
            | _ ->
                let code, values = DiagnosticCodecs.describe refusal
                message code values

        let parameters =
            match refusal with
            | Refusal.People(PeopleRefusal.HumanPrincipalRequired grant) ->
                Map.add "role" (ScreenEntries.code Role.vocabulary grant.Role) message.Arguments
            | Refusal.Access(AccessRefusal.HumanAccountRequired capability) ->
                Map.add
                    "capability"
                    (ScreenEntries.code Capability.vocabulary capability)
                    message.Arguments
            | Refusal.CaseDateRange upper ->
                Map.add
                    "field"
                    (PresentedValue.Message(
                        TaskInputPresentation.messageKey (TaskInputId.CaseDate upper) "label"
                    ))
                    message.Arguments
            | Refusal.Case(CaseRefusal.NotOffered requirement) ->
                Map.add
                    "requirement"
                    (PresentedValue.Message(CaseRequirement.messageId requirement))
                    message.Arguments
            | Refusal.Reminder(ReminderRuleRefusal.NotOffered state) ->
                Map.add
                    "state"
                    (PresentedValue.Code(
                        Vocabulary.name ReminderState.vocabulary,
                        ReminderState.token state
                    ))
                    message.Arguments
            | Refusal.OperationClockUnavailable(cutoff, observed) ->
                Map.ofList
                    [
                        "expiredBefore",
                        PresentedValue.Text(ClaimGrind.ValueFormat.CutoffInstant.format cutoff)
                        "observedAt", PresentedValue.Instant observed
                    ]
            | Refusal.OperationIdOutOfWindow(issued, observed) ->
                Map.ofList
                    [
                        "issuedAt", PresentedValue.Instant issued
                        "observedAt", PresentedValue.Instant observed
                    ]
            | _ -> message.Arguments

        {
            HumanAdvice.Message = { message with Arguments = parameters }
            Action = Refusals.action refusal
        }

    let transferRejection refusal =
        {
            Diagnostic = refusal
            Advice = refusalAdvice refusal
        }

    let transferRejectionCodec =
        Codec.record (fun diagnostic advice ->
            {
                Diagnostic = diagnostic
                Advice = advice
            })
        |> Codec.field "diagnostic" _.Diagnostic DiagnosticCodecs.scopedDiagnostic
        |> Codec.field "advice" _.Advice PresentedMessageCodecs.advice
        |> Codec.build
        |> Codec.named "TransferRejection"

    let private inputIssue (issue: InputIssue) =
        let target = TaskInputIssue.ofDomain issue
        let code, parameters = DiagnosticCodecs.describeIssue issue

        {
            HumanInputIssue.Input = target.Input
            Row = target.Row
            Message = message code parameters
        }

    let rejection refusal =
        let advice = refusalAdvice refusal

        match refusal with
        | Refusal.InvalidInput issues ->
            HumanRejection.Input(advice, InputIssues.toList issues |> List.map inputIssue)
        | Refusal.RevisionConflict conflict ->
            let document =
                match conflict.Changes with
                | Some(ConflictChanges.Page page) ->
                    HumanDocument.create
                        DocumentSubject.List
                        (TimelineScreen.rows page.NextCursor.IsNone page.Entries)
                        []
                        []
                        page.NextCursor
                        (ObservationBasis.Snapshot page.Basis)
                        (match page.Disclosure with
                         | HistoryDisclosure.Full -> HumanDisclosure.Full
                         | HistoryDisclosure.Summary -> HumanDisclosure.Summary
                         | HistoryDisclosure.Erased -> HumanDisclosure.Erased)
                        None
                | Some ConflictChanges.Withheld
                | None -> HumanDocument.empty HumanDisclosure.Withheld

            let links =
                conflict.ReadCaseId
                |> Option.map (fun id ->
                    {
                        NamedLink.Relation = LinkRelation.OpenCase
                        LabelId = "field.caseReference.label"
                        Link = Link.caseById id
                    })
                |> Option.toList

            HumanRejection.Conflict(
                advice,
                conflict.ActualRevision,
                { document with Links = links }
            )
        | _ -> HumanRejection.Refused advice

    let read describe outcome =
        {
            HumanReadReply.Outcome =
                match outcome with
                | Outcome.Succeeded value -> HumanReadOutcome.Succeeded(describe value)
                | Outcome.Rejected refusal -> HumanReadOutcome.Rejected(rejection refusal)
                | Outcome.Failed fault -> HumanReadOutcome.Failed fault
        }

    let private previewWith describe (reply: PreviewReply) =
        {
            HumanOperationReply.OperationId = reply.OperationId
            Outcome =
                match reply.Outcome with
                | Outcome.Succeeded(Previewed.Reviewed review) ->
                    HumanPreviewResult.Reviewed(describe review)
                | Outcome.Succeeded(Previewed.AlreadyAccepted receipt) ->
                    HumanPreviewResult.AlreadyAccepted(HumanReceiptDocument.ofCore receipt)
                | Outcome.Rejected value -> HumanPreviewResult.Rejected(rejection value)
                | Outcome.Failed value -> HumanPreviewResult.Failed value
        }

    let previewSubmission input reply =
        previewWith (HumanReviewDocument.ofSubmission input) reply

    let execute (reply: ExecuteReply) =
        {
            HumanOperationReply.OperationId = reply.OperationId
            Outcome =
                match reply.Outcome with
                | ExecuteResult.Accepted receipt ->
                    HumanExecuteResult.Accepted(HumanReceiptDocument.ofCore receipt)
                | ExecuteResult.AlreadyAccepted receipt ->
                    HumanExecuteResult.AlreadyAccepted(HumanReceiptDocument.ofCore receipt)
                | ExecuteResult.Rejected value -> HumanExecuteResult.Rejected(rejection value)
                | ExecuteResult.Failed value -> HumanExecuteResult.Failed value
                | ExecuteResult.ReceiptUnavailable -> HumanExecuteResult.ReceiptUnavailable
                | ExecuteResult.OutcomeUnknown -> HumanExecuteResult.OutcomeUnknown
                | ExecuteResult.CommittedUnanchored -> HumanExecuteResult.CommittedUnanchored
        }

    let lookup (reply: OperationReply<OperationLookupResult>) =
        let document screen =
            { HumanDocument.empty HumanDisclosure.None with
                Subject = DocumentSubject.Operation reply.OperationId
                Screen = screen
            }

        {
            HumanOperationReply.OperationId = reply.OperationId
            Outcome =
                match reply.Outcome with
                | Outcome.Succeeded(OperationLookupResult.Accepted(receipt, own)) ->
                    HumanLookupResult.Accepted(HumanReceiptDocument.ofCore receipt, own)
                | Outcome.Succeeded(OperationLookupResult.Pending finalAt) ->
                    HumanLookupResult.Pending(finalAt, document (OperationScreen.pending finalAt))
                | Outcome.Succeeded OperationLookupResult.NotAccepted ->
                    HumanLookupResult.NotAccepted(document (OperationScreen.notAccepted ()))
                | Outcome.Rejected value -> HumanLookupResult.Rejected(rejection value)
                | Outcome.Failed value -> HumanLookupResult.Failed value
        }

    let sessionTermination =
        function
        | SessionTerminationResult.Succeeded value ->
            HumanSessionTerminationResult.Succeeded(
                value.Self,
                SessionTerminationScreen.terminated value
            )
        | SessionTerminationResult.RetirementConfirmed ->
            HumanSessionTerminationResult.RetirementConfirmed(
                SessionTerminationScreen.retirementConfirmed ()
            )
        | SessionTerminationResult.Rejected refusal ->
            HumanSessionTerminationResult.Rejected(rejection refusal)
        | SessionTerminationResult.Failed fault -> HumanSessionTerminationResult.Failed fault
        | SessionTerminationResult.OutcomeUnknown ->
            HumanSessionTerminationResult.OutcomeUnknown(
                SessionTerminationScreen.terminationUnknown ()
            )
