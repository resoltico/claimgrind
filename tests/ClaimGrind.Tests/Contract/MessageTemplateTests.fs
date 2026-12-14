module ClaimGrind.Tests.MessageTemplateTests

open System
open System.IO
open System.Text.Json
open Expecto
open ClaimGrind.Cli
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.TestSupport

let private vectors () =
    File.ReadAllText(
        Path.Combine(RepositoryRoot.find (), "tests/fixtures/message-template-vectors.json")
    )
    |> JsonDocument.Parse

let private args (row: JsonElement) =
    row.GetProperty("arguments").EnumerateObject()
    |> Seq.map (fun property -> property.Name, property.Value.GetString() |> nonNull)
    |> Map.ofSeq

let private accepted () =
    use examples = vectors ()

    for row in examples.RootElement.GetProperty("accepted").EnumerateArray() do
        let source = row.GetProperty("source").GetString() |> nonNull
        let template = Template.parse source |> CaseBuilders.accepted
        let expected = row.GetProperty("expected").GetString() |> nonNull

        Expect.equal
            (Template.render template (args row))
            expected
            "Restricted ICU rendering matches the frozen independent example."

let private rejected () =
    use examples = vectors ()

    for row in examples.RootElement.GetProperty("rejected").EnumerateArray() do
        let source = row.GetString() |> nonNull

        Expect.isError
            (Template.parse source)
            "Malformed, unsupported and unsafe message text refuses."

    Expect.isError
        (Template.parse (String('x', 8001)))
        "Catalog messages retain their authored-text bound."

let private arguments () =
    let template =
        Template.parse "Request {operationId}: {result}." |> CaseBuilders.accepted

    Expect.equal
        (Template.arguments template)
        (Set.ofList [ "operationId"; "result" ])
        "Arguments are derived from the parsed template."

    for supplied in
        [
            Map.empty
            Map.ofList [ "operationId", "synthetic" ]
            Map.ofList [ "operationId", "synthetic"; "result", "accepted"; "extra", "value" ]
        ] do
        Expect.throws
            (fun () -> Template.render template supplied |> ignore)
            "Missing and extra producer arguments fail rather than silently degrading messages."

let private catalog () =
    let catalog =
        Messages.catalog [ "notice.accepted", "Accepted {operationId}." ]
        |> CaseBuilders.accepted

    Expect.equal
        (Messages.render catalog "notice.accepted" (Map.ofList [ "operationId", "synthetic" ]))
        "Accepted synthetic."
        "A host-admitted catalog renders without I/O."

    Expect.isError
        (Messages.catalog [ "notice.accepted", "first"; "notice.accepted", "second" ])
        "Duplicate authored keys refuse."

    Expect.isError
        (Messages.catalog [ "notice.invalid", "{count, number}" ])
        "Catalog admission validates every template."

    Expect.throws
        (fun () -> Messages.render catalog "notice.absent" Map.empty |> ignore)
        "Unknown message identities fail explicitly."

[<Tests>]
let tests =
    testList
        "restricted ICU message templates"
        [
            testCase "literal text, quoting and simple holes render" accepted
            testCase "unsupported syntax and unsafe literals refuse" rejected
            testCase "producer arguments exactly match template holes" arguments
            testCase "catalog admission rejects duplicate and invalid definitions" catalog
        ]

[<Tests>]
let integerPluralCategories =
    testList
        "integer plural categories"
        [
            for language, count, expected in
                [
                    "es", 1_000_000L, "many"
                    "lv", 11L, "zero"
                    "ar", 100L, "other"
                    "ar", 3L, "few"
                ] do
                yield
                    testCase $"{language} {count} selects {expected}" (fun () ->
                        Expect.equal
                            (PluralCategory.select language count)
                            expected
                            "CLDR integer cardinal category")

            yield
                testCase
                    "the CLI renders a region's declared count as a complete message"
                    (fun () ->
                        let region =
                            ScreenEntries.entryRegion
                                RegionRole.Notes
                                (Some "section.notes.label")
                                [
                                    ScreenEntries.value
                                        "note"
                                        "field.noteText.label"
                                        Prominence.Primary
                                        (PresentedValue.Text "Synthetic note")
                                ]

                        let options: TextTableOptions =
                            {
                                Width = 100
                                BoldHeader = false
                                IsTerminal = false
                            }

                        let lines language displayLocale quantity =
                            [ ScreenEntries.withCount "notes" quantity region ]
                            |> Screen.create
                            |> ViewText.renderWith
                                options
                                (RenderingContext.create language displayLocale |> Option.get)

                        Expect.contains
                            (lines "en" "en-GB" 2L)
                            "2 notes"
                            "Uses the whole English counted message"

                        Expect.contains
                            (lines "ar" "ar-EG" 3L)
                            "٣ ملاحظات"
                            "Uses Arabic digits and the few category"

                        Expect.hasLength
                            (lines "en" "en-GB" 0L)
                            2
                            "A zero caption is omitted as in the web section")
            for language, displayLocale, subject, quantity, expected in
                [
                    "es", "es-ES", "cases", 1_000_000L, "1.000.000 de expedientes"
                    "es", "es-ES", "payments", 1_000_000L, "1.000.000 de pagos"
                    "es", "es-ES", "notes", 1_000_000L, "1.000.000 de notas"
                    "es", "es-ES", "attachments", 1_000_000L, "1.000.000 de archivos adjuntos"
                    "es", "es-ES", "activity", 1_000_000L, "1.000.000 de entradas de actividad"
                    "es",
                    "es-ES",
                    "accessRequests",
                    1_000_000L,
                    "1.000.000 de solicitudes de acceso"
                    "ar", "ar-AE", "cases", 11L, "11 ملفًا"
                ] do
                yield
                    testCase $"counted wording in {language} for {subject}" (fun () ->
                        let region =
                            ScreenEntries.entryRegion
                                RegionRole.Facts
                                None
                                [
                                    ScreenEntries.value
                                        "value"
                                        "label.before"
                                        Prominence.Primary
                                        (PresentedValue.Text "Synthetic")
                                ]
                            |> ScreenEntries.withCount subject quantity

                        let rendering =
                            RenderingContext.create language displayLocale |> Option.get

                        let output = Screen.create [ region ] |> ViewText.render rendering

                        Expect.contains
                            output
                            expected
                            "The authored count message appears as a complete heading")
            yield
                testCase "all supported languages match the independent ICU samples" (fun () ->
                    let path =
                        Path.Combine(RepositoryRoot.find (), "tests/fixtures/integer-plurals.json")

                    use fixture = JsonDocument.Parse(File.ReadAllText path)

                    let languages =
                        fixture.RootElement.GetProperty("languages").EnumerateArray()
                        |> Seq.map (fun entry -> entry.GetString() |> nonNull)
                        |> Seq.toList

                    Expect.equal
                        (Set.ofList languages)
                        (Set.ofList LocalizationPolicy.languages)
                        "The sample covers all nine languages"

                    let samples = fixture.RootElement.GetProperty("samples")

                    Expect.isGreaterThan
                        (samples.GetArrayLength())
                        400
                        "The sample covers complete low-count periods and high boundaries"

                    for sample in samples.EnumerateArray() do
                        let count = sample[0].GetInt64()

                        for index, language in List.indexed languages do
                            Expect.equal
                                (PluralCategory.select language count)
                                (sample[index + 1].GetString() |> nonNull)
                                $"{language} selects the ICU category for {count}")
        ]
