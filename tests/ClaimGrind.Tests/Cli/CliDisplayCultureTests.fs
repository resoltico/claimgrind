module ClaimGrind.Tests.CliDisplayCultureTests

open System
open Expecto
open ClaimGrind.Cli
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport

[<Tests>]
let tests =
    testList
        "CLI regional display cultures"
        [
            testCase "all 17 native medium dates match the Web Intl control" (fun () ->
                let fixture =
                    IO.Path.Combine(
                        RepositoryRoot.find (),
                        "tests/fixtures/display-locale-dates.json"
                    )

                use goldens = Text.Json.JsonDocument.Parse(IO.File.ReadAllBytes fixture)

                let date =
                    goldens.RootElement.GetProperty("date").GetString()
                    |> nonNull
                    |> DomainInputs.date

                let expected = goldens.RootElement.GetProperty "expected"
                let locales = ClaimGrind.Presentation.LocalizationPolicy.displayLocales

                Expect.equal
                    (expected.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq)
                    (Set.ofList locales)
                    "Every locale has its own literal expectation"

                for locale in locales do
                    let rendering = RenderingContext.create "en" locale |> Option.get
                    let text = expected.GetProperty(locale).GetString() |> nonNull

                    Expect.equal
                        (ReplyTextFormat.date rendering date)
                        text
                        ("Web and CLI agree for " + locale))
            testCase "lists use separators in the selected display locale" (fun () ->
                for locale, expected in [ "ar-EG", "a، b"; "ja-JP", "a、b"; "en-GB", "a, b" ] do
                    let rendering = RenderingContext.create "en" locale |> Option.get
                    Expect.equal (ReplyTextFormat.list rendering [ "a"; "b" ]) expected locale)
            testCase "prepared display cultures are shared and immutable" (fun () ->
                for language in ClaimGrind.Presentation.LocalizationPolicy.languages do
                    let culture =
                        ReplyTextFormat.displayCulture (RenderingContext.forLanguage language)

                    Expect.isTrue culture.IsReadOnly "Culture is not mutable shared state"

                    Expect.isTrue
                        culture.DateTimeFormat.IsReadOnly
                        "Date conventions cannot change between calls"

                    Expect.isTrue
                        culture.NumberFormat.IsReadOnly
                        "Money conventions cannot change between calls"

                    Expect.isTrue
                        (obj.ReferenceEquals(
                            culture,
                            ReplyTextFormat.displayCulture (RenderingContext.forLanguage language)
                        ))
                        "Same finite language resource is reused"

                    Expect.throws
                        (fun () -> culture.NumberFormat.NumberDecimalSeparator <- "!")
                        "Callers cannot mutate exact money conventions")
            testCase
                "supported languages select explicit independent regional identities"
                (fun () ->
                    for language, expected in [ "en", "en-GB"; "lv", "lv-LV"; "ar", "ar-AE" ] do
                        Expect.equal
                            (ReplyTextFormat.displayCulture (RenderingContext.forLanguage language))
                                .Name
                            expected
                            "Neutral Arabic differs across Mac and Linux; the Latin-digit Arabic choice is explicit")
            testCase
                "grouping decimal symbols and all scales have independent literal goldens"
                (fun () ->
                    for language, expected in
                        [
                            "en",
                            [
                                "1,234.50 EUR"
                                "1,234.500 EUR"
                                "1,234 JPY"
                                "1 JPY"
                                "1.000 BHD"
                                "0.000 EUR"
                                "1,234.56 EUR"
                                "1,234 JPY"
                            ]
                            "lv",
                            [
                                "1\u00a0234,50 EUR"
                                "1\u00a0234,500 EUR"
                                "1\u00a0234 JPY"
                                "1 JPY"
                                "1,000 BHD"
                                "0,000 EUR"
                                "1\u00a0234,56 EUR"
                                "1\u00a0234 JPY"
                            ]
                            "ar",
                            [
                                "1,234.50 EUR"
                                "1,234.500 EUR"
                                "1,234 JPY"
                                "1 JPY"
                                "1.000 BHD"
                                "0.000 EUR"
                                "1,234.56 EUR"
                                "1,234 JPY"
                            ]
                        ] do
                        let actual =
                            [
                                ReplyTextFormat.money
                                    (RenderingContext.forLanguage language)
                                    (DomainInputs.money "1234.5" "EUR")
                                ReplyTextFormat.moneyWithScale
                                    (RenderingContext.forLanguage language)
                                    (DomainInputs.money "1234.5" "EUR")
                                    3
                                ReplyTextFormat.money
                                    (RenderingContext.forLanguage language)
                                    (DomainInputs.money "1234" "JPY")
                                ReplyTextFormat.money
                                    (RenderingContext.forLanguage language)
                                    (DomainInputs.money "1" "JPY")
                                ReplyTextFormat.money
                                    (RenderingContext.forLanguage language)
                                    (DomainInputs.money "1" "BHD")
                                ReplyTextFormat.moneyWithScale
                                    (RenderingContext.forLanguage language)
                                    (DomainInputs.money "0" "EUR")
                                    3
                                ReplyTextFormat.moneyWithScale
                                    (RenderingContext.forLanguage language)
                                    (DomainInputs.money "1234.56" "EUR")
                                    1
                                ReplyTextFormat.money
                                    (RenderingContext.forLanguage language)
                                    (DomainInputs.money "1234" "JPY")
                            ]

                        Expect.equal
                            actual
                            expected
                            "Grouping never replaces canonical precision or supplied display scale")
            testCase
                "forty-digit aggregate money stays exact in every CLI display culture"
                (fun () ->
                    let canonical = "1234567890123456789012345678901234567890.123"
                    let total = DecimalTotal.parse canonical |> CaseBuilders.accepted
                    let currency = Currency.parse "EUR" |> CaseBuilders.accepted

                    for language, expected in
                        [
                            "en", "1,234,567,890,123,456,789,012,345,678,901,234,567,890.123 EUR"
                            "lv",
                            "1\u00a0234\u00a0567\u00a0890\u00a0123\u00a0456\u00a0789\u00a0012\u00a0345\u00a0678\u00a0901\u00a0234\u00a0567\u00a0890,123 EUR"
                            "ar", "1,234,567,890,123,456,789,012,345,678,901,234,567,890.123 EUR"
                        ] do
                        Expect.equal
                            (ReplyTextFormat.moneyTotalWithScale
                                (RenderingContext.forLanguage language)
                                currency
                                total
                                3)
                            expected
                            "No conversion to Amount or floating point"

                    Expect.equal
                        (DecimalTotal.format total)
                        canonical
                        "Human grouping never changes the canonical aggregate")
            testCase
                "dates and observation footers share the declared Gregorian display culture"
                (fun () ->
                    let basis: WorkDateBasis =
                        {
                            ObservedAt = DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero)
                            BusinessDate = DateOnly(2026, 11, 4)
                            TimeZoneId = "Etc/UTC"
                        }

                    for language, date, footers in
                        [
                            "en",
                            "4 Nov 2026",
                            [
                                "Observed 4 Nov 2026 12:00 +00:00 · business date 4 Nov 2026 (Etc/UTC)"
                            ]
                            "lv",
                            "2026. gada 4. nov.",
                            [
                                "Novērots 2026. gada 4. nov. 12:00 +00:00 · darba datums 2026. gada 4. nov. (Etc/UTC)"
                            ]
                            "ar",
                            "04\u200f/11\u200f/2026",
                            [
                                "رُصد في 04\u200f/11\u200f/2026 12:00\u00a0م +00:00 ، تاريخ العمل 04\u200f/11\u200f/2026 (Etc/UTC)"
                                "رُصد في 04\u200f/11\u200f/2026 12:00 م +00:00 ، تاريخ العمل 04\u200f/11\u200f/2026 (Etc/UTC)"
                            ]
                        ] do
                        Expect.equal
                            (ReplyTextFormat.date
                                (RenderingContext.forLanguage language)
                                (DomainInputs.date "2026-11-04"))
                            date
                            "The business date is preserved"

                        Expect.contains
                            footers
                            (TextObservation.line (RenderingContext.forLanguage language) basis)
                            "Only the supplied snapshot provides the observation; the Arabic day-period separator follows platform locale data")
            testCase "Arabic day-period goldens keep exact locale date time and offset" (fun () ->
                let instant = DateTimeOffset(2026, 11, 4, 8, 0, 0, TimeSpan.Zero)

                let goldens =
                    [
                        "04\u200f/11\u200f/2026 8:00\u00a0ص +00:00"
                        "04\u200f/11\u200f/2026 8:00 ص +00:00"
                    ]

                let render language value =
                    TextDescriptorValue.render
                        (RenderingContext.forLanguage language)
                        (ClaimGrind.Presentation.PresentedValue.Instant value)

                Expect.contains
                    goldens
                    (render "ar" instant)
                    "Both observed ICU day-period separators retain the exact Arabic morning instant"

                Expect.isFalse
                    (List.contains (render "en" instant) goldens)
                    "A controlled wrong display locale is still rejected"

                Expect.isFalse
                    (List.contains (render "ar" (instant.AddDays 1.)) goldens)
                    "A controlled wrong date is still rejected"

                for incorrect in
                    [
                        "04\u200f/11\u200f/2026 9:00 ص +00:00"
                        "04\u200f/11\u200f/2026 8:00 ص +02:00"
                        "04\u200f/11\u200f/2026 8:00 م +00:00"
                        "04\u200f/11\u200f/2026 8:00  ص +00:00"
                        "04\u200f/11\u200f/2026 8:00\tص +00:00"
                        "04\u200f/11\u200f/2026 8:00\u2009ص +00:00"
                    ] do
                    Expect.isFalse
                        (List.contains incorrect goldens)
                        "Only NBSP or SPACE directly before the exact day-period token varies")
        ]
