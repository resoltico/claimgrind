namespace ClaimGrind.ValueFormat

open System
open System.Globalization
open ClaimGrind.Json

/// Operational cutoffs preserve all ticks, independently of microsecond ledger recording time.
module CutoffInstant =
    open Codec

    let private preciseFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"

    let format (value: DateTimeOffset) =
        value.ToUniversalTime().ToString(preciseFormat, CultureInfo.InvariantCulture)

    let codec =

        patternedText
            28
            28
            "^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\\.[0-9]{7}Z$"
            (Some "date-time")
        |> interpret
            (fun path raw ->
                match
                    DateTimeOffset.TryParseExact(
                        raw,
                        preciseFormat,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal
                    )
                with
                | true, value -> Ok value
                | _ ->
                    Error
                        {
                            Path = path
                            Reason = ProblemReason.Rejected "Invalid precise UTC cutoff."
                        })
            format
