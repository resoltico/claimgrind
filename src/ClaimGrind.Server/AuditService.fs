namespace ClaimGrind.Server

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Hosting
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain

/// Continuous verification: the bounded authority check before the writer accepts requests and
/// on its interval, and the full verification on its own interval. A divergence has already
/// paused the register when it is logged; resuming is an operator decision.
type internal AuditService
    (
        check: AuditCheck -> DateTimeOffset -> CancellationToken -> Task<AuditOutcome>,
        authorityInterval: TimeSpan,
        fullInterval: TimeSpan,
        clock: TimeProvider,
        sink: TextWriter
    ) =
    inherit BackgroundService()

    let write (event: obj) =
        try
            sink.WriteLine(JsonSerializer.Serialize event)
        with _ ->
            ()

    let run kind token =
        task {
            let started = Stopwatch.GetTimestamp()
            let! outcome = check kind (clock.GetUtcNow()) token
            let elapsed = int64 (Stopwatch.GetElapsedTime started).TotalMilliseconds

            match outcome with
            | AuditOutcome.Passed ->
                write
                    {|
                        kind = "auditPassed"
                        check = AuditCheck.token kind
                        elapsedMilliseconds = elapsed
                    |}
            | AuditOutcome.Diverged(found, generation) ->
                write
                    {|
                        kind = "auditDiverged"
                        check = AuditCheck.token kind
                        finding = VerificationFinding.token found.Finding
                        sequence = found.Sequence |> Option.map Sequence.value |> Option.toNullable
                        maintenanceGeneration = generation
                    |}
        }

    /// A scheduled run that cannot complete is reported and retried at its next interval.
    let attempt kind (token: CancellationToken) =
        task {
            try
                do! run kind token
            with
            | :? OperationCanceledException when token.IsCancellationRequested -> ()
            | error ->
                write
                    {|
                        kind = "auditUnavailable"
                        check = AuditCheck.token kind
                        error = error.GetType().Name
                    |}
        }

    /// Run before the writer accepts requests: if the check cannot run, startup fails visibly
    /// instead of serving unchecked authority.
    member _.Startup token = run AuditCheck.Authority token

    override _.ExecuteAsync token =
        task {
            try
                let mutable nextAuthority = clock.GetUtcNow() + authorityInterval
                let mutable nextFull = clock.GetUtcNow() + fullInterval

                while not token.IsCancellationRequested do
                    let wait = (min nextAuthority nextFull) - clock.GetUtcNow()

                    if wait > TimeSpan.Zero then
                        do! Task.Delay(wait, clock, token)

                    let now = clock.GetUtcNow()

                    if now >= nextFull then
                        do! attempt AuditCheck.Full token
                        nextFull <- clock.GetUtcNow() + fullInterval

                    if now >= nextAuthority then
                        do! attempt AuditCheck.Authority token
                        nextAuthority <- clock.GetUtcNow() + authorityInterval
            with :? OperationCanceledException when token.IsCancellationRequested ->
                ()
        }
