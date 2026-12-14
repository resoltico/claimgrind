namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain

/// Explicit attachments for the compositions used by existing interfaces.
module ClientCompositions =
    let private declared token =
        let id = TaskId.ofLiteral token

        ClaimGrind.Domain.Tasks.Registry.findDeclaration id
        |> Option.defaultWith (fun () -> invalidOp "A composition requires a declared ledger task.")
        |> _.Id

    let accountRegistration = declared "people.register"
    let admission = declared "people.admit"
    let attachmentEntry = declared "attachment.add"
    let attachmentWithdrawal = declared "attachment.withdraw"
    let noteEntry = declared "note.add"
    let linkEntry = declared "link.add"
    let linkRemoval = declared "link.remove"
    let assignment = declared "work.update"
    let reminderCreation = declared "reminder.create"
    let reminderCompletion = declared "reminder.complete"
    let noteRemoval = declared "note.remove"
    let paymentRemoval = declared "case.removePayment"
    let paymentCorrection = declared "case.correctPayment"

    let paymentActions = [ paymentRemoval; paymentCorrection ]
