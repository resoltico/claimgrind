namespace ClaimGrind.Cli

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation

module internal HumanText =
    let private message (rendering: RenderingContext) (value: PresentedMessage) =
        value.Arguments
        |> Map.map (fun _ value -> TextDescriptorValue.argument rendering value)
        |> MessageCatalogs.render rendering.Language value.MessageId

    let advice (rendering: RenderingContext) (value: HumanAdvice) =
        [ message rendering value.Message ]

    let fault (rendering: RenderingContext) value =
        [
            MessageCatalogs.render
                rendering.Language
                (DiagnosticCode.key (CoreFault.token value))
                Map.empty
        ]

    let private issue (rendering: RenderingContext) (value: HumanInputIssue) =
        let label =
            TaskInputPresentation.messageKey value.Input "label"
            |> ReplyTextFormat.label rendering

        label + ": " + message rendering value.Message

    let rejection details (rendering: RenderingContext) =
        function
        | HumanRejection.Input(_, issues) ->
            ReplyTextFormat.sectionCount rendering "fieldsToCheck" (int64 issues.Length)
            :: (issues |> List.map (issue rendering))
        | HumanRejection.Conflict(value, actual, document) ->
            let render =
                if
                    document.Links
                    |> List.exists (fun link -> link.Relation = LinkRelation.OpenCase)
                then
                    ViewText.renderActionableRefusal
                else
                    ViewText.renderDocument

            advice rendering value
            @ [
                ReplyTextFormat.line rendering "label.revisionLabel" (Revision.format actual)
            ]
            @ render details rendering document
        | HumanRejection.Refused value -> advice rendering value

    let read details (rendering: RenderingContext) (reply: HumanReadReply) =
        match reply.Outcome with
        | HumanReadOutcome.Succeeded document -> ViewText.renderDocument details rendering document
        | HumanReadOutcome.Failed value -> fault rendering value
        | HumanReadOutcome.Rejected value -> rejection details rendering value
