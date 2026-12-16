module ClaimGrind.AcceptanceTests.PublishedTests

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open ClaimGrind.Domain
open CliCalls
open ReceiptObservations

[<Tests>]
let initializerDiagnostic = PublishedFixture.initializerDiagnostic

let private verbArguments verb (bytes: byte array) =
    use source = JsonDocument.Parse(ReadOnlyMemory<byte> bytes)
    let input = source.RootElement.GetProperty "input"
    let binding = input.GetProperty "binding"

    let scalarFlag (value: JsonProperty) =
        let name =
            System.Text.RegularExpressions.Regex
                .Replace(
                    value.Name.Substring(value.Name.IndexOf(':') + 1),
                    "([a-z0-9])([A-Z])",
                    "$1-$2"
                )
                .ToLowerInvariant()

        [ "--" + name; value.Value.GetString() |> nonNull ]

    let flags (value: JsonProperty) =
        match value.Name with
        | "input:parties" ->
            value.Value.EnumerateArray()
            |> Seq.collect (fun row ->
                let data =
                    row.EnumerateObject()
                    |> Seq.map (fun member' ->
                        match member'.Name with
                        | "input:partyRole" ->
                            "role",
                            box ((member'.Value.GetString() |> nonNull).ToLowerInvariant())
                        | "input:partyName" -> "name", box member'.Value
                        | "input:partyDetails" -> "details", box member'.Value
                        | field -> failtestf "Unexpected party fixture member %s" field)
                    |> dict

                [ "--party"; JsonSerializer.Serialize data ])
        | _ -> scalarFlag value |> Seq.ofList

    let values (element: JsonElement) =
        element.EnumerateObject() |> Seq.collect flags |> Seq.toList

    let details = values (input.GetProperty "inputs")

    let revision =
        match verb, binding.TryGetProperty "expectedRevision" with
        | "open", _ -> []
        | _, (true, value) -> [ "--expected-revision"; value.GetRawText() ]
        | _, _ -> []

    [ "case"; verb ]
    @ (match binding.TryGetProperty "target" with
       | true, target ->
           match target.GetProperty("kind").GetString() with
           | "ID" -> [ "--case-id"; target.GetProperty("caseId").GetString() |> nonNull ]
           | "REFERENCE" -> [ target.GetProperty("caseReference").GetString() |> nonNull ]
           | _ -> failtest "The example uses an unknown case selector"
       | _ -> [])
    @ (match input.TryGetProperty "operationId" with
       | true, value -> [ "--operation-id"; value.GetString() |> nonNull ]
       | _ -> [])
    @ revision
    @ (if verb = "erase" then
           [
               "--erasure-review-token"
               binding.GetProperty("erasureReviewToken").GetString() |> nonNull
           ]
       else
           [])
    @ details

let private assertDryRun (fixture: PublishedFixture.Fixture) arguments expected =
    let result =
        ProcessRunner.dotnet
            8_000
            fixture.Cli
            (arguments @ [ "--dry-run" ])
            (Collections.Generic.Dictionary<string, string>())
            None

    Expect.equal result.ExitCode 0 "Published dry run requires no configuration or authentication"
    Expect.equal result.StandardError.Length 0 "No dry-run diagnostics"
    use actual = JsonDocument.Parse(ReadOnlyMemory<byte> result.StandardOutput)
    use authored = JsonDocument.Parse(ReadOnlyMemory<byte> expected)

    Expect.isTrue
        (JsonElement.DeepEquals(actual.RootElement, authored.RootElement))
        "Verb prepares the independently authored call frame"


let private retarget caseId (bytes: byte array) =
    let document = JsonNode.Parse bytes |> nonNull
    let input = document["input"] |> nonNull
    let target = (input["binding"] |> nonNull)["target"] |> nonNull
    target["caseId"] <- JsonValue.Create<string> caseId
    Encoding.UTF8.GetBytes(document.ToJsonString())

let private walkthrough (fixture: PublishedFixture.Fixture) =
    let files =
        [
            "01-open.json", "open"
            "02-decide.json", "decide"
            "03-record-payment.json", "record-payment"
            "04-close.json", "close"
            "05-reopen.json", "reopen"
            "06-revise-decision.json", "revise-decision"
        ]

    let mutable position = Unchecked.defaultof<JsonElement>
    let mutable identity = None

    for index, (file, act) in List.indexed files do
        let bytes = File.ReadAllBytes(Path.Combine(fixture.Root, "examples", file))
        let arguments = verbArguments act bytes
        assertDryRun fixture arguments bytes

        let arguments =
            match identity with
            | None -> arguments
            | Some(caseId, _) -> verbArguments act (retarget caseId bytes)

        let receipt = verb fixture fixture.Environment arguments 0 |> require "ACCEPTED"
        let subject = receipt.GetProperty "subject"

        if index = 0 then
            identity <-
                Some(
                    subject.GetProperty("caseId").GetString() |> nonNull,
                    subject.GetProperty("caseReference").GetString() |> nonNull
                )

        Expect.equal
            (receipt.GetProperty("subject").GetProperty("revision").GetInt64())
            (int64 (index + 1))
            "Example revision"

        sameRecordedReceipt fixture "walkthrough-replay" receipt (fun () ->
            verb
                fixture
                fixture.Environment
                (arguments
                 @ [ "--operation-id"; receipt.GetProperty("operationId").GetString() |> nonNull ])
                0
            |> require "ALREADY_ACCEPTED")
        |> ignore

        position <- receipt.GetProperty("position")

    let caseId, reference = identity |> Option.get

    let current =
        automation
            fixture
            "case.get"
            {|
                target =
                    {|
                        kind = "REFERENCE"
                        caseReference = reference
                    |}
            |}
            0
        |> require "SUCCEEDED"

    let view = current
    Expect.equal (view.GetProperty("revision").GetInt64()) 6L "Six acts"

    Expect.equal
        (view
            .GetProperty("state")
            .GetProperty("fields")
            .GetProperty("handling")
            .GetProperty("kind")
            .GetString())
        "OPEN"
        "Reopened"

    Expect.equal
        (view
            .GetProperty("state")
            .GetProperty("fields")
            .GetProperty("finance")
            .GetProperty("paymentCount")
            .GetInt64())
        1L
        "Decision editing retains the payment entry"

    Expect.equal
        (current.GetProperty("caseId").GetString())
        caseId
        "Issued reference resolves to the opening ID"

    position, caseId, reference

let private erasedHistory fixture reference =
    let rendered =
        invoke
            fixture
            fixture.Environment
            [ "case"; "timeline"; reference; "--format"; "text" ]
            Array.empty
            0

    let text = Encoding.UTF8.GetString rendered.StandardOutput

    for secret in
        [
            "Example Translation Services Ltd"
            "Example Responsible Insurer"
            "1,000.00 EUR"
        ] do
        Expect.isFalse
            (text.Contains secret)
            "Erased endpoint views do not restore historical values in human CLI output."

    let history =
        automation
            fixture
            "case.timeline"
            {|
                target =
                    {|
                        kind = "REFERENCE"
                        caseReference = reference
                    |}
                filter = "FACTS"
                limit = 50
            |}
            0
        |> require "SUCCEEDED"

    let entries = history.GetProperty("items")

    Expect.equal
        (entries.GetArrayLength())
        10
        "Nine case versions and the separate payment retain metadata"

    let subjects =
        entries.EnumerateArray()
        |> Seq.map (fun entry -> entry.GetProperty("subject"))
        |> Seq.toList

    Expect.equal
        (subjects
         |> List.map (fun subject -> subject.GetProperty("partKind").GetString())
         |> List.countBy (fun kind -> kind)
         |> Map.ofList)
        (Map.ofList [ "CASE", 9; "PAYMENT", 1 ])
        "Independent accepted part identities"

    Expect.equal
        (subjects
         |> List.filter (fun subject -> subject.GetProperty("partKind").GetString() = "CASE")
         |> List.map (fun subject -> subject.GetProperty("revision").GetInt64()))
        [ 9L .. (-1L) .. 1L ]
        "All erased case revisions remain in order"

    for entry in entries.EnumerateArray() do

        let changes = entry.GetProperty("changes")

        Expect.equal
            (changes.GetProperty("kind").GetString())
            "ERASED"
            "Business changes are erased"

        Expect.equal (changes.EnumerateObject() |> Seq.length) 1 "No prior payload survives"

let private erasedView (tombstone: JsonElement) =
    Expect.equal
        (tombstone.GetProperty("state").GetProperty("kind").GetString())
        "ERASED"
        "Erased state"

    let names = tombstone.EnumerateObject() |> Seq.map _.Name |> Seq.sort |> Seq.toList

    Expect.equal
        names
        [
            "advice"
            "attention"
            "caseId"
            "caseReference"
            "changedAt"
            "disposition"
            "familySequence"
            "headline"
            "latestPayments"
            "mine"
            "nextReminders"
            "notes"
            "parties"
            "partyActs"
            "paymentPayees"
            "recordedBy"
            "revision"
            "stages"
            "state"
            "work"
        ]
        "Erased views contain retained identity, empty work and current read advice"

    Expect.isGreaterThan
        (tombstone.GetProperty("familySequence").GetInt64())
        0L
        "Public family provenance survives private erasure"

    Expect.equal
        (tombstone.GetProperty("headline").GetString())
        "ERASED"
        "Headline cannot disclose erased payload"

    Expect.equal
        (tombstone.GetProperty("attention").GetArrayLength())
        0
        "Erased work has no attention flags"

    Expect.equal
        (tombstone.GetProperty("disposition").ValueKind)
        JsonValueKind.Null
        "No prior stewardship reason survives"

    Expect.equal
        (tombstone.GetProperty("nextReminders").GetArrayLength())
        0
        "No next-reminder text survives"

    Expect.equal
        (tombstone.GetProperty("latestPayments").GetArrayLength())
        0
        "No payment identity, amount or date survives case erasure"

    for field in [ "parties"; "partyActs"; "paymentPayees" ] do
        Expect.equal (tombstone.GetProperty(field).GetArrayLength()) 0 ("Erasure clears " + field)

    let notes = tombstone.GetProperty("notes")
    Expect.equal (notes.GetProperty("items").GetArrayLength()) 0 "No current note text survives"
    Expect.equal (notes.GetProperty("count").GetInt64()) 0L "No erased note remains current"
    Expect.isFalse (notes.GetProperty("canAdd").GetBoolean()) "Erased cases cannot accept notes"

    Expect.equal
        (tombstone.GetProperty("work").GetProperty("summary").ValueKind)
        JsonValueKind.Null
        "No handling summary survives"

    let stages = tombstone.GetProperty "stages"

    Expect.equal
        (stages.GetProperty("kind").GetString())
        "ERASED"
        "No historical stage data remains"

    Expect.equal
        (stages.EnumerateObject() |> Seq.length)
        1
        "Erased stage display carries no dated or financial payload"

    Expect.isFalse
        (tombstone.GetProperty("mine").GetBoolean())
        "Installation stewardship does not invent a case-scoped assignment"

    let work = tombstone.GetProperty "work"

    Expect.equal
        (work.GetProperty("responsible").ValueKind)
        JsonValueKind.Null
        "Erasure discloses no responsible account"

    Expect.equal
        (work.GetProperty("nextReminderDate").ValueKind)
        JsonValueKind.Null
        "Erasure discloses no pending reminder date"

    Expect.equal
        (work.GetProperty("nextReminderTiming").GetString())
        "INACTIVE"
        "An erased identity cannot remain actionable work"

    let advice = tombstone.GetProperty "advice"

    Expect.equal
        (advice.GetProperty("acts").GetArrayLength())
        0
        "Erased records offer no business or stewardship act"

    let history = advice.GetProperty("history").GetString()

    Expect.equal history "FULL" "Current full-history people remains visible for erased identities"


let private stewardship (fixture: PublishedFixture.Fixture) caseId reference =
    let source =
        Path.Combine(fixture.Root, "examples", "07-void.json")
        |> File.ReadAllBytes
        |> retarget caseId

    let arguments = verbArguments "void" source
    assertDryRun fixture arguments source

    let blocked =
        verb fixture (interactiveEnvironment fixture "synthetic-editor" "valid") arguments 2

    Expect.equal (outcomeKind blocked) "REJECTED" "Editor cannot steward"

    verb fixture (interactiveEnvironment fixture "synthetic-steward" "valid") arguments 0
    |> require "ACCEPTED"
    |> ignore

    for file, act in [ "08-reinstate.json", "reinstate"; "09-erase.json", "erase" ] do
        let original =
            File.ReadAllBytes(Path.Combine(fixture.Root, "examples", file))
            |> retarget caseId

        let bytes =
            if act = "erase" then
                let observed =
                    human
                        fixture
                        "synthetic-steward"
                        "case.get"
                        {|
                            target =
                                {|
                                    kind = "REFERENCE"
                                    caseReference = reference
                                |}
                        |}
                        0
                    |> require "SUCCEEDED"

                let document = JsonNode.Parse(ReadOnlySpan<byte> original) |> nonNull
                let input = document["input"] |> nonNull
                let binding = input["binding"] |> nonNull

                binding["erasureReviewToken"] <-
                    JsonValue.Create(observed.GetProperty("erasureReviewToken").GetString())

                Encoding.UTF8.GetBytes(document.ToJsonString())
            else
                original

        let arguments = verbArguments act bytes
        assertDryRun fixture arguments bytes

        let confirmed =
            if act = "erase" then
                arguments @ [ "--confirm"; reference ]
            else
                arguments

        verb fixture (interactiveEnvironment fixture "synthetic-steward" "valid") confirmed 0
        |> require "ACCEPTED"
        |> ignore

    let erased =
        automation
            fixture
            "case.get"
            {|
                target =
                    {|
                        kind = "REFERENCE"
                        caseReference = reference
                    |}
            |}
            0
        |> require "SUCCEEDED"

    erasedView erased
    erasedHistory fixture reference

let private verify (fixture: PublishedFixture.Fixture) (position: JsonElement) =
    let head = fixture.Administration [ "head" ]
    Expect.equal head.ExitCode 0 "The published owner captures an independently retained checkpoint"
    use checkpoint = JsonDocument.Parse head.StandardOutput

    Expect.equal
        (checkpoint.RootElement.GetProperty("operationSequence").GetInt64())
        (position.GetProperty("sequence").GetInt64())
        "The checkpoint identifies the complete accepted operation"

    Expect.equal
        (checkpoint.RootElement.GetProperty("operationHash").GetString())
        (position.GetProperty("entryHash").GetString())
        "The receipt and checkpoint bind the same operation root"

    let path =
        FixtureFiles.write fixture.Directory "walkthrough.checkpoint.json" head.StandardOutput

    let result = fixture.Administration [ "verify"; "--checkpoint"; path ]
    Expect.equal result.ExitCode 0 "Published verification accepts the trusted operation prefix"

    let altered = System.Text.Json.Nodes.JsonNode.Parse head.StandardOutput |> nonNull
    altered["operationSequence"] <- System.Text.Json.Nodes.JsonValue.Create 999999L

    let wrong =
        FixtureFiles.text
            fixture.Directory
            "missing-history.checkpoint.json"
            (altered.ToJsonString())

    let rejected = fixture.Administration [ "verify"; "--checkpoint"; wrong ]

    Expect.equal
        rejected.ExitCode
        5
        "A structurally valid checkpoint ahead of accepted history diverges"

let private requireWrongStateDelivery
    (environment: System.Collections.Generic.IReadOnlyDictionary<string, string>)
    =
    let progress = environment["CLAIMGRIND_CLI_TEST_PROGRESS_FILE"]
    let timer = System.Diagnostics.Stopwatch.StartNew()
    let mutable stage = CliInvocationEvidence.readStage progress

    while stage <> "wrong-state-delivered" && timer.Elapsed < TimeSpan.FromSeconds 5. do
        System.Threading.Thread.Sleep 10
        stage <- CliInvocationEvidence.readStage progress

    Expect.equal
        stage
        "wrong-state-delivered"
        ("The provider-issued code must reach the wrong-state control; browserReturn="
         + CliInvocationEvidence.browserReturn (Some progress))

let private inputBoundaries fixture =
    let malformed =
        Encoding.UTF8.GetBytes "{\"endpoint\":\"case.list\",\"input\":{\"limit\":1},\"extra\":true}"

    let reply = run fixture fixture.Environment malformed 64

    Expect.equal
        (reply.GetProperty("result").GetProperty("localFailure").GetProperty("code").GetString())
        "INVALID_FRAME"
        "Strict frame rejects extra property"

    let reader = human fixture "synthetic-reader" "case.list" {| limit = 50 |} 0
    require "SUCCEEDED" reader |> ignore

    let authored =
        File.ReadAllBytes(Path.Combine(fixture.Root, "examples", "01-open.json"))

    let before = fixture.Administration [ "head" ]
    Expect.equal before.ExitCode 0 "Accepted state before unauthorized input"

    let refused =
        run fixture (interactiveEnvironment fixture "synthetic-reader" "valid") authored 2

    Expect.equal (outcomeKind refused) "REJECTED" "Reader cannot execute"
    let after = fixture.Administration [ "head" ]
    Expect.equal after.ExitCode 0 "Accepted state after unauthorized input"
    Expect.equal before.StandardOutput after.StandardOutput "Unauthorized input appends nothing"

    Expect.equal
        (fixture.Administration [ "verify" ]).ExitCode
        0
        "Unauthorized input changes no projection"

    let environment = interactiveEnvironment fixture "synthetic-owner" "wrong-state"

    let wrongState = run fixture environment (frame "case.list" {| limit = 1 |}) 3

    requireWrongStateDelivery environment

    let cause = preparationCause "AUTHENTICATION" "LOCAL_FAILURE" wrongState

    Expect.equal
        (cause.GetProperty("localFailure").GetProperty("code").GetString())
        "AUTHENTICATION_FAILED"
        "Forged PKCE state refuses"

let private supplementary fixture =
    let reference = "Unicode-" + Guid.NewGuid().ToString("N").Substring(0, 16)
    let name = String.replicate 80 "🙂"

    let values =
        ClaimGrind.TestSupport.DomainInputs.registrationWith
            [
                BusinessField.IncidentCountry, "LT"
                BusinessField.PolicyNumber, name
                BusinessField.InsurerClaimReference, name
                BusinessField.ClaimedAmount, "1.00"
            ]
            ClaimGrind.TestSupport.DomainInputs.registration

    let operation = id ()

    let input =
        caseSubmission
            operation
            reference
            0L
            "case.open"
            (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values values))

    automation fixture "operation.preview" input 0 |> require "REVIEWED" |> ignore
    let receipt = automation fixture "operation.execute" input 0 |> require "ACCEPTED"

    sameRecordedReceipt fixture "supplementary-observation" receipt (fun () ->
        lookupReceipt fixture operation)
    |> ignore

    let replay =
        sameRecordedReceipt fixture "supplementary-replay" receipt (fun () ->
            automation fixture "operation.execute" input 0 |> require "ALREADY_ACCEPTED")

    let actualName =
        replay
            .GetProperty("subject")
            .GetProperty("snapshot")
            .GetProperty("state")
            .GetProperty("fields")
            .GetProperty("registration")
            .GetProperty("policyNumber")
            .GetString()

    Expect.isTrue (actualName = name) "Scalar boundary exact without public business-text output"

let private qualify () =
    task {
        use fixture = new PublishedFixture.Fixture()
        do! fixture.Start()
        PublishedAssets.qualify fixture
        CliDiscovery.qualify fixture
        setup fixture
        let operation = id ()
        let command = [ "case"; "open"; "--operation-id"; operation ]

        let review =
            verb fixture fixture.Environment (command @ [ "--preview" ]) 0
            |> require "REVIEWED"

        let target = review.GetProperty("review").GetProperty("target")

        Expect.equal
            (target.GetProperty("kind").GetString())
            "OPENING"
            "Preview has a pending target"

        Expect.isFalse
            (fst (target.TryGetProperty "caseId"))
            "Opening preview has no routable Case ID"

        let accepted = verb fixture fixture.Environment command 0 |> require "ACCEPTED"
        let subject = accepted.GetProperty "subject"

        Expect.equal
            (subject.GetProperty("caseId").GetString())
            operation
            "Acceptance uses the operation's Case ID"

        Expect.isTrue
            (System.Text.RegularExpressions.Regex.IsMatch(
                subject.GetProperty("caseReference").GetString() |> nonNull,
                "^CC-[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}-[0-9]{2}$"
            ))
            "Published CLI returns the generated case reference"

        sameRecordedReceipt fixture "automatic-opening" accepted (fun () ->
            verb fixture fixture.Environment command 0 |> require "ALREADY_ACCEPTED")
        |> ignore

        CliCaseWork.qualify fixture
        CliRecovery.qualify fixture
        CliDelivery.qualify fixture
        inputBoundaries fixture
        RejectedDrafts.qualify fixture
        let position, caseId, reference = walkthrough fixture
        verify fixture position
        supplementary fixture
        stewardship fixture caseId reference
        DifferentClient.qualify fixture
        fixture.Complete()
    }

[<Tests>]
let tests =
    testCaseAsync
        "published walkthrough, exact replay, roles, stewardship, Unicode and checkpoint"
        (async { do! qualify () |> Async.AwaitTask })


let private qualifySystemOnly () =
    task {
        use fixture = new PublishedFixture.Fixture()

        do! fixture.Start()
        setup fixture

        let requester =
            verb fixture fixture.Environment [ "context" ] 0
            |> require "SUCCEEDED"
            |> fun value -> value.GetProperty "requester"

        Expect.equal
            (requester.GetProperty("kind").GetString())
            "ACTIVE"
            "The service account is authorized"

        let operation = id ()
        let command = [ "case"; "open"; "--operation-id"; operation ]

        invoke
            fixture
            fixture.Environment
            (command @ [ "--case-reference"; "SERVICE-OVERRIDE" ])
            Array.empty
            64
        |> ignore

        let accepted = verb fixture fixture.Environment command 0 |> require "ACCEPTED"
        let subject = accepted.GetProperty "subject"

        Expect.equal
            (subject.GetProperty("caseId").GetString())
            operation
            "The refusal leaves the operation available"

        Expect.stringStarts
            (subject.GetProperty("caseReference").GetString() |> nonNull)
            "CC-"
            "Omission accepts an automatic reference"

        verb fixture fixture.Environment [ "case"; "get"; "--case-id"; operation ] 0
        |> require "SUCCEEDED"
        |> ignore

        grant
            fixture
            {|
                kind = "HUMAN"
                issuer = fixture.Issuer
                subject = ClaimGrind.TestSupport.IdentityRealm.ownerSubject
            |}
            "AUDITOR"

        let observations =
            human
                fixture
                "synthetic-owner"
                "disclosure.trail"
                {|
                    kind = "CASE_READ"
                    caseId = operation
                    limit = 10
                |}
                0
            |> require "SUCCEEDED"
            |> fun page -> page.GetProperty("items").EnumerateArray() |> Seq.toList

        let evidence = observations |> List.exactlyOne |> fun row -> row.GetProperty "event"

        Expect.equal
            (evidence.GetProperty("caseId").GetString())
            operation
            "CLI detail records only the selected Case ID"

        Expect.equal
            (evidence.GetProperty("actorId").GetString())
            (requester.GetProperty("actorId").GetString())
            "CLI detail records the current requester"

        Expect.equal
            (evidence.GetProperty("outcome").GetString())
            "SUCCEEDED"
            "The recorded observation is allowed"

        fixture.Complete()
    }

[<Tests>]
let systemReferencePolicy =
    testCaseAsync
        "published CLI assigns a reference and refuses authored permanent references"
        (async { do! qualifySystemOnly () |> Async.AwaitTask })

[<Tests>]
let receiptContentGuards = ReceiptObservations.contentGuards

[<Tests>]
let nativeOutput = CliNativeOutput.publishedOutput

[<Tests>]
let nativeTableLayout = CliNativeOutput.publishedTableLayout

[<Tests>]
let publishedServerCsv =
    testCaseAsync
        "published CLI uses complete and paged server CSV"
        (async {
            do!
                task {
                    use fixture = new PublishedFixture.Fixture()
                    do! fixture.Start()
                    setup fixture
                    CliNativeOutput.summaryCsv fixture
                    fixture.Complete()
                }
                |> Async.AwaitTask
        })

[<Tests>]
let nativeRelatedDirections = CliNativeOutput.publishedRelatedDirections

[<Tests>]
let lifecycleEmptyView = CliCaseWork.lifecycleEmptyView

[<Tests>]
let partyConflict = CliCaseWork.partyConflict
