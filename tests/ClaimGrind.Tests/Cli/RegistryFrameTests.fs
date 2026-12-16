module ClaimGrind.Tests.RegistryFrameTests

open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Cli

open System
open System.Text
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json

let private id = Guid.Parse "10000000-0000-7000-8000-000000000001"
let private other = Guid.Parse "10000000-0000-7000-8000-000000000002"

let private accepted value =
    value
    |> Result.defaultWith (fun problem -> failtest (sprintf "Unexpected frame refusal: %A" problem))

let private bytes (text: string) = Encoding.UTF8.GetBytes text

let private source =
    """{"endpoint":"operation.execute","input":{"operationId":"10000000-0000-7000-8000-000000000001","task":"people.register","binding":{"kind":"PEOPLE","expectedRevision":0},"inputs":{"input:principal.kind":"HUMAN","input:principal.issuer":"https://issuer.example/","input:principal.subject":"synthetic","input:profile.displayName":"Authored"}}}"""

let private frozen () =
    let original = bytes source
    let prepared = Frames.admit original |> accepted
    let first = Frames.inputBytes prepared
    Array.fill original 0 original.Length 0uy
    let callerCopy = Frames.inputBytes prepared
    Array.fill callerCopy 0 callerCopy.Length 0uy

    Expect.equal
        (Frames.inputBytes prepared)
        first
        "Neither caller-owned byte array can alter prepared content."

    let retry = Frames.encodeInvocation prepared

    Expect.isFalse
        ((Encoding.UTF8.GetString retry).Contains '\n')
        "The retry frame is one physical line."

    let replay = Frames.admit retry |> accepted

    Expect.equal
        (Frames.inputBytes replay)
        first
        "Retry sends exactly the bytes frozen for the first attempt."

    Expect.equal
        (Frames.operationId replay)
        (Some id)
        "Preparation and retry retain the caller's ID."

let private preparedEncoding () =
    let literal =
        source.Replace("synthetic", "synthetic-é") |> bytes |> Frames.admit |> accepted

    let escaped =
        source.Replace("synthetic", "synth\\u0065tic-\\u0065\\u0301")
        |> bytes
        |> Frames.admit
        |> accepted

    Expect.equal
        (Frames.inputBytes escaped)
        (Frames.inputBytes literal)
        "Preparation removes JSON escape spelling without changing string contents."

    let subject =
        Frames.input escaped
        |> JsonValue.tryMember "inputs"
        |> Option.bind (JsonValue.tryMember "input:principal.subject")

    Expect.equal
        subject
        (Some(JsonValue.String "synthetic-é"))
        "Preparation preserves combining characters without Unicode normalization."

    let replay = Frames.encodeInvocation escaped |> Frames.admit |> accepted

    Expect.equal
        (Frames.inputBytes replay)
        (Frames.inputBytes escaped)
        "The exported one-line frame reproduces the exact prepared HTTP body."

let private byteBoundaries () =
    let padded =
        source.Replace("\"input\":", "\"input\":" + String.replicate Limits.MaximumRequestBytes " ")
        |> bytes

    Expect.isGreaterThan
        padded.Length
        Limits.MaximumRequestBytes
        "Original formatting exceeds the HTTP body allowance."

    let prepared = Frames.admit padded |> accepted

    Expect.isLessThan
        (Frames.inputBytes prepared).Length
        Limits.MaximumRequestBytes
        "The HTTP allowance applies to the compact body prepared before dispatch."

    let large =
        source.Replace("synthetic", String.replicate Limits.MaximumRequestBytes "x")
        |> bytes

    match Frames.admit large with
    | Error problem ->
        Expect.equal problem.Path "$.input" "An oversized prepared body fails at the body limit."
    | Ok _ -> failtest "A compact body beyond the HTTP limit must refuse."

    let excessive =
        bytes (String.replicate ClaimGrind.Cli.FrameReader.MaximumBytes " " + source)

    Expect.isError
        (Frames.admit excessive)
        "The original stdin bytes retain their independent invocation bound."

let private reply result delivery =
    {
        Endpoint = Some(EndpointId.Actor(ActorEndpoint.Operation OperationEndpoint.Execute))
        OperationId = Some id
        Delivery = delivery
        Result = result
    }

let private frameRoundTrip frame =
    Expect.equal
        (Frames.encode frame |> Frames.decode |> Result.map CliReplies.frameFacts)
        (Ok(CliReplies.frameFacts frame))
        "The minimal frame retains its facts."

let private results () =
    for failure in
        [
            CliFailure.AuthenticationFailed
            CliFailure.ServiceUnavailable
            CliFailure.Cancelled
            CliFailure.Internal
            (CliFailure.InvalidFrame InvalidFrameReason.Schema)
            CliFailure.InvalidResponse
            CliFailure.ContractMismatch
        ] do
        frameRoundTrip (reply (FrameResult.LocalFailure failure) DeliveryState.NotSent)

    for setting, _ in InputDiagnostics.configurationSettings do
        for issue, _ in ConfigurationIssue.all do
            frameRoundTrip (
                reply
                    (FrameResult.LocalFailure(CliFailure.ConfigurationIssue(setting, issue)))
                    DeliveryState.NotSent
            )

    for phase in [ Some ExecutionPhase.NotStarted; Some ExecutionPhase.StartedUnconfirmed ] do
        frameRoundTrip (
            reply
                (FrameResult.HostFailure
                    {
                        Code = HostFailureCode.Internal
                        Phase = phase
                        Problem = None
                    })
                DeliveryState.Uncertain
        )

    let output =
        ClaimGrind.Tests.CliReplies.ofData
            Api.operationExecute
            {

                ExecuteReply.OperationId = id
                Outcome = ExecuteResult.Rejected(Refusal.People PeopleRefusal.LastOwner)
            }

    frameRoundTrip (reply (FrameResult.Reply output) DeliveryState.Delivered)

