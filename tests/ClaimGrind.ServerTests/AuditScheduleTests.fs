/// The writer's audit service schedules the full verification from the stored record of the last
/// completed run, so frequent restarts cannot postpone an overdue run.
module ClaimGrind.ServerTests.AuditScheduleTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Server

let private hour = TimeSpan.FromHours 1.

let private completed (observedAt: DateTimeOffset) =
    FullAuditRecord.Completed
        {
            ObservedAt = observedAt
            Head = LedgerPosition.genesis
            Diverged = None
        }

/// Starts a writer's audit service with the given record, and reports whether it ran the full
/// verification within the wait, and what it logged.
let private start (record: FullAuditRecord) (wait: TimeSpan) =
    task {
        let full = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let check kind (_: DateTimeOffset) (_: CancellationToken) =
            if kind = AuditCheck.Full then
                full.TrySetResult() |> ignore

            Task.FromResult AuditOutcome.Passed

        use sink = new StringWriter()

        use service =
            new AuditService(
                check,
                check AuditCheck.Authority,
                (fun _ -> Task.FromResult record),
                (fun _ -> Task.FromResult false),
                hour,
                TimeSpan.FromHours 24.,
                TimeProvider.System,
                sink
            )

        do! service.StartAsync CancellationToken.None
        let! finished = Task.WhenAny(full.Task, Task.Delay wait)
        do! service.StopAsync CancellationToken.None
        return finished = full.Task, sink.ToString()
    }

/// Reports how many authority checks ran after startup within the wait, while the register is
/// paused for the first `pausedFor` observations and then resumes.
let private authorityAfterPause (pausedFor: int) (wait: TimeSpan) =
    task {
        let mutable observations = 0
        let mutable authority = 0

        let check kind (_: DateTimeOffset) (_: CancellationToken) =
            if kind = AuditCheck.Authority then
                Interlocked.Increment &authority |> ignore

            Task.FromResult AuditOutcome.Passed

        let paused (_: CancellationToken) =
            Task.FromResult(Interlocked.Increment &observations <= pausedFor)

        use sink = new StringWriter()

        use service =
            new AuditService(
                check,
                check AuditCheck.Authority,
                (fun _ -> Task.FromResult(completed DateTimeOffset.UtcNow)),
                paused,
                hour,
                TimeSpan.FromHours 24.,
                TimeProvider.System,
                sink
            )

        do! service.StartAsync CancellationToken.None
        do! Task.Delay wait
        do! service.StopAsync CancellationToken.None
        return authority
    }

[<Tests>]
let tests =
    testList
        "audit schedule"
        [
            testTask
                "restarts every 10 seconds for 30 seconds still run an overdue full verification" {
                let overdue = completed (DateTimeOffset.UtcNow - TimeSpan.FromHours 25.)

                for restart in 1..3 do
                    let! ran, _ = start overdue (TimeSpan.FromSeconds 10.)
                    Expect.isTrue ran $"Start {restart} ran the overdue full verification"
            }

            testTask "a broken ledger anchor is logged with the condition that failed" {
                let found =
                    {
                        Sequence = None
                        Finding = VerificationFinding.LedgerAnchor
                        Attachment = None
                    }

                use sink = new StringWriter()

                let logged breach =
                    task {
                        use service =
                            new AuditService(
                                (fun _ _ _ -> Task.FromResult AuditOutcome.Passed),
                                (fun _ _ ->
                                    Task.FromResult(AuditOutcome.Diverged(found, breach, 1L))),
                                (fun _ -> Task.FromResult FullAuditRecord.Missing),
                                (fun _ -> Task.FromResult false),
                                hour,
                                TimeSpan.FromHours 24.,
                                TimeProvider.System,
                                sink
                            )

                        do! service.Startup CancellationToken.None
                    }

                do! logged (Some LedgerAnchorBreach.PrimaryBehind)
                do! logged None

                let breaches =
                    sink.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun line ->
                        use document = System.Text.Json.JsonDocument.Parse line
                        document.RootElement.GetProperty("breach").GetString())

                Expect.equal breaches [| "PRIMARY_BEHIND"; null |] "Each line names its condition"
            }

            testTask "the authority check runs as soon as a pause is observed to end" {
                let! checks = authorityAfterPause 2 (TimeSpan.FromSeconds 7.)
                Expect.equal checks 1 "One authority check follows the end of the pause"
                let! unpaused = authorityAfterPause 0 (TimeSpan.FromSeconds 5.)
                Expect.equal unpaused 0 "No pause, no early authority check"
            }

            testTask "a recent completed run is not repeated at start" {
                let recent = completed (DateTimeOffset.UtcNow - hour)
                let! ran, _ = start recent (TimeSpan.FromSeconds 1.)
                Expect.isFalse ran "The next run is a day after the recorded one"
            }

            testTask "an untrusted record is reported and runs the full verification at once" {
                for record, event in
                    [
                        FullAuditRecord.Unverified, "auditScheduleUnverified"
                        FullAuditRecord.BeyondLedger, "auditScheduleBeyondLedger"
                    ] do
                    let! ran, log = start record (TimeSpan.FromSeconds 10.)
                    Expect.isTrue ran $"{record} does not postpone the run"
                    Expect.stringContains log event $"{record} is reported"
            }
        ]
