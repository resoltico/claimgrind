namespace ClaimGrind.Domain

open System.Globalization
open System.Text

module TextSearch =
    // Letter ranges from the Unicode Script property, after compatibility decomposition.
    let private foldingBase (rune: Rune) =
        let within first last =
            first <= rune.Value && rune.Value <= last

        Rune.IsLetter rune
        && (within 0x0041 0x007A
            || within 0x00C0 0x02AF
            || within 0x0370 0x03E1
            || within 0x03F0 0x052F
            || within 0x1C80 0x1C8A
            || within 0x1D00 0x1DBF
            || within 0x1E00 0x1FFF
            || within 0x2C60 0x2C7F
            || within 0xA640 0xA69F
            || within 0xA722 0xA7FF
            || within 0xAB30 0xAB69
            || within 0x1DF00 0x1DF2A)

    let private append (result: StringBuilder) (rune: Rune) =
        let value =
            match (Rune.ToLowerInvariant rune).Value with
            | 0x00DF -> "ss"
            | 0x00E6 -> "ae"
            | 0x0153 -> "oe"
            | 0x00F8 -> "o"
            | 0x0111 -> "d"
            | 0x0142 -> "l"
            | 0x00F0 -> "d"
            | 0x00FE -> "th"
            | 0x0131 -> "i"
            | 0x03C2 -> "σ"
            | _ -> rune.ToString()

        result.Append value |> ignore

    let normalize (value: string) =
        let result = StringBuilder(value.Length)
        let mutable foldMarks = false

        for rune in value.Normalize(NormalizationForm.FormKD).EnumerateRunes() do
            match Rune.GetUnicodeCategory rune with
            | UnicodeCategory.NonSpacingMark when foldMarks -> ()
            | UnicodeCategory.NonSpacingMark
            | UnicodeCategory.EnclosingMark
            | UnicodeCategory.SpacingCombiningMark -> append result rune
            | _ ->
                foldMarks <- foldingBase rune
                append result rune

        result.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant()
