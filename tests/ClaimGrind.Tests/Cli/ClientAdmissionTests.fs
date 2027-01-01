module ClaimGrind.Tests.ClientAdmissionTests

open ClaimGrind.CommandLine

open ClaimGrind.Cli

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open ClaimGrind.TestSupport
open System.Net.Http
open System.Net.Http.Headers
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json

let private fixture name =
    let root = ClaimGrind.TestSupport.RepositoryRoot.find ()
    JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, name)))

let private text (name: string) (sample: JsonElement) =
    sample.GetProperty(name).GetString() |> nonNull

let private payload (sample: JsonElement) =
    match sample.TryGetProperty "hex" with
    | true, value -> Convert.FromHexString(value.GetString() |> nonNull)
    | _ -> Encoding.UTF8.GetBytes(text "text" sample)

let private admits endpoint direction (bytes: byte array) =
    if direction = "response" then
        StrictJson.read Limits.MaximumResponseBytes bytes
        |> Result.bind (Api.admitOutput (Api.tryFind endpoint |> Option.get))
        |> Result.isOk
    else
        let prefix = Encoding.UTF8.GetBytes("{\"endpoint\":\"" + endpoint + "\",\"input\":")

        Array.concat [ prefix; bytes; Encoding.UTF8.GetBytes "}" ]
        |> ClaimGrind.Cli.Frames.admit
        |> Result.isOk

let private independentByteCases () =
    use document = fixture "tests/fixtures/client-byte-conformance.json"
    let cases = document.RootElement.GetProperty("cases").EnumerateArray() |> Seq.toList
    Expect.isNonEmpty cases "Literal byte controls are present"

    for sample in cases do
        Expect.equal
            (admits (text "endpoint" sample) (text "direction" sample) (payload sample))
            (sample.GetProperty("valid").GetBoolean())
            (text "id" sample)

let private independentProfileCases () =
    use document = fixture "tests/fixtures/client-byte-conformance.json"

    for sample in document.RootElement.GetProperty("profileCases").EnumerateArray() do
        Expect.equal
            (StrictJson.read Limits.MaximumResponseBytes (payload sample) |> Result.isOk)
            (sample.GetProperty("valid").GetBoolean())
            (text "id" sample)

    for sample in document.RootElement.GetProperty("mediaCases").EnumerateArray() do
        let values =
            sample.GetProperty("values").EnumerateArray()
            |> Seq.map (fun item -> item.GetString() |> nonNull)
            |> Seq.toList

        Expect.equal
            (HttpJson.acceptsMedia values)
            (sample.GetProperty("valid").GetBoolean())
            (sprintf "Singleton JSON content type for %A" values)

let private authoritativeIdentityAdmission () =
    use document = fixture "tests/fixtures/client-byte-conformance.json"
    let mutable count = 0

    for sample in document.RootElement.GetProperty("cases").EnumerateArray() do
        match sample.TryGetProperty "serverIdentityValid" with
        | true, expected ->
            count <- count + 1

            Expect.equal
                (Codec.decode Limits.MaximumRequestBytes Api.operationExecute.Input (payload sample)
                 |> Result.mapError _.Reason
                 |> Result.bind (fun submission ->
                     if OperationSubmission.syntax submission |> Option.isNone then
                         Ok()
                     else
                         Error(ProblemReason.Rejected "invalid principal"))
                 |> Result.isOk)
                (expected.GetBoolean())
                ("Unchanged authoritative identity admission: " + text "id" sample)
        | _ -> ()

    Expect.equal count 22 "All independent principal cases reach authoritative typed binding"

let private exactUuid () =
    let valid = "10000000-0000-7000-8000-00000000000a"

    for value, expected in
        [
            valid, true
            valid + "\n", false
            valid + "x", false
            valid.ToUpperInvariant(), false
            "00000000-0000-0000-0000-000000000000", false
        ] do
        let bytes = JsonSerializer.Serialize(value) |> Encoding.UTF8.GetBytes

        Expect.equal
            (Codec.decode 100 Codec.uuid bytes |> Result.isOk)
            expected
            "Unbounded UUID format consumes exactly one canonical nonempty UUID"

