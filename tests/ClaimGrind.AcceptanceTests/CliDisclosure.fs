module internal ClaimGrind.AcceptanceTests.CliDisclosure

open ClaimGrind.Domain

open ClaimGrind.Json

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open CliCalls

let private original (fixture: PublishedFixture.Fixture) =
    let source =
        JsonNode.Parse(File.ReadAllBytes(Path.Combine(fixture.Root, "examples/01-open.json")))
        |> nonNull

    let input = source["input"] |> nonNull
    input["operationId"] <- JsonValue.Create(id ())

    (input["inputs"] |> nonNull)["field:incidentDescription"] <-
        JsonValue.Create "Earlier history\nOriginal exact paragraph"

    Encoding.UTF8.GetBytes(source.ToJsonString()), input

let private amend (input: JsonNode) (reference: string) =
    let pending = input.DeepClone()
    pending["operationId"] <- JsonValue.Create(id ())
    (pending["binding"] |> nonNull)["expectedRevision"] <- JsonValue.Create 1L
    let target = JsonObject()
    target["kind"] <- JsonValue.Create "REFERENCE"

    target["caseReference"] <- JsonValue.Create reference

    (pending["binding"] |> nonNull)["target"] <- target
    pending["task"] <- JsonValue.Create "case.amendRegistration"

    pending["inputs"] <-
        JsonSerializer.SerializeToNode(
            dict [ "field:claimedAmount", "2.00"; "field:claimedCurrency", "EUR" ]
        )

    pending

let private staleReview (fixture: PublishedFixture.Fixture) input reference =
    let pending = amend input reference
    let bytes = frame "operation.preview" pending
    FixtureFiles.write fixture.Directory "stale-review.frame.json" bytes |> ignore

    Expect.isOk
        (ClaimGrind.Cli.Frames.admit bytes)
        "Targeted preview frame is independently admitted before dispatch"

    run fixture fixture.Environment bytes 0 |> require "REVIEWED" |> ignore

    let update =
        RegistrationUpdateInput.create
            [
                BusinessField.ClaimedAmount, Some "9876.54"
                BusinessField.ClaimedCurrency, Some "EUR"
                BusinessField.IncidentDate, Some "2026-09-07"
                BusinessField.ReceivedDate, Some "2026-09-08"
                BusinessField.IncidentDescription, Some "Distinctive history\nSecond exact line"
            ]
        |> Result.defaultWith (fun error -> failtestf "%A" error)

    let close =
        caseSubmission
            (id ())
            reference
            1L
            "case.amendRegistration"
            (RegistrationUpdateInput.values update
             |> List.map (fun (field, value) ->
                 ClaimGrind.TestSupport.Submissions.field field,
                 value
                 |> Option.map ClaimGrind.Application.Contracts.SubmissionValue.Text
                 |> Option.defaultValue ClaimGrind.Application.Contracts.SubmissionValue.Clear)
             |> Map.ofList)

    automation fixture "operation.execute" close 0 |> require "ACCEPTED" |> ignore
    let refused = automation fixture "operation.execute" pending 2 |> require "REJECTED"

    Expect.equal
        (refused.GetProperty("code").GetString())
        "REVISION_CONFLICT"
        "Preview cannot authorize a stale write"

    Expect.equal
        (refused.GetProperty("actualRevision").GetInt64())
        2L
        "Current revision is authoritative"

let private withheldReceipt (receipt: JsonElement) =
    let snapshot = receipt.GetProperty("subject").GetProperty("snapshot")

    Expect.equal
        (snapshot.GetProperty("kind").GetString())
        "WITHHELD"
        "Superseded business snapshot requires current full-history permission"

    Expect.equal
        (snapshot.EnumerateObject() |> Seq.map _.Name |> Seq.toList)
        [ "kind" ]
        "Withheld contains only its discriminator and no business payload"

let private withheld expected reply =
    require expected reply |> withheldReceipt

let private summaryHistory fixture reference =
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

    Expect.equal
        (history.GetProperty("items").GetArrayLength())
        2
        "Stale execution and replays add no accepted entries"

    for entry in history.GetProperty("items").EnumerateArray() do
        let changes = entry.GetProperty("changes")

        Expect.equal
            (changes.GetProperty("kind").GetString())
            "WITHHELD"
            "Metadata access withholds historical values"

        Expect.equal (changes.EnumerateObject() |> Seq.length) 1 "No historical facts leak"

