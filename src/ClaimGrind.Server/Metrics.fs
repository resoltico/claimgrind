namespace ClaimGrind.Server

open System
open System.Collections.Generic
open System.Diagnostics
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Application

[<RequireQualifiedAccess>]
type internal RequestMetricResult =
    | Succeeded
    | Accepted
    | Refused
    | Failed
    | HostFailure
    | Abandoned
    | Relayed

/// Hosting observations use only closed endpoint, result and session-reason values.
module internal WebMetrics =
    let private meter = Service.metrics
    let private requests = meter.CreateCounter<int64>("claimgrind.requests")

    let private duration =
        meter.CreateHistogram<double>("claimgrind.request.duration", "s")

    let private digests = meter.CreateCounter<int64>("claimgrind_digest_total")
    let private starts = meter.CreateCounter<int64>("claimgrind.sessions.started")
    let private ends = meter.CreateCounter<int64>("claimgrind.sessions.ended")

    let private safe record =
        try
            record ()
        with _ ->
            ()

    let digest outcome =
        safe (fun () ->
            digests.Add(
                1L,
                KeyValuePair<string, obj>("outcome", ClaimGrind.Domain.DigestOutcome.token outcome)
            ))

    let result =
        function
        | ReplyKind.Rejected -> RequestMetricResult.Refused
        | ReplyKind.Failed
        | ReplyKind.ReceiptUnavailable
        | ReplyKind.OutcomeUnknown
        | ReplyKind.CommittedUnanchored -> RequestMetricResult.Failed
        | ReplyKind.Accepted -> RequestMetricResult.Accepted
        | ReplyKind.Succeeded
        | ReplyKind.Reviewed
        | ReplyKind.AlreadyAccepted
        | ReplyKind.Pending
        | ReplyKind.NotAccepted -> RequestMetricResult.Succeeded

    let private resultToken =
        function
        | RequestMetricResult.Succeeded -> "succeeded"
        | RequestMetricResult.Accepted -> "accepted"
        | RequestMetricResult.Refused -> "refused"
        | RequestMetricResult.Failed -> "failed"
        | RequestMetricResult.HostFailure -> "host_failure"
        | RequestMetricResult.Abandoned -> "abandoned"
        | RequestMetricResult.Relayed -> "relayed"

    let private recordRequest endpoint result (elapsed: TimeSpan) =
        safe (fun () ->
            let mutable tags = TagList()
            tags.Add("endpoint", endpoint)
            tags.Add("result", resultToken result)
            requests.Add(1L, &tags)
            duration.Record(elapsed.TotalSeconds, KeyValuePair<string, obj>("endpoint", endpoint)))

    let request endpoint result elapsed = recordRequest endpoint result elapsed

    let private deliveries = meter.CreateCounter<int64>("claimgrind.host.delivery")
    let private refusals = meter.CreateCounter<int64>("claimgrind.host.refusals")

    let delivery endpoint state =
        safe (fun () ->
            let mutable tags = TagList()
            tags.Add("endpoint", endpoint)
            tags.Add("state", state)
            deliveries.Add(1L, &tags))

    let refusal endpoint reason =
        safe (fun () ->
            let mutable tags = TagList()
            tags.Add("endpoint", endpoint)
            tags.Add("code", HostFailureReason.code reason)
            refusals.Add(1L, &tags))

    let private age =
        meter.CreateHistogram<double>("claimgrind.health.observation_age.duration", "s")

    let observationAge dependency (elapsed: TimeSpan) =
        safe (fun () ->
            age.Record(elapsed.TotalSeconds, KeyValuePair<string, obj>("dependency", dependency)))

    let private relayStage =
        meter.CreateHistogram<double>("claimgrind.digest.relay.duration", "s")

    let relay stage (elapsed: TimeSpan) =
        safe (fun () ->
            relayStage.Record(elapsed.TotalSeconds, KeyValuePair<string, obj>("phase", stage)))

    let sessionStarted () = safe (fun () -> starts.Add 1L)

    let private ended reason count =
        let reason =
            match reason with
            | SessionEndReason.Logout -> "logout"
            | SessionEndReason.Expired -> "expired"
            | SessionEndReason.Invalid -> "invalid"
            | SessionEndReason.AcceptedMethodsChanged -> "accepted-methods-changed"
            | SessionEndReason.PersonLimit -> "person-limit"
            | SessionEndReason.ProviderSignOut -> "provider-sign-out"

        if count > 0L then
            safe (fun () -> ends.Add(count, KeyValuePair<string, obj>("reason", reason)))

    let sessionEnded reason = ended reason 1L
    let sessionsExpired count = ended SessionEndReason.Expired count

    let sessionChanges (changes: SessionChanges<'value>) =
        changes.Ended |> List.iter sessionEnded
        changes.Value