let private reminderRevisionAdmission () =
    let operationId = Guid.Parse "10000000-0000-7000-8000-000000000001"
    let reminderId = "30000000-0000-7000-8000-000000000001"

    let raw revision =
        sprintf
            """{"endpoint":"operation.execute","input":{"operationId":"%s","task":"reminder.complete","binding":{"kind":"REMINDER","target":{"kind":"REFERENCE","caseReference":"CC-55KW-SSJ4-8HMS-G1BH-73"},"reminderId":"%s","expectedRevision":%d},"inputs":{}}}"""
            (operationId.ToString("D"))
            reminderId
            revision
        |> Encoding.UTF8.GetBytes

    let refusal =
        CliReplies.encodeData
            Api.operationExecute
            {
                ExecuteReply.OperationId = operationId
                Outcome = ExecuteResult.Rejected(Refusal.Access AccessRefusal.ResourceUnavailable)
            }

    let mutable exchanges = 0

    use handler =
        new CliTransportFixture.Handler(fun _ ->
            exchanges <- exchanges + 1
            Task.FromResult(CliTransportFixture.response 200 refusal))

    use client = new HttpClient(handler, false)

    let access: RemoteServiceCall.Access =
        {
            InstallationId = Some(Guid.Parse "90000000-0000-7000-8000-000000000001")
            Service = Uri "https://localhost/"
            Authorization = AuthenticationHeaderValue("Bearer", "synthetic-validation-test")
        }

    let invoke frame beforeSend cancelled =
        RemoteServiceCall.send client access frame beforeSend cancelled

    let zeroCode, zeroBytes, _ = CliTransportFixture.call (raw 0) invoke
    let zero = Frames.decode zeroBytes |> CaseBuilders.accepted
    Expect.equal zeroCode 64 "An invalid raw reminder frame refuses cleanly"
    Expect.equal zero.Delivery DeliveryState.NotSent "Invalid revision never dispatches"

    match zero.Result with
    | FrameResult.LocalFailure(CliFailure.InvalidFrame InvalidFrameReason.Schema) -> ()
    | other -> failtestf "Expected existing invalid-frame refusal: %A" other

    Expect.equal exchanges 0 "Actual in-memory HTTP handler sees no exchange"
    let oneCode, oneBytes, _ = CliTransportFixture.call (raw 1) invoke
    let one = Frames.decode oneBytes |> CaseBuilders.accepted
    Expect.equal oneCode 2 "A genuine delivered service refusal retains its exit code"
    Expect.equal one.Delivery DeliveryState.Delivered "Positive revision reaches the transport"

    match one.Result with
    | FrameResult.Reply reply ->
        Expect.equal
            (Frames.outcome reply.Wire)
            (Some "REJECTED")
            "Transport reply is not substituted by local failure"
    | other -> failtestf "Expected genuine service response: %A" other

    Expect.equal exchanges 1 "Revision one dispatches exactly once"

    let arguments revision =
        [
            "reminder"
            "complete"
            "CC-XE9K-MAK4-MB6P-FXMR-33"
            "--reminder-id"
            reminderId
            "--expected-reminder-revision"
            revision
            "--dry-run"
        ]

    let targeted =
        function
        | Error [ UsageError.InvalidRange("--expected-reminder-revision", "0", 1L, 9007199254740991L) ] ->
            ()
        | other -> failtestf "Expected targeted reminder option refusal: %A" other

    Grammar.prepare (fun () -> operationId.ToString("D")) (arguments "0")
    |> targeted

    Grammar.draft (arguments "0") |> targeted

    Expect.isOk
        (Grammar.prepare
            (fun () -> operationId.ToString("D"))
            (arguments "1" |> List.filter ((<>) "--dry-run")))
        "The valid human command stays preparable"

    for arguments in
        [
            CliExamples.complete [ "case"; "open"; "--policy-number"; "CC-76H4-ATGD-N7QH-YDSN-92" ]
            @ [ "--dry-run" ]
            [
                "work"
                "update"
                "CC-55KW-SSJ4-8HMS-G1BH-73"
                "--expected-work-revision"
                "0"
                "--handling-summary"
                "Initial handling"
                "--dry-run"
            ]
        ] do
        let prepared =
            Grammar.prepare
                (fun () -> operationId.ToString("D"))
                (arguments |> List.filter ((<>) "--dry-run"))
            |> CaseBuilders.accepted

        Expect.isOk
            (Frames.admit prepared.Bytes)
            "Case creation and initial work retain legitimate zero revisions"

