namespace ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

/// Message identities follow the declared concept and its consequence, never a task switch.
module PresentationKeys =
    let code vocabulary token =
        match vocabulary, token with
        | "actorAvailability", "DISABLED" -> "accountState.DISABLED.label"
        | "requesterState", "NO_ROLES" -> "accountState.NO_ROLES.label"
        | "headline", "CLOSED" -> "status.CLOSED.label"
        | "headline", "DECIDED" -> "progress.DECIDED.label"
        | "headline", "ERASED" -> "lifecycle.ERASED.label"
        | "headline", "OVERPAID" -> "progress.OVERPAID.label"
        | "headline", "PARTLY_PAID" -> "progress.PARTLY_PAID.label"
        | "headline", "UNDECIDED" -> "progress.UNDECIDED.label"
        | "headline", "VOIDED" -> "lifecycle.VOIDED.label"
        | "nextReminderTiming", "OVERDUE" -> "reminderDue.OVERDUE.label"
        | "nextReminderTiming", "UPCOMING" -> "reminderDue.UPCOMING.label"
        | "caseOrder", "REFERENCE" -> "field.caseReference.label"
        | "caseGrouping", "RESPONSIBLE" -> "field.responsibleActor.label"
        | "attention", "UNASSIGNED" -> "assignment.UNASSIGNED.label"
        | "missingCaseGroup", "UNASSIGNED" -> "assignment.UNASSIGNED.label"
        | "timelineKind", "WORK" -> "section.work.label"
        | "timelineKind", "REMINDER" -> "subject.REMINDER.label"
        | "timelineKind", "NOTE" -> "subject.NOTE.label"
        | "timelineKind", "PARTY" -> "subject.PARTY.label"
        | "timelineKind", "ATTACHMENT" -> "subject.ATTACHMENT.label"
        | "timelineFilter", "NOTES" -> "section.notes.label"
        | "timelineFilter", "ATTACHMENTS" -> "section.attachments.label"
        | _ -> vocabulary + "." + token + ".label"

    let consequence act =
        let declaration = TaskConsequences.declaration act

        let roleInput (input: TaskInputDeclaration) =
            input.Input = TaskInputId.Target InputTarget.Role

        let changesAccess =
            declaration.Inputs |> List.exists roleInput
            || declaration.Collections
               |> List.exists (fun collection -> collection.Inputs |> List.exists roleInput)

        let part =
            if
                declaration.Consequence <> Consequence.Routine
                || (declaration.Exposure = TaskExposure.Client && changesAccess)
            then
                "consequence"
            else
                "meaning"

        "task." + TaskId.token declaration.Id + "." + part
