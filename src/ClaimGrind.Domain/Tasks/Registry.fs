namespace ClaimGrind.Domain.Tasks

open ClaimGrind.Domain

/// The only inventory of ledgered tasks, including the operator-only initializer.
module Registry =
    let openCase = ClaimGrind.Domain.Tasks.Case.Open.task
    let provisionOwner = ClaimGrind.Domain.Tasks.People.ProvisionOwner.task
    let recoverOwner = ClaimGrind.Domain.Tasks.People.RecoverOwner.task
    let endAccess = ClaimGrind.Domain.Tasks.People.EndAccess.task

    let all =
        [
            Task.Opening openCase
            ClaimGrind.Domain.Tasks.Case.AmendRegistration.task
            ClaimGrind.Domain.Tasks.Case.Correct.task
            ClaimGrind.Domain.Tasks.Case.Decide.task
            ClaimGrind.Domain.Tasks.Case.ReviseDecision.task
            ClaimGrind.Domain.Tasks.Case.WithdrawDecision.task
            ClaimGrind.Domain.Tasks.Case.RecordPayment.task
            ClaimGrind.Domain.Tasks.Case.RemovePayment.task
            ClaimGrind.Domain.Tasks.Case.CorrectPayment.task
            ClaimGrind.Domain.Tasks.Case.Void.task
            ClaimGrind.Domain.Tasks.Case.Reinstate.task
            ClaimGrind.Domain.Tasks.Case.Close.task
            ClaimGrind.Domain.Tasks.Case.Reopen.task
            ClaimGrind.Domain.Tasks.Case.Erase.task
            provisionOwner
            recoverOwner
            endAccess
            ClaimGrind.Domain.Tasks.People.Register.task
            ClaimGrind.Domain.Tasks.People.Grant.task
            ClaimGrind.Domain.Tasks.People.Revoke.task
            ClaimGrind.Domain.Tasks.People.Enable.task
            ClaimGrind.Domain.Tasks.People.Disable.task
            ClaimGrind.Domain.Tasks.People.SetProfile.task
            ClaimGrind.Domain.Tasks.People.ChangeSignInIdentity.task
            ClaimGrind.Domain.Tasks.People.EraseProfile.task
            ClaimGrind.Domain.Tasks.People.Admit.task
            ClaimGrind.Domain.Tasks.Work.Update.task
            ClaimGrind.Domain.Tasks.Party.PartyTasks.add
            ClaimGrind.Domain.Tasks.Party.PartyTasks.update
            ClaimGrind.Domain.Tasks.Party.PartyTasks.remove
            ClaimGrind.Domain.Tasks.Note.Add.task
            ClaimGrind.Domain.Tasks.Note.Remove.task
            AttachmentTasks.add
            AttachmentTasks.withdraw
            ClaimGrind.Domain.Tasks.Link.Add.task
            ClaimGrind.Domain.Tasks.Link.Remove.task
            ClaimGrind.Domain.Tasks.Reminder.Create.task
            ClaimGrind.Domain.Tasks.Reminder.Update.task
            ClaimGrind.Domain.Tasks.Reminder.Complete.task
            ClaimGrind.Domain.Tasks.Reminder.Cancel.task
            ClaimGrind.Domain.Tasks.Reminder.Reopen.task
            ClaimGrind.Domain.Tasks.Reminder.CompleteAndPlanNext.task
        ]

    let declarations = all |> List.map Task.declaration

    let clientDeclarations =
        declarations |> List.filter (fun task -> task.Exposure = TaskExposure.Client)

    let private byId =
        all |> List.map (fun task -> (Task.declaration task).Id, task) |> Map.ofList

    let find id = Map.tryFind id byId
    let findDeclaration id = find id |> Option.map Task.declaration

    let openingReviewFacts = ClaimGrind.Domain.Tasks.Case.Open.reviewFacts

    let reviewFacts task changes =
        let describe =
            if task = ClaimGrind.Domain.Tasks.Case.Close.declaration.Id then
                fun (description: ClaimGrind.Domain.Changes.CasePartDescription) ->
                    description.Values.After
                    |> Option.map ClaimGrind.Domain.Tasks.Case.Close.reviewFacts
                    |> Option.defaultValue []
            elif
                task = ClaimGrind.Domain.Tasks.Case.AmendRegistration.declaration.Id
                || task = ClaimGrind.Domain.Tasks.Case.Correct.declaration.Id
            then
                ClaimGrind.Domain.Changes.CaseReviewFacts.registrationCorrection
            else
                fun _ -> []

        changes
        |> List.collect (fun (change: ClaimGrind.Domain.Changes.DescribedPart) ->
            match change.Description with
            | ClaimGrind.Domain.Changes.PartDescription.Case description -> describe description
            | _ -> [])

    let initialOwnerRoles = ClaimGrind.Domain.Tasks.People.ProvisionOwner.initialRoles

    let validateInitialOwnerRoles =
        ClaimGrind.Domain.Tasks.People.ProvisionOwner.validateRoles

    /// Tasks own recommendation ranks; this common selection never recommends a blocked task.
    let recommendation (offers: (TaskDeclaration * Availability) list) =
        offers
        |> List.choose (fun (declaration, available) ->
            if available.Blocked.IsSome then
                None
            else
                available.Recommendation |> Option.map (fun rank -> rank, declaration.Id))
        |> List.sortBy fst
        |> List.tryHead
        |> Option.map snd
