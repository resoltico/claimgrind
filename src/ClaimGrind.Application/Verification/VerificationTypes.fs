namespace ClaimGrind.Application.Verification

open ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open System
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

module internal VerificationChecks =
    type Builder() =
        member _.Bind(value, binder) = Result.bind binder value
        member _.Return(value) = Ok value
        member _.ReturnFrom(value) = value
        member _.Zero() = Ok()

    let result = Builder()

    let divergence sequence finding =
        {
            Sequence = sequence
            Finding = finding
            Attachment = None
        }

    let require sequence finding condition =
        if condition then
            Ok()
        else
            Error(divergence sequence finding)

    let capture sequence finding read =
        try
            Ok(read ())
        with
        | :? InvalidOperationException
        | :? InvalidCastException
        | :? ArgumentException
        | :? FormatException
        | :? OverflowException -> Error(divergence sequence finding)

    let known sequence finding =
        function
        | Some value -> Ok value
        | None -> Error(divergence sequence finding)
