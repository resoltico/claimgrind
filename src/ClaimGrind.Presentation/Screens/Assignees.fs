namespace ClaimGrind.Presentation

open System
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ScreenEntries

module AssigneesScreen =
    let assigneeColumns =
        [
            column
                "actor"
                "field.profile.displayName.label"
                Prominence.Primary
                false
                PresentedValue.Actor
            column "actorId" "input.actorId.label" Prominence.Secondary false (fun actor ->
                PresentedValue.Identifier(ActorId.format actor.ActorId))
        ]



    let private rows caseId revision rows =
        choiceScreen
            "label.noEligibleAccounts"
            (fun (row: ActorRef) -> ActorId.format row.ActorId)
            (fun row ->
                {
                    MessageId = "label.personChoice"
                    Arguments = Map.ofList [ "person", PresentedValue.Actor row ]
                })
            assigneeColumns
            (fun row ->
                Some(Link.person row.ActorId),
                [
                    TaskAffordances.work
                        caseId
                        revision
                        (Map.ofList
                            [
                                TaskAffordances.field BusinessField.ResponsibleActor,
                                TaskAffordances.text (ActorId.format row.ActorId)
                            ])
                        []
                ])
            rows

    let view (reply: AssigneePage) =
        rows reply.CaseId reply.WorkRevision reply.Items

    let document (value: AssigneePage) =
        HumanDocument.listPage value.Basis (view value) value.NextCursor
