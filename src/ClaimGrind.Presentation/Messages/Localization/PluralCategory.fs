namespace ClaimGrind.Presentation

/// CLDR cardinal categories for integers (no fractional digits or compact exponent).
module PluralCategory =
    let categories = [ "zero"; "one"; "two"; "few"; "many"; "other" ]

    let select language (count: int64) =
        let language =
            LocalizationPolicy.tryLanguage language
            |> Option.defaultValue LocalizationPolicy.defaultLanguage

        let tail = abs (count % 100L)
        let digit = tail % 10L
        let one = count = 1L || count = -1L

        match language with
        | "en"
        | "de" -> if one then "one" else "other"
        | "es" ->
            if one then "one"
            elif count <> 0L && count % 1_000_000L = 0L then "many"
            else "other"
        | "lv" ->
            if digit = 0L || (tail >= 11L && tail <= 19L) then "zero"
            elif digit = 1L then "one"
            else "other"
        | "ar" ->
            match count with
            | 0L -> "zero"
            | 1L
            | -1L -> "one"
            | 2L
            | -2L -> "two"
            | _ when tail >= 3L && tail <= 10L -> "few"
            | _ when tail >= 11L -> "many"
            | _ -> "other"
        | _ -> "other"


    let messageIds family =
        categories |> List.map (fun category -> family + "." + category)

    let messageId language family count = family + "." + select language count
