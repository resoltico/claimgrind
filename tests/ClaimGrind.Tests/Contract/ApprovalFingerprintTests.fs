module ClaimGrind.Tests.ApprovalFingerprintTests

open System
open System.IO
open System.Text
open System.Text.Json
open Expecto
open ClaimGrind.Json
open ClaimGrind.TestSupport
open ClaimGrind.Wire
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

let private installation = Guid "5f0c2a52-1f0b-4a55-9d0a-6a1f3f8a0001"
let private operation = Guid "019aa6a0-0000-7000-8000-000000000001"
let private person = Guid "019aa6a0-0000-7000-8000-0000000000a1"
let private case = Guid "019aa6a0-0000-7000-8000-0000000000c1"

let private human issuer subject =
    match PrincipalKey.human issuer subject with
    | Ok key -> key
    | Error refusal -> failtestf "%A" refusal

let private owner = human "https://identity.test/realms/claimgrind" "owner-1"

let private target input = TaskInputId.Target input
let private text = SubmissionValue.Text

let private caseId value =
    CaseId.create value |> Option.get |> CaseSelector.Id

let private envelope task binding inputs =
    {
        SubmissionEnvelope.OperationId = operation
        Task = TaskId.ofLiteral task
        Binding = binding
        Inputs = Map.ofList inputs
    }

let private grant role scope =
    envelope
        "people.grant"
        (OperationBinding.People(Some person, 3L))
        [
            target InputTarget.Role, text role
            TaskInputId.Scope, SubmissionValue.GrantScope scope
        ]

let private profile inputs =
    envelope "people.setProfile" (OperationBinding.People(Some person, 3L)) inputs

let private row role scope =
    Map.ofList
        [
            target InputTarget.Role, text role
            TaskInputId.Scope, SubmissionValue.GrantScope scope
        ]

let private admit subject rows =
    envelope
        "people.admit"
        (OperationBinding.People(None, 0L))
        [
            target InputTarget.PrincipalKind, text "HUMAN"
            target InputTarget.PrincipalIssuer, text "https://identity.test/realms/claimgrind"
            target InputTarget.PrincipalSubject, text subject
            target InputTarget.ProfileDisplayName, text "Anna Bērziņa"
            target InputTarget.Grants, SubmissionValue.Rows rows
        ]

let private erase review =
    envelope "case.erase" (OperationBinding.Case(caseId case, 7L, Some review)) []

let private fingerprint installation person envelope =
    match OperationSubmission.admit envelope with
    | Error() -> failtestf "The submission has another shape: %A" envelope
    | Ok submission ->
        match ApprovalFingerprint.ofSubmission installation person submission with
        | Some value -> ApprovalFingerprint.text value
        | None -> failtestf "The submission was refused: %A" submission.Operation

let private ofOwner = fingerprint installation owner

/// Computed by a separate implementation of the documented form, not by this one.
let private examples =
    [
        "grant",
        grant "AUDITOR" AuthoredGrantScope.Installation,
        "1GqY5m0idxtz9Phn0Wu_gfyas85RyFKBx2nDSXHDAO0"
        "profile",
        profile
            [
                target InputTarget.ProfileDisplayName, text "Anna"
                target InputTarget.ProfileContact, SubmissionValue.Clear
            ],
        "9QLUh1rmt8a2xju8Fv4z0uEAlVRL-EeOdlocnoWHa-Q"
        "admit",
        admit
            "anna"
            [
                row "AUDITOR" AuthoredGrantScope.Installation
                row "CASE_READER" (AuthoredGrantScope.Case(caseId case))
            ],
        "mZK3IqDkXnGkUSdiL3xKPXySHXc6wiO-OAvwuR5_edA"
        "erase", erase "review-token", "nGbWCssTNlPYEHEE9_BJErl1OsfDYgPfC-K8vZ_8kHc"
    ]

let private approval = Guid "8c1d5f6e-2b7a-4c39-9e41-7d0a5b6c8f12"

let private everything: DisclosureTrailRequest =
    {
        ActorId = None
        CaseId = None
        CaseReference = None
        Kind = None
        From = None
        Until = None
        FromDate = None
        ThroughDate = None
        AfterCursor = None
        Limit = 50
    }

let private instant hour =
    DateTimeOffset(2026, 11, hour, 6, 0, 0, TimeSpan.Zero) |> Some

