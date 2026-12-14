module ClaimGrind.Tests.PeopleHistoryTests

open ClaimGrind.Wire.Export

open System
open System.IO
open System.Text
open System.Text.Json
open Microsoft.VisualBasic.FileIO
open Expecto
open ClaimGrind.Cli
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json
open ClaimGrind.TestSupport

let private accepted result =
    result |> Result.defaultWith (fun error -> failtestf "%A" error)

let private optionalActorFilter () =
    let actor = "019a6b00-0000-7000-8000-000000000001"

    let prepared =
        Grammar.prepare
            (fun () -> actor)
            [ "people"; "history"; "--actor-id"; actor; "--limit"; "1"; "--format"; "csv" ]
        |> accepted

    Expect.equal prepared.Format VerbFormat.Csv "Explicit safe CSV export"
    let frame = Frames.admit prepared.Bytes |> accepted
    Expect.equal (Frames.endpoint frame).Id Api.peopleHistory.Id "Derived read endpoint"
    let request = Api.peopleHistory.Input.Read "$" (Frames.input frame) |> accepted
    Expect.equal request.TargetActorId (Some(Guid.Parse actor)) "Optional target filter"

    Expect.isError
        (Grammar.prepare (fun () -> actor) [ "people"; "history"; actor ])
        "An optional filter cannot become an accidental positional operand"

let private csvSubjects () =
    let subject = "=SUM(A1),\"quoted\""
    let principal = PrincipalKey.human "https://issuer.example/" subject |> accepted
    let actor = CaseFixtures.actorId (Guid.Parse "019a6b00-0000-7000-8000-000000000001")

    let entry =
        {
            PeopleHistoryEntry.OperationId =
                CaseFixtures.operationId (Guid.Parse "019a6b00-0000-7000-8000-000000000001")
            Position = EffectPosition.create Sequence.first 0 |> Option.get
            OperationHash = EntryHash.zero
            RecordedAt = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            RecordedBy = AuthorityRef.Actor(DomainInputs.actorReference actor)
            Target = DomainInputs.actorReference actor
            Task = TaskId.ofLiteral "people.register"
            PrivateAvailable = true
            References = { Actors = []; Cases = [] }
            Changes =
                {
                    PersonPartDescription.Profiles = { Before = None; After = None }
                    Principal =
                        Some
                            {
                                Before = None
                                After = Some principal
                            }
                    Enabled = None
                    ProfilePresent = None
                    DisplayName = None
                    DigestEmail = None
                    Contact = None
                    Grants = []
                }
        }

    let csv =
        Array.append
            PeopleHistoryCsv.csvHeader
            (PeopleHistoryCsv.csvRows
                (MessageCatalogs.render LocalizationPolicy.defaultLanguage)
                [ entry ])

    use source = new StringReader(Encoding.UTF8.GetString csv)
    use reader = new TextFieldParser(source)
    reader.SetDelimiters [| "," |]
    reader.HasFieldsEnclosedInQuotes <- true
    let header = reader.ReadFields() |> nonNull
    let rows = ResizeArray<Map<string, string>>()

    while not reader.EndOfData do
        rows.Add(
            List.zip (Array.toList header) (reader.ReadFields() |> nonNull |> Array.toList)
            |> Map.ofList
        )

    Expect.contains
        (rows |> Seq.map (fun row -> row["field"]) |> Seq.toList)
        "principal.subject"
        "Principal components remain separately addressable"

    let subjectRow = rows |> Seq.find (fun row -> row["field"] = "principal.subject")

    Expect.equal
        subjectRow["after"]
        ("'" + subject)
        "Formula protection precedes independent RFC4180 decoding"

    let page =
        {
            PeopleHistoryPage.Basis = DomainInputs.workBasis
            Entries = [ entry ]
            NextCursor = None
        }

    let text =
        ViewText.render (RenderingContext.forLanguage "en") (AccessHistoryScreen.rows page.Entries)
        |> String.concat "\n"

    Expect.isFalse
        (text.Contains "{\"")
        "The people table renders human text; exact identity is retained in CSV and JSON"

    use json =
        JsonDocument.Parse(
            Codec.encode Api.peopleHistory.Output (RepresentationReply.Data(Outcome.Succeeded page))
        )

    let data =
        json.RootElement.GetProperty("outcome").GetProperty("data").GetProperty("entries")

    let actual =
        data[0]
            .GetProperty("changes")
            .GetProperty("principal")
            .GetProperty("after")
            .GetProperty("subject")
            .GetString()

    Expect.equal actual subject "Structured output stays exact"

[<Tests>]
let tests =
    testList
        "people history CLI"
        [
            testCase "optional actor filtering is named and CSV is admitted" optionalActorFilter
            testCase
                "CSV protects principal subjects while JSON and text retain authored values"
                csvSubjects
        ]