let private pageBounds () =
    let directory =
        match (ResponseExamples.defaultReply Api.peopleGrants) with
        | RepresentationReply.Data(Outcome.Succeeded page) -> page
        | _ -> failtest "Successful directory input"

    let timeline =
        {
            CaseTimelineEntry.OperationId = ResponseExamples.receipt.OperationId
            Position =
                EffectPosition.create ResponseExamples.receipt.Position.Sequence 0 |> Option.get
            OperationHash = ResponseExamples.receipt.Position.EntryHash
            Subject =
                Some
                    {
                        PartKind = ClaimGrind.Domain.Changes.PartKind.Case
                        PartId = CaseId.value ResponseExamples.snapshot.CaseId
                        Revision = Revision.first
                        Task = TaskId.ofLiteral "case.open"
                    }
            RecordedAt = DomainInputs.workBasis.ObservedAt
            RecordedBy = directory.Actor.Actor
            Changes = TimelineChanges.Withheld
        }

    let pages =
        [
            "people.list",
            Codec.encode
                Api.peopleList.Output
                (RepresentationReply.Data(
                    Outcome.Succeeded
                        {
                            ActorReviewPage.Basis = DomainInputs.workBasis
                            Items = [ directory.Actor ]
                            NextCursor = None
                        }
                ))
            "people.grants",
            Codec.encode
                Api.peopleGrants.Output
                (RepresentationReply.Data(
                    Outcome.Succeeded
                        { directory with
                            Items =
                                [
                                    {
                                        GrantReadModel.Controls = []
                                        Role = Role.CaseReader
                                        Scope = GrantScope.Installation
                                        GrantedAt = DomainInputs.workBasis.ObservedAt
                                        GrantedBy =
                                            AuthorityRef.Actor(ResponseExamples.caseRead.RecordedBy)
                                    }
                                ]
                        }
                ))
            "case.timeline",
            Codec.encode
                Api.caseTimeline.Output
                (RepresentationReply.Data(
                    Outcome.Succeeded
                        {
                            CaseTimelinePage.Disclosure = HistoryDisclosure.Full
                            AttachmentDisclosure = Sequence.zero
                            Basis = DomainInputs.workBasis
                            CaseId = ResponseExamples.snapshot.CaseId
                            Reference = ResponseExamples.snapshot.Reference
                            Items = [ timeline ]
                            NextCursor = None
                        }
                ))
        ]

    for endpoint, baseline in pages do
        let maximum = if endpoint = "case.timeline" then 10 else 50

        for count, expected in [ 0, true; maximum, true; maximum + 1, false ] do
            let root = JsonNode.Parse baseline |> nonNull
            let data = root["outcome"] |> nonNull |> fun outcome -> outcome["data"] |> nonNull
            let item = (data["items"] |> nonNull).AsArray()[0] |> nonNull
            let rows = JsonArray()

            for _ in 1..count do
                rows.Add(item.DeepClone())

            data["items"] <- rows

            Expect.equal
                (admits endpoint "response" (Encoding.UTF8.GetBytes(root.ToJsonString())))
                expected
                (sprintf
                    "%s admits %d items exactly according to its declared page bound"
                    endpoint
                    count)

[<Tests>]
let tests =
    testList
        "production client decoder conformance"
        [
            testCase "timeline, directory and grant pages enforce their declared bounds" pageBounds
            testCase "independent positive and negative raw bytes" independentByteCases
            testCase "shared byte profile and singleton media controls" independentProfileCases
            testCase
                "wire admission leaves authoritative identity policy unchanged"
                authoritativeIdentityAdmission
            testCase "UUID codec requires exact canonical input" exactUuid
            testCase
                "reminder revisions zero and one preserve local admission and no-exchange boundaries"
                reminderRevisionAdmission
        ]
