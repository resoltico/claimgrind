namespace ClaimGrind.ValueFormat

open ClaimGrind.Domain
open ClaimGrind.Json

module InputAtomCodecs =
    open Codec

    let scalarBranches =
        [
            branch
                InputValue.Text
                (function
                | InputValue.Text value -> Some value
                | _ -> None)
                text
            branch
                InputValue.Integer
                (function
                | InputValue.Integer value -> Some value
                | _ -> None)
                (integer -SafeInteger.Maximum SafeInteger.Maximum)
            branch
                InputValue.Boolean
                (function
                | InputValue.Boolean value -> Some value
                | _ -> None)
                boolean
            branch
                (fun () -> InputValue.Null)
                (function
                | InputValue.Null -> Some()
                | _ -> None)
                nullValue
        ]

    let atom = choice "InputAtom" scalarBranches
