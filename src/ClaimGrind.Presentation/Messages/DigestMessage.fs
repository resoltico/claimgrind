namespace ClaimGrind.Presentation

open System
open System.Globalization
open ClaimGrind.Domain

module DigestMessage =
    let subjectKey = "digest.subject"
    let linkKey = "digest.link"

    let countKey kind =
        Vocabulary.messageKey DigestCountKind.vocabulary kind "line"

    let contracts =
        [
            for key in PluralCategory.messageIds subjectKey do
                key, Set.singleton "count"
            linkKey, Set.singleton "url"
            for kind in Vocabulary.all DigestCountKind.vocabulary do
                for key in PluralCategory.messageIds (countKey kind) do
                    key, Set.singleton "count"
        ]

    let format catalog language (link: Uri) (counts: Map<DigestCountKind, int64>) =
        let culture =
            CultureInfo.GetCultureInfo((LocalizationPolicy.languageOption language).displayLocale)

        let number (value: int64) = value.ToString("N0", culture)

        let render key name value =
            Messages.render catalog key (Map.ofList [ name, value ])

        let renderCount family count =
            render (PluralCategory.messageId language family count) "count" (number count)

        let subject = renderCount subjectKey (Map.values counts |> Seq.sum)

        let body =
            [
                for kind in Vocabulary.all DigestCountKind.vocabulary do
                    match Map.tryFind kind counts with
                    | Some count when count > 0L -> renderCount (countKey kind) count
                    | _ -> ()
                render linkKey "url" link.AbsoluteUri
            ]
            |> String.concat "\n"

        subject, body
