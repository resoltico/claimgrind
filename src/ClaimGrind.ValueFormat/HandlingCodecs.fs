namespace ClaimGrind.ValueFormat

open ClaimGrind.Domain
open ClaimGrind.Json

module HandlingCodecs =
    open Codec

    let handlingWith name fields =
        tagged
            name
            [
                unitVariant "OPEN" Handling.Open
                variant "CLOSED" Handling.Closed Handling.closure fields
            ]

    let closureOutcome = VocabularyCodec.create ClosureOutcome.vocabulary

    let value =
        (record (fun outcome note ->
            {
                Closure.Outcome = outcome
                Note = note
            })
        : Fields<Closure, _>)
        |> field "outcome" _.Outcome closureOutcome
        |> optionalField "note" _.Note (ValueScalars.scalar NoteText.parse NoteText.format)
        |> handlingWith "Handling"
