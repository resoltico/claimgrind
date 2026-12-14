namespace ClaimGrind.Wire

open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Json

module ValueChangeCodecs =
    open Codec

    let change name value =
        (record (fun before after ->
            {
                ValueChange.Before = before
                After = after
            })
        : Fields<ValueChange<_>, _>)
        |> field "before" _.Before (nullable value)
        |> field "after" _.After (nullable value)
        |> build
        |> named name
