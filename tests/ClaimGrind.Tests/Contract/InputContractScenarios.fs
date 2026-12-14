module ClaimGrind.Tests.InputContractScenarios

open ClaimGrind.Cli

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

open System
open System.Text
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open Hedgehog
open Hedgehog.FSharp
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Tests.CaseBuilders
open ClaimGrind.Tests.ContractScenarioInputs
open ClaimGrind.Tests.OutcomeContractScenarios


let internal rejectFrames () =
    for value in
        [
            "{}"
            "{\"endpoint\":\"context\",\"input\":{},\"extra\":0}"
            "{\"endpoint\":\"context\",\"endpoint\":\"context\",\"input\":{}}"
            "not-json"
        ] do
        Expect.isError
            (ClaimGrind.Cli.Frames.admit (bytes value))
            "Malformed, duplicate and unknown members refuse"

    Expect.isError (ClaimGrind.Cli.Frames.admit [| 0xffuy |]) "UTF8 is strict"

    Expect.isError
        (ClaimGrind.Cli.Frames.admit (
            Array.create (ClaimGrind.Cli.FrameReader.MaximumBytes + 1) 32uy
        ))
        "Frames are bounded"

    let original = bytes "{ \"endpoint\": \"context\", \"input\": { } }"
    let invocation = ClaimGrind.Cli.Frames.admit original |> accepted
    let copy = ClaimGrind.Cli.Frames.inputBytes invocation
    copy[0] <- 0uy

    Expect.equal
        (ClaimGrind.Cli.Frames.inputBytes invocation)
        (bytes "{}")
        "Stored prepared input bytes survive caller mutation"

let internal integerLexemes () =
    let wire =
        Codec.encode
            Api.operationExecute.Input
            (Submissions.create
                "work.update"
                id
                (Binding.Work(CaseSelector.Reference "CC-GZ69-F5VA-HG5Q-HD73-30", Revision.zero))
                (Submissions.fields [ BusinessField.HandlingSummary, "Wire integer boundaries" ]))
        |> Encoding.UTF8.GetString

    for value in [ "-1"; "9007199254740992"; "1.0"; "1e0"; "\"1\"" ] do
        Expect.isError
            (Codec.decode
                Limits.MaximumRequestBytes
                Api.operationExecute.Input
                (bytes (wire.Replace("\"expectedRevision\":0", "\"expectedRevision\":" + value))))
            "Strict lexical request integers"

    for value in [ "0"; "-0"; "9007199254740991" ] do
        Expect.isOk
            (Codec.decode
                Limits.MaximumRequestBytes
                Api.operationExecute.Input
                (bytes (wire.Replace("\"expectedRevision\":0", "\"expectedRevision\":" + value))))
            "Safe integer boundaries"

    for sequence in [ 0L; 9007199254740992L ] do
        Expect.throws
            (fun () ->
                CliReplies.encodeData
                    Api.operationExecute
                    {

                        ExecuteReply.OperationId = id
                        Outcome =
                            ExecuteResult.Accepted(
                                ({ receipt with
                                    Position =
                                        { position with
                                            Sequence = (CaseFixtures.sequence (sequence))
                                        }
                                })
                            )
                    }
                |> ignore)
            "Accepted sequence bounds"

let internal retainedText () =
    for name in [ String.replicate 201 "A"; "Earlier‮Name" ] do
        let original = familySnapshot (opened ())

        let fields =
            { viewFields original with
                Registration =
                    (ClaimGrind.TestSupport.DomainInputs.registrationStateWith
                        [
                            BusinessField.PolicyNumber,
                            Admitted.Identifier(
                                Identifier.parse name |> Result.defaultWith (string >> failwith)
                            )
                        ]
                        ((viewFields original).Registration))
            }

        let snapshot =
            { original with
                State = ClaimGrind.Domain.CaseState.Active(fields)
            }

        admitted
            Api.caseGet.Output
            (RepresentationReply.Data(
                Outcome.Succeeded
                    {
                        Parties = []
                        PartyOffers = []
                        RelatedCases = RelatedCaseLinks.empty
                        FamilySequence = Sequence.create 1L |> Option.get
                        ErasureReviewToken = None
                        LatestPayments = []
                        PaymentPayees = []
                        Mine = false
                        Work = Inputs.workView snapshot.State
                        Disposition = None
                        NextReminders = []
                        Notes =
                            {
                                Items = []
                                Count = 0L
                                CanAdd = false
                            }
                        ChangedAt = DomainInputs.workBasis.ObservedAt
                        RecordedBy = ClaimGrind.TestSupport.ResponseExamples.caseRead.RecordedBy
                        Stages = DomainInputs.stageDisplay snapshot.State
                        Snapshot = snapshot
                        Headline = CaseHeadline.Undecided
                        Attention = []
                        Advice = Inputs.caseAdvice snapshot.State
                    }
            ))

        |> ignore

