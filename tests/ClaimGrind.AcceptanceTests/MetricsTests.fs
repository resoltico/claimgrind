module ClaimGrind.AcceptanceTests.MetricsTests

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open Expecto
open ClaimGrind.TestSupport

let private expectedKeys =
    function
    | "claimgrind.requests" -> [ "endpoint"; "result" ]
    | "claimgrind.request.duration" -> [ "endpoint" ]
    | "claimgrind.admission.wait.duration"
    | "claimgrind.admission.started"
    | "claimgrind.admission.finished" -> [ "gate" ]
    | "claimgrind.sessions.ended" -> [ "reason" ]
    | "claimgrind.host.delivery" -> [ "endpoint"; "state" ]
    | "claimgrind.host.refusals" -> [ "endpoint"; "code" ]
    | "claimgrind.storage.phase.duration" -> [ "dependency"; "phase" ]
    | "claimgrind.sessions.started"
    | "claimgrind.ledger.append.duration"
    | "claimgrind.ledger.head_wait.duration" -> []
    | name -> failtestf "Unexpected ClaimGrind instrument: %s" name

let private allowedValues =
    function
    | "endpoint" ->
        [
            "unknown"
            "health.live"
            "health.ready"
            "health.primary"
            "health.recovery"
            "health.identity"
            "auth.login"
            "auth.callback"
            "auth.signout"
            ExportTransport.token
        ]
        @ (AttachmentTransport.all |> List.map AttachmentTransport.token)
        @ (Api.all |> List.map _.Token)
    | "result" -> [ "succeeded"; "accepted"; "refused"; "failed"; "host_failure"; "abandoned" ]
    | "gate" ->
        [
            "ingress"
            "client"
            "principal_request"
            "cookie"
            "bearer"
            "interactive"
            "read"
            "write"
            "csv_delivery"
            "attachment_transfer"
            "session_store"
            "provider_sign_out"
            "sign_out_keys"
        ]
    | "state" -> [ "written"; "interrupted"; "no_response" ]
    | "dependency" -> [ "Register"; "Sessions"; "Witness" ]
    | "phase" -> [ "Open"; "Read"; "Cleanup" ]
    | "code" -> [ "RUNTIME_STOPPING"; "ENDPOINT_MISSING" ]
    | "reason" -> [ "logout"; "expired"; "invalid" ]
    | _ -> failtest "A tag key must be declared"

let private check (observation: MetricObservations.Observation) =
    Expect.isTrue observation.SharedMeter "Every instrument uses the one application meter"

    Expect.isTrue
        (Double.IsFinite observation.Value && observation.Value >= 0.)
        "Measurements are finite and nonnegative"

    let keys = observation.Tags |> List.map fst

    Expect.equal
        (List.sort keys)
        (expectedKeys observation.Instrument |> List.sort)
        "Exactly the declared tag keys occur, without duplicates"

    for key, value in observation.Tags do
        Expect.contains
            (allowedValues key)
            value
            "No identity, operation, case or business value can enter a tag"

    let unitName =
        if observation.Instrument.EndsWith(".duration", StringComparison.Ordinal) then
            "s"
        else
            ""

    Expect.equal observation.UnitName unitName "Duration instruments publish seconds"

[<Tests>]
let tests =
    testCaseAsync
        "native acceptance emits bounded request ledger and session metrics"
        (async {
            let! observations = MetricsAcceptance.run () |> Async.AwaitTask
            let names = observations |> List.map _.Instrument |> Set.ofList

            Expect.equal
                names
                (set
                    [
                        "claimgrind.requests"
                        "claimgrind.request.duration"
                        "claimgrind.admission.wait.duration"
                        "claimgrind.admission.started"
                        "claimgrind.admission.finished"
                        "claimgrind.host.delivery"
                        "claimgrind.host.refusals"
                        "claimgrind.storage.phase.duration"
                        "claimgrind.ledger.append.duration"
                        "claimgrind.ledger.head_wait.duration"
                        "claimgrind.sessions.started"
                        "claimgrind.sessions.ended"
                    ])
                "Every declared instrument emits during a real PostgreSQL and HTTP acceptance flow"

            observations |> List.iter check

            let values key instrument =
                observations
                |> List.filter (fun observation -> observation.Instrument = instrument)
                |> List.collect _.Tags
                |> List.choose (fun (name, value) -> if name = key then Some value else None)
                |> Set.ofList

            Expect.equal
                (values "reason" "claimgrind.sessions.ended")
                (set [ "logout"; "expired"; "invalid" ])
                "All committed session endings are exercised"

            Expect.equal
                (values "result" "claimgrind.requests")
                (set [ "succeeded"; "accepted"; "refused"; "host_failure" ])
                "Every completed request result is exercised"
        })