let private exits () =
    let local failure delivery =
        reply (FrameResult.LocalFailure failure) delivery |> Frames.exitCode

    Expect.equal
        (local CliFailure.ServiceUnavailable DeliveryState.Uncertain)
        4
        "A dispatched mutation without confirmation stays uncertain."

    Expect.equal
        (local CliFailure.ServiceUnavailable DeliveryState.NotSent)
        3
        "Pre-dispatch failure is definite."

    Expect.equal
        (local CliFailure.Cancelled DeliveryState.NotSent)
        130
        "Pre-dispatch cancellation retains its exit."

    Expect.equal
        (local CliFailure.Internal DeliveryState.NotSent)
        70
        "Local programming failure retains its exit."

    Expect.equal
        (local (CliFailure.InvalidFrame InvalidFrameReason.Schema) DeliveryState.NotSent)
        64
        "An invalid local frame is a usage failure."

    for failure, expected in
        [
            CliFailure.ConfigurationIssue(CliSetting.ServiceUrl, ConfigurationIssue.Missing), 78
            CliFailure.InvalidResponse, 3
            CliFailure.ContractMismatch, 3
        ] do
        Expect.equal (local failure DeliveryState.NotSent) expected "Local failure exit"

        let preparation = PreparationCause.LocalFailure failure

        let result =
            FrameResult.PreparationFailure
                {
                    Step = PreparationStep.Authentication
                    Cause = preparation
                }

        Expect.equal
            (reply result DeliveryState.NotSent |> Frames.exitCode)
            expected
            "Preparation failure exit"

    let output =
        ClaimGrind.Tests.CliReplies.ofData
            Api.operationExecute
            {

                ExecuteReply.OperationId = id
                Outcome = ExecuteResult.OutcomeUnknown
            }

    Expect.equal
        (reply (FrameResult.Reply output) DeliveryState.Uncertain |> Frames.exitCode)
        4
        "Lost commit confirmation exits four."

let private refusingFrames () =
    for input in
        [
            "{}"
            "{\"endpoint\":\"case.execute\",\"input\":{}}"
            "{\"endpoint\":\"context\",\"input\":{},\"extra\":0}"
            "{\"endpoint\":\"context\",\"input\":{},\"input\":{}}"
        ] do
        Expect.isError
            (Frames.admit (bytes input))
            "Unknown, extra and duplicate frame members refuse."

    Expect.isError
        (ServiceReply.read
            (Api.forActor (ActorEndpoint.Operation OperationEndpoint.Execute))
            (JsonValue.Object []))
        "A malformed raw reply cannot construct a typed value."

    let typed =
        ClaimGrind.Tests.CliReplies.ofData
            Api.operationExecute
            {
                ExecuteReply.OperationId = id
                Outcome = ExecuteResult.OutcomeUnknown
            }

    let invalid =
        { reply (FrameResult.Reply typed) DeliveryState.Delivered with
            Endpoint = Some(EndpointId.Actor(ActorEndpoint.Query QueryTaskId.Context))
        }

    Expect.throws
        (fun () -> Frames.encode invalid |> ignore)
        "A frame cannot retag a typed value for another endpoint."

[<Tests>]
let tests =
    testList
        "registry CLI frames"
        [
            testCase "preparation freezes one-line exact retry bytes" frozen
            testCase
                "preparation freezes compact encoding and preserves Unicode contents"
                preparedEncoding
            testCase "invocation and prepared HTTP body have independent byte bounds" byteBoundaries
            testCase "result frames carry only delivery and validated results" results
            testCase "uncertainty and local failures retain exit semantics" exits
            testCase "invalid frame boundaries reject" refusingFrames
        ]


[<Tests>]
let boundedFrameReasons =
    testCase "local frame admission reports only bounded reasons" (fun () ->
        let samples =
            [
                "not json", InvalidFrameReason.NotJson
                "{\"endpoint\":\"context\",\"endpoint\":\"context\",\"input\":{}}",
                InvalidFrameReason.DuplicateKey
                "{\"endpoint\":\"no.such.endpoint\",\"input\":{}}",
                InvalidFrameReason.UnknownEndpoint
                "{}", InvalidFrameReason.Schema
                String('x', ClaimGrind.Cli.FrameReader.MaximumBytes + 1),
                InvalidFrameReason.TooLarge
            ]

        for source, expected in samples do
            match Frames.admitWithReason (Encoding.UTF8.GetBytes source) with
            | Error actual ->
                Expect.equal actual expected "Admission preserves the failure category"
            | Ok _ -> failtest "Malformed frame was admitted"

            frameRoundTrip (
                reply
                    (FrameResult.LocalFailure(CliFailure.InvalidFrame expected))
                    DeliveryState.NotSent
            ))