let internal peopleWire kind issuer subject =
    JsonSerializer.SerializeToUtf8Bytes
        {|
            operationId = id.ToString("D")
            task = "people.register"
            binding =
                {|
                    kind = "PEOPLE"
                    expectedRevision = 0L
                |}
            inputs =
                Map.ofList
                    [
                        "input:principal.kind", kind
                        "input:principal.issuer", issuer
                        "input:principal.subject", subject
                        "input:profile.displayName", "Authored"
                    ]
        |}


let internal principalAdmission () =
    let expected =
        [
            true, "HUMAN", "https://issuer.example/", String.replicate 255 "a"
            false, "HUMAN", "https://issuer.example/", String.replicate 256 "a"
            false, "HUMAN", "https://issuer.example/", String.replicate 256 "\U0001f642"
            false, "HUMAN", "https://issuer.example/", String.replicate 257 "\U0001f642"
            true, "SERVICE", "https://issuer.example/", String.replicate 255 "a"
            false, "SERVICE", "https://issuer.example/", String.replicate 256 "a"
            true,
            "HUMAN",
            "https://issuer.example/"
            + String.replicate (2048 - "https://issuer.example/".Length) "a",
            "subject"
            false,
            "HUMAN",
            "https://issuer.example/"
            + String.replicate (2049 - "https://issuer.example/".Length) "a",
            "subject"
            false, "HUMAN", "https://issuer.example", "subject"
            false, "HUMAN", "https://user@issuer.example/", "subject"
            false, "HUMAN", "https://issuer.example/?q=x", "subject"
            false, "HUMAN", "https://issuer.example/#x", "subject"
            false, "HUMAN", "https://issuer.example/", " "
            false, "HUMAN", "https://issuer.example/", "Unicode \U0001f642 subject"
        ]

    for admitted, kind, issuer, subject in expected do
        let wire = peopleWire kind issuer subject

        let syntax =
            Codec.decode Limits.MaximumRequestBytes Api.operationExecute.Input wire
            |> accepted

        Expect.equal
            (OperationSubmission.syntax syntax |> Option.isNone)
            admitted
            "Only authoritative principal admission judges identity semantics"

    let invalidKind = peopleWire "UNKNOWN" "https://issuer.example/" "subject"

    Expect.isError
        (Codec.decode Limits.MaximumRequestBytes Api.operationExecute.Input invalidKind)
        "Closed principal kind"

let internal policyHints () =
    use catalog = artifact "catalog.json"

    let claimant =
        catalog.RootElement.GetProperty("fields").EnumerateArray()
        |> Seq.find (fun field -> field.GetProperty("name").GetString() = "policyNumber")

    Expect.equal
        (claimant.GetProperty("scalar").GetProperty("maximumCharacters").GetInt32())
        80
        "Current policy is a nonvalidating hint"

