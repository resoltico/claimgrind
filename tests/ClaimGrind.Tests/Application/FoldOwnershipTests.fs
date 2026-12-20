/// A part belongs to the family or profile that first recorded it. The fold refuses a later change
/// that records the same part under another owner before it decides anything.
module ClaimGrind.Tests.FoldOwnershipTests

open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Execution
open ClaimGrind.Tests.FoldRecords

let private family number =
    CaseSelector.Id(CaseId.ofOperationId (operation number))

let private note = inputs [ input InputTarget.NoteText "Synthetic note" ]

let private opened state number =
    buildWithNonce
        uniqueNonce
        id
        state
        number
        principal
        "case.open"
        (Binding.CaseNew Revision.zero)
        (opening number)

[<Tests>]
let tests =
    testList
        "fold part ownership"
        [
            testCase "a part recorded under a second family is a revision finding"
            <| fun () ->
                let _, start = owner ()
                let _, first = opened start 2
                let _, second = opened first 3

                let added, withNote =
                    buildWithNonce
                        uniqueNonce
                        id
                        second
                        4
                        principal
                        "note.add"
                        (Binding.NoteNew(family 2))
                        note

                let noteId = added.Changes.Head.PartId

                // A first revision of the same note under the second family: new to that family,
                // so only ownership can refuse it.
                let moved, _ =
                    recordWithNonce
                        uniqueNonce
                        (List.map (fun change -> { change with PartId = noteId }))
                        withNote
                        5
                        principal
                        "note.add"
                        (Binding.NoteNew(family 3))
                        note

                Expect.equal
                    (Fold.append installation withNote moved |> Result.map ignore)
                    (Error(FoldProblem.State RecordViolation.InvalidRevisionSequence))
                    "The moved part is refused by ownership"
        ]
