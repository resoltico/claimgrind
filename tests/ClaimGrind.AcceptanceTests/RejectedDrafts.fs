module internal ClaimGrind.AcceptanceTests.RejectedDrafts

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Json

open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open CliCalls

let private input (fixture: PublishedFixture.Fixture) (field: string) value =
    let authored =
        JsonNode.Parse(File.ReadAllBytes(Path.Combine(fixture.Root, "examples/01-open.json")))
        |> nonNull

    let input = authored["input"] |> nonNull
    input["operationId"] <- JsonValue.Create(id ())

    (input["inputs"] |> nonNull)["field:policyNumber"] <-
        JsonValue.Create("INVALID-" + (id ()).Substring(24))

    let values = input["inputs"] |> nonNull
    values["field:" + field] <- JsonValue.Create<string> value
    input

// Independent wire expectations: do not derive the oracle from the diagnostic codec.
let private issueParameters =
    function
    | _, "DECIMAL_FORMAT" -> [ "maximumIntegerDigits", 18; "maximumFractionalDigits", 3 ]
    | "policyNumber", "TOO_LONG" -> [ "maximumCharacters", 80 ]
    | _ -> []

let private properties (value: JsonElement) =
    value.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq

let private assertIssues expected (refusal: JsonElement) =
    Expect.equal (refusal.GetProperty("code").GetString()) "INVALID_INPUT" "Input refusal envelope"

    Expect.equal
        (refusal.GetProperty("action").GetString())
        "CORRECT_INPUT"
        "Every issue is repairable input"

    Expect.equal
        (properties refusal)
        (Set.ofList [ "code"; "action"; "issues" ])
        "No scalar target or unexpected envelope fields"

    let actual = refusal.GetProperty("issues").EnumerateArray() |> Seq.toList

    Expect.hasLength
        actual
        (List.length expected)
        "Every independent issue is reported exactly once"

    for issue, ((field: string), code) in List.zip actual expected do
        Expect.equal
            (issue.GetProperty("input").GetString())
            ((if field.StartsWith("principal.", System.StringComparison.Ordinal) then
                  "input:"
              else
                  "field:")
             + field)
            "Field guidance and issue order are retained"

        Expect.equal
            (issue.GetProperty("code").GetString())
            code
            "Domain owns the specific input cause"

        Expect.equal
            (issue.GetProperty("row").ValueKind)
            JsonValueKind.Null
            "A scalar issue has no collection ordinal"

        let parameters = issueParameters (field, code)
        let names = Set.ofList ([ "input"; "row"; "code" ] @ (parameters |> List.map fst))
        Expect.equal (properties issue) names "Only declared parameters accompany each issue"

        for name, value in parameters do
            Expect.equal
                (issue.GetProperty(name).GetInt32())
                value
                "Independent published input bound"

let private businessRefusals fixture =
    for field, value, diagnostic in
        [
            "incidentDate", "2026-02-30", "CALENDAR_DATE_REQUIRED"
            "claimedAmount", "١٢٫٥٠", "DECIMAL_FORMAT"
            "claimedAmount", "00.10", "DECIMAL_FORMAT"
            "claimedAmount", "1.0001", "DECIMAL_FORMAT"
            "claimedCurrency", "ĀBC", "CURRENCY_FORMAT"
            "policyNumber", "", "TEXT_REQUIRED"
        ] do
        let input = input fixture field value

        for endpoint in [ "operation.preview"; "operation.execute" ] do
            let reply = automation fixture endpoint input 2

            Expect.equal
                (reply.GetProperty("delivery").GetString())
                "DELIVERED"
                "Malformed business input reaches the typed refusal"

            let rejection = require "REJECTED" reply

            assertIssues [ field, diagnostic ] rejection

    for value, diagnostic in [ " ", "TEXT_REQUIRED"; String.replicate 81 "x", "TOO_LONG" ] do
        let input = input fixture "policyNumber" value

        for endpoint in [ "operation.preview"; "operation.execute" ] do
            let reply = automation fixture endpoint input 2

            Expect.equal
                (reply.GetProperty("delivery").GetString())
                "DELIVERED"
                "Domain owns current admission"

            let rejection = require "REJECTED" reply

            assertIssues [ "policyNumber", diagnostic ] rejection


let private principalRefusals fixture =
    for issuer, subject, expected in
        [
            "", "", [ "principal.issuer", "TEXT_REQUIRED"; "principal.subject", "TEXT_REQUIRED" ]
            "https://issuer.example/", "", [ "principal.subject", "TEXT_REQUIRED" ]
            "secret-canary", "synthetic", [ "principal.issuer", "PRINCIPAL_FORMAT" ]
        ] do
        let reply =
            human
                fixture
                "synthetic-owner"
                "operation.execute"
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
                                "input:principal.kind", box "HUMAN"
                                "input:principal.issuer", box issuer
                                "input:principal.subject", box subject
                                "input:profile.displayName", box "Refusal fixture"
                            ]
                |}
                2

        Expect.equal
            (reply.GetProperty("delivery").GetString())
            "DELIVERED"
            "The unchanged invalid principal reaches Core through a structurally complete raw call"

        let refusal = require "REJECTED" reply
        assertIssues expected refusal
        Expect.isFalse (reply.GetRawText().Contains "secret-canary") "No authored principal echo"


let qualify (fixture: PublishedFixture.Fixture) =
    let before = fixture.Administration [ "head" ]
    Expect.equal before.ExitCode 0 "Read accepted head before refusals"

    businessRefusals fixture
    principalRefusals fixture
    let after = fixture.Administration [ "head" ]
    Expect.equal after.ExitCode 0 "Read accepted head after refusals"
    Expect.equal after.StandardOutput before.StandardOutput "Refusals append nothing"

    let verified = fixture.Administration [ "verify" ]

    Expect.equal
        verified.ExitCode
        0
        "Refused attempts leave projections consistent with the unchanged ledger"