let private directoryDetails fixture reference =
    let environment = interactiveEnvironment fixture "synthetic-owner" "valid"
    let subject = "detail-person-" + id ()
    let target = principal fixture "HUMAN" subject

    let apply input =
        run fixture environment (frame "operation.execute" input) 0
        |> require "ACCEPTED"
        |> ignore

    apply
        {|
            operationId = id ()
            task = "people.register"
            binding =
                {|
                    kind = "PEOPLE"
                    expectedRevision = 0L
                |}
            inputs =
                dict
                    [
                        "input:principal.kind", "HUMAN"
                        "input:principal.issuer", fixture.Issuer
                        "input:principal.subject", subject
                        "input:profile.displayName", subject
                        "input:profile.contact", "historical-only@example.test"
                    ]
        |}

    let actorId = selectedActorId fixture target

    apply
        {|
            operationId = id ()
            task = "people.setProfile"
            binding =
                {|
                    kind = "PEOPLE"
                    actorId = actorId
                    expectedRevision = reviewedActorRevision fixture actorId
                |}
            inputs =
                dict
                    [
                        "input:profile.displayName", subject
                        "input:profile.contact", "current-only@example.test"
                    ]
        |}

    let accounts =
        verb fixture environment [ "people"; "list"; "--text"; subject ] 0
        |> require "SUCCEEDED"

    let observedActorId =
        accounts.GetProperty("items").EnumerateArray()
        |> Seq.exactlyOne
        |> fun item -> item.GetProperty("actor").GetProperty("actorId").GetString() |> nonNull

    Expect.equal observedActorId actorId "Directory selection identifies the registered account"

    let noGrants =
        invoke fixture environment [ "people"; "grants"; actorId; "--format"; "text" ] Array.empty 0
        |> fun result -> Encoding.UTF8.GetString result.StandardOutput

    Expect.stringContains
        noGrants
        "current-only@example.test"
        "An empty real grant page retains its authorized account details."

    apply
        {|
            operationId = id ()
            task = "people.grant"
            binding =
                {|
                    kind = "PEOPLE"
                    actorId = actorId
                    expectedRevision = reviewedActorRevision fixture actorId
                |}
            inputs = installationGrantInputs "CASE_READER"
        |}

    apply
        {|
            operationId = id ()
            task = "people.grant"
            binding =
                {|
                    kind = "PEOPLE"
                    actorId = actorId
                    expectedRevision = reviewedActorRevision fixture actorId
                |}
            inputs = caseGrantInputs "CASE_HANDLER" reference
        |}

    let directory =
        invoke fixture environment [ "people"; "grants"; actorId; "--format"; "text" ] Array.empty 0
        |> fun result -> Encoding.UTF8.GetString result.StandardOutput

    Expect.stringContains directory "Case reader" "The installed role is readable"
    Expect.stringContains directory "All cases" "Installation-wide scope remains distinguishable"
    Expect.stringContains directory "Case handler" "The scoped role is readable"
    Expect.stringContains directory "One case" "Case scope remains distinguishable"

    let grantData =
        verb fixture environment [ "people"; "grants"; actorId ] 0
        |> require "SUCCEEDED"

    let scoped =
        grantData.GetProperty("items").EnumerateArray()
        |> Seq.find (fun grant ->
            grant.GetProperty("scope").GetProperty("kind").GetString() = "CASE")

    Expect.equal
        (scoped.GetProperty("scope").GetProperty("caseReference").GetString())
        reference
        "The canonical grant keeps its original case reference"

    let history =
        invoke
            fixture
            environment
            [ "people"; "history"; "--limit"; "50"; "--format"; "text"; "--details" ]
            Array.empty
            0
        |> fun result -> Encoding.UTF8.GetString result.StandardOutput

    Expect.stringContains
        history
        "historical-only@example.test"
        "Historical contact survives a later profile change."

    Expect.stringContains history subject "Historical registered principal subject remains visible."

let private qualify fixture =
    let source, input = original fixture
    let accepted = run fixture fixture.Environment source 0 |> require "ACCEPTED"

    let reference =
        accepted.GetProperty("subject").GetProperty("caseReference").GetString()
        |> nonNull

    staleReview fixture input reference

    let textTimeline () =
        invoke
            fixture
            fixture.Environment
            [ "case"; "timeline"; reference; "--format"; "text"; "--details" ]
            Array.empty
            0
        |> fun result -> Encoding.UTF8.GetString result.StandardOutput

    let full = textTimeline ()

    for expected in
        [
            "1,000.00 EUR"
            "9,876.54 EUR"
            "1 Aug 2026"
            "Distinctive history\nSecond exact line"
            "Earlier history\nOriginal exact paragraph"
        ] do
        Expect.stringContains
            full
            expected
            "Real endpoint-to-CLI full history preserves exact earlier and later facts."

    Expect.isTrue
        (System.Text.RegularExpressions.Regex.IsMatch(full, "7 Sept? 2026"))
        "The exact new date survives both supported ICU English month abbreviations."

    let target = principal fixture "SERVICE" "service"
    setGrant fixture target "CASE_REGISTRAR" true
    setGrant fixture target "CASE_HANDLER" false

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

    Expect.equal
        (current.GetProperty("revision").GetInt64())
        2L
        "Current snapshot remains disclosed"

    let history = current.GetProperty("advice").GetProperty("history").GetString()
    Expect.equal history "SUMMARY" "Revoked full history disappears from scoped advice"

    run fixture fixture.Environment source 0 |> withheld "ALREADY_ACCEPTED"
    automation fixture "operation.preview" input 0 |> withheld "ALREADY_ACCEPTED"
    let operationId = accepted.GetProperty("operationId").GetString() |> nonNull

    lookupReceipt fixture operationId |> withheldReceipt

    directoryDetails fixture reference
    summaryHistory fixture reference
    let summary = textTimeline ()

    for secret in
        [
            "9,876.54"
            "Distinctive history"
            "Second exact line"
            "Earlier history"
            "Original exact paragraph"
        ] do
        Expect.isFalse
            (summary.Contains secret)
            "SUMMARY history does not leak exact differences through presentation."

    Expect.isFalse
        (System.Text.RegularExpressions.Regex.IsMatch(summary, "7 Sept? 2026"))
        "SUMMARY presentation cannot leak the dated historical value on either platform."


let published () =
    task {
        use fixture = new PublishedFixture.Fixture()
        do! fixture.Start()
        setup fixture
        qualify fixture
        fixture.Complete()
    }