let internal peopleFieldPresentation () =
    use document = artifact "catalog.json"
    let root = document.RootElement
    let fields = root.GetProperty("inputFields").EnumerateArray() |> Seq.toList

    let names =
        fields
        |> List.map (fun field -> field.GetProperty("name").GetString() |> nonNull)

    Expect.equal names.Length (Set.ofList names).Count "Presentation identifiers are unique"

    Expect.equal
        (root.GetProperty("fields").GetArrayLength())
        CaseFields.declarations.Length
        "Protocol labels add no business fields"

    Expect.equal
        (Set.ofList names)
        ((TaskInputId.technical |> List.map TaskInputId.key) |> Set.ofList)
        "Every catalog-owned technical input has presentation metadata"

    for field in fields do
        let name = field.GetProperty("name").GetString() |> nonNull
        let labelId = field.GetProperty("labelId").GetString() |> nonNull

        let identity =
            TaskInputId.technical |> List.find (fun input -> TaskInputId.key input = name)

        // This exhaustive owner table independently checks every semantic input namespace.
        let prefix =
            match identity with
            | TaskInputId.Target _
            | TaskInputId.DisclosureCaseReference -> "field."
            | TaskInputId.ReminderState
            | TaskInputId.ReminderDue
            | TaskInputId.ReminderKindFilter
            | TaskInputId.DeadlineOutcomeFilter
            | TaskInputId.ConsistentSnapshot
            | TaskInputId.IncludeInactive
            | TaskInputId.SettleOnly
            | TaskInputId.ConfirmRetirement
            | TaskInputId.Scope
            | TaskInputId.ActorId
            | TaskInputId.CaseId
            | TaskInputId.Lifecycle
            | TaskInputId.Status
            | TaskInputId.Progress
            | TaskInputId.CaseView
            | TaskInputId.ResponsibleActorFilter
            | TaskInputId.RoleFilter
            | TaskInputId.DisclosureCaseId
            | TaskInputId.DisclosureFromDate
            | TaskInputId.DisclosureThroughDate
            | TaskInputId.DisclosureKind
            | TaskInputId.DisclosureFrom
            | TaskInputId.DisclosureUntil
            | TaskInputId.ReminderView
            | TaskInputId.TimelineFilter
            | TaskInputId.Order
            | TaskInputId.NextReminderTiming
            | TaskInputId.CaseDate _
            | TaskInputId.GroupBy
            | TaskInputId.CountCases
            | TaskInputId.CountReminders
            | TaskInputId.Assignment -> "input."

        Expect.equal
            labelId
            (match identity with
             | TaskInputId.DisclosureCaseReference -> "field.caseReference.label"
             | TaskInputId.DisclosureCaseId -> "input.caseId.label"
             | TaskInputId.ReminderKindFilter -> "field.kind.label"
             | _ -> prefix + name + ".label")
            "The input owner determines its message namespace"

        Expect.isFalse
            (field.TryGetProperty "label" |> fst)
            "CatalogDocument carry keys, not authored prose."

    let input name =
        fields |> List.find (fun field -> field.GetProperty("name").GetString() = name)

    let listRole = input "roleFilter"
    let grantRole = input "role"

    for part in [ "label"; "hint"; "rule" ] do
        Expect.equal
            (listRole.GetProperty(part + "Id").GetString())
            ("input.roleFilter." + part)
            "Directory filtering owns its purpose-specific guidance"

        Expect.equal
            (grantRole.GetProperty(part + "Id").GetString())
            ("field.role." + part)
            "Grant authoring keeps its distinct guidance"

let internal decoderProperty =
    let wireSeed = Codec.encode Api.operationExecute.Input (caseRequest registration)
    let invocationSeed = bytes """{"endpoint":"context","input":{}}"""

    let replySeed =
        bytes
            """{"endpoint":"context","operationId":null,"delivery":"NOT_SENT","result":{"hostFailure":{"code":"RUNTIME_STOPPING","phase":"NOT_STARTED"}}}"""

    Expect.isOk (Frames.admit invocationSeed) "The invocation seed admits"

    Expect.isOk
        (Frames.admitWithReason invocationSeed)
        "The CLI admits the seed through its classified path"

    Expect.isOk (Frames.decode replySeed) "The reply seed admits"

    let inputs seed =
        Gen.choice [ DecoderCorpora.jsonLike; DecoderCorpora.mutated seed ]

    let total decoder raw =
        try
            decoder raw |> ignore
            true
        with _ ->
            false

    let admitEvery maximum admit raw =
        match StrictJson.read maximum raw with
        | Error _ -> ()
        | Ok value ->
            for endpoint in Api.all do
                admit endpoint value |> ignore

    property {
        let! invocation = inputs invocationSeed
        let! reply = inputs replySeed
        let! wire = inputs wireSeed

        return
            total Frames.admit invocation
            && total Frames.admitWithReason invocation
            && total Frames.decode reply
            && total (admitEvery Limits.MaximumRequestBytes Api.admitInput) wire
            && total (admitEvery Limits.MaximumResponseBytes Api.admitOutput) wire
    }
