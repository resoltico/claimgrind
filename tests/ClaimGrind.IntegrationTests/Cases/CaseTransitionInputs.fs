module internal ClaimGrind.TestSupport.CaseTransitionInputs

open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.TestSupport

let closed =
    Map.ofList [ Submissions.field BusinessField.Outcome, SubmissionValue.Text "OTHER" ]

let reopened =
    Map.ofList
        [
            Submissions.input InputTarget.Reason, SubmissionValue.Text "Synthetic work resumed"
        ]