let private narrowed =
    { everything with
        ActorId = ActorId.create person
        CaseId = CaseId.create case
        Kind = Some DisclosureKind.CaseRead
        From = instant 4
        Until = instant 5
    }

let private dated =
    { everything with
        CaseReference = Some(DomainInputs.reference "CC-XE9K-MAK4-MB6P-FXMR-33")
        FromDate = Some(CalendarDate.ofDate (DateOnly(2026, 11, 4)))
        ThroughDate = Some(CalendarDate.ofDate (DateOnly(2026, 11, 5)))
    }

let private readingTrail approval request =
    ApprovalFingerprint.ofTrail installation owner approval request
    |> ApprovalFingerprint.text

/// Computed by a separate implementation of the documented form, like those above.
let private trailExamples =
    [
        everything, "K2P9IF7sCfghThsvGsiSTs-NOuHkwoW-aMPQvsUkHBU"
        narrowed, "E_NmXNqf_4Hq5HtdpF5jlLTZ0RbsPpt4qlsBqsRQzxc"
        dated, "hNE8lqiy3miVv4rGa1eUb07RzHln6yt__6dDP-WPMoc"
    ]

/// The examples as the integration guide prints them after `marker`.
let private documentedBy marker (codec: Codec<'request>) =
    use document =
        let guide =
            File.ReadAllText(Path.Combine(RepositoryRoot.find (), "docs", "integrating.md"))

        let start = guide.IndexOf($"<!-- {marker} -->", StringComparison.Ordinal)

        let opening =
            guide.IndexOf("```json", start, StringComparison.Ordinal) + "```json".Length

        guide[opening .. guide.IndexOf("```", opening, StringComparison.Ordinal) - 1]
        |> JsonDocument.Parse

    [
        for example in document.RootElement.EnumerateArray() do
            let submission =
                example.GetProperty("input").GetRawText()
                |> Encoding.UTF8.GetBytes
                |> Codec.decode Limits.MaximumRequestBytes codec
                |> Result.defaultWith (fun problem -> failtestf "%A" problem)

            submission, example.GetProperty("fingerprint").GetString()
    ]

let private documented () =
    documentedBy "approval-fingerprint-examples" Api.operationExecute.Input

[<Tests>]
let tests =
    testList
        "approval fingerprints"
        [
            testCase "the published form has fixed examples" (fun () ->
                for name, submission, expected in examples do
                    Expect.equal (ofOwner submission) expected name)
            testCase "the guide for other clients prints exactly these examples" (fun () ->
                let expected =
                    [
                        for _, envelope, fingerprint in examples do
                            match OperationSubmission.admit envelope with
                            | Ok submission -> submission, fingerprint
                            | Error() -> failtest "An example has another shape."
                    ]

                let printed =
                    expected
                    |> List.map (fun (submission, fingerprint) ->
                        Encoding.UTF8.GetString(
                            Codec.encode Api.operationExecute.Input submission
                        )
                        + " "
                        + fingerprint)
                    |> String.concat "\n"

                Expect.equal (documented ()) expected $"docs/integrating.md must print:\n{printed}")
            testCase
                "the fingerprint of a trail read has fixed examples, as the guide prints"
                (fun () ->
                    for request, expected in trailExamples do
                        Expect.equal (readingTrail approval request) expected (string request)

                    let printed =
                        trailExamples
                        |> List.map (fun (request, fingerprint) ->
                            Encoding.UTF8.GetString(
                                Codec.encode Api.disclosureTrail.Input request
                            )
                            + " "
                            + fingerprint)
                        |> String.concat "\n"

                    Expect.equal
                        (documentedBy "trail-fingerprint-examples" Api.disclosureTrail.Input)
                        trailExamples
                        $"docs/integrating.md must print:\n{printed}")
            testCase "a trail read's fingerprint covers its filters and ID, not its page" (fun () ->
                let original = readingTrail approval narrowed

                Expect.equal
                    (readingTrail
                        approval
                        { narrowed with
                            Limit = 1
                            AfterCursor = Some "older-events"
                        })
                    original
                    "Another page of the same selection"

                let others =
                    [
                        readingTrail (Guid.NewGuid()) narrowed
                        readingTrail approval { narrowed with ActorId = None }
                        readingTrail
                            approval
                            { narrowed with
                                ActorId = ActorId.create case
                            }
                        readingTrail
                            approval
                            { narrowed with
                                CaseId = CaseId.create person
                            }
                        readingTrail
                            approval
                            { narrowed with
                                Kind = Some DisclosureKind.Export
                            }
                        readingTrail approval { narrowed with From = instant 3 }
                        readingTrail approval { narrowed with Until = instant 6 }
                        readingTrail approval everything
                        readingTrail approval dated
                    ]

                Expect.hasLength (List.distinct (original :: others)) 10 "All differ")
            testCase "a proof names its person, filters and end" (fun () ->
                let ends = DateTimeOffset(2026, 11, 4, 10, 0, 0, TimeSpan.Zero)

                let proof person request ends =
                    ApprovalFingerprint.trailProof installation person request ends
                    |> Convert.ToHexString

                let other = human "https://identity.test/realms/claimgrind" "owner-2"

                [
                    proof owner narrowed ends
                    proof other narrowed ends
                    proof owner everything ends
                    proof owner narrowed (ends.AddSeconds 1.)
                ]
                |> List.distinct
                |> fun distinct -> Expect.hasLength distinct 4 "All differ")
            testCase "any difference in a request gives another fingerprint" (fun () ->
                let installationWide = AuthoredGrantScope.Installation
                let inCase = AuthoredGrantScope.Case(caseId case)
                let original = grant "AUDITOR" installationWide

                let name value =
                    target InputTarget.ProfileDisplayName, text value

                let contact value =
                    target InputTarget.ProfileContact, value

                let requests =
                    [
                        "original", ofOwner original
                        "other installation", fingerprint (Guid.CreateVersion7()) owner original
                        "other person",
                        fingerprint
                            installation
                            (human "https://identity.test/realms/claimgrind" "owner-2")
                            original
                        "other issuer",
                        fingerprint
                            installation
                            (human "https://identity.test/realms/claimgrin" "downer-1")
                            original
                        "other operation",
                        ofOwner
                            { original with
                                OperationId = Guid.CreateVersion7()
                            }
                        "other command",
                        ofOwner
                            { original with
                                Task = TaskId.ofLiteral "people.revoke"
                            }
                        "other target",
                        ofOwner
                            { original with
                                Binding = OperationBinding.People(Some(Guid.CreateVersion7()), 3L)
                            }
                        "other revision",
                        ofOwner
                            { original with
                                Binding = OperationBinding.People(Some person, 4L)
                            }
                        "other role", ofOwner (grant "OWNER" installationWide)
                        "one case", ofOwner (grant "AUDITOR" inCase)
                        "name", ofOwner (profile [ name "Anna" ])
                        "cleared contact",
                        ofOwner (profile [ name "Anna"; contact SubmissionValue.Clear ])
                        "contact", ofOwner (profile [ name "Anna"; contact (text "x") ])
                        "moved character", ofOwner (profile [ name "Annax"; contact (text "") ])
                        "empty contact", ofOwner (profile [ name "Anna"; contact (text "") ])
                        "one grant", ofOwner (admit "anna" [ row "AUDITOR" installationWide ])
                        "two grants",
                        ofOwner (
                            admit
                                "anna"
                                [ row "AUDITOR" installationWide; row "CASE_READER" inCase ]
                        )
                        "two grants, exchanged",
                        ofOwner (
                            admit
                                "anna"
                                [ row "CASE_READER" inCase; row "AUDITOR" installationWide ]
                        )
                        "erase", ofOwner (erase "review-token")
                        "other review", ofOwner (erase "review-tokem")
                    ]

                let shared =
                    requests |> List.groupBy snd |> List.filter (fun (_, same) -> same.Length > 1)

                Expect.isEmpty shared "Requests with the same fingerprint")
            testCase "an approval matches only its own fingerprint" (fun () ->
                let expected =
                    match OperationSubmission.admit (erase "review-token") with
                    | Ok submission ->
                        ApprovalFingerprint.ofSubmission installation owner submission
                        |> Option.get
                    | Error() -> failtest "The erasure has another shape."

                let value = ApprovalFingerprint.text expected
                Expect.isTrue (ApprovalFingerprint.matches value expected) "The same text"

                for other in [ ""; value + "="; value.ToUpperInvariant(); value.Substring 1 ] do
                    Expect.isFalse (ApprovalFingerprint.matches other expected) other)
        ]
