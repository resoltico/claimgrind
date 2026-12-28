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
/// on its interval, and the full verification one interval after the last one storage records as
/// completed, so restarts never postpone it; at start when it is overdue. A divergence has already
/// paused the register when it is logged; resuming is an operator decision. People may be
/// written while the register is paused, and a pause can end without the resume command, so the
/// authority check also runs as soon as the service observes a pause end.
type internal AuditService
    (
        check: AuditCheck -> DateTimeOffset -> CancellationToken -> Task<AuditOutcome>,
        startup: DateTimeOffset -> CancellationToken -> Task<AuditOutcome>,
        lastFull: CancellationToken -> Task<FullAuditRecord>,
        paused: CancellationToken -> Task<bool>,
        authorityInterval: TimeSpan,
        fullInterval: TimeSpan,
        clock: TimeProvider,
        sink: TextWriter
    ) =
    inherit BackgroundService()

    /// How often the service observes whether the register is paused, as readiness does.
    static let pauseObservation = TimeSpan.FromSeconds 2.

    let write (event: obj) =
        try
            sink.WriteLine(JsonSerializer.Serialize event)
        with _ ->
            ()

    let perform kind (operation: DateTimeOffset -> CancellationToken -> Task<AuditOutcome>) token =
        task {
            let started = Stopwatch.GetTimestamp()
            let! outcome = operation (clock.GetUtcNow()) token
            let elapsed = int64 (Stopwatch.GetElapsedTime started).TotalMilliseconds

            match outcome with
            | AuditOutcome.Passed ->
                write
                    {|
                        kind = "auditPassed"
                        check = AuditCheck.token kind
                        elapsedMilliseconds = elapsed
                    |}
            | AuditOutcome.Diverged(found, breach, generation) ->
                write
                    {|
                        kind = "auditDiverged"
                        check = AuditCheck.token kind
                        finding = VerificationFinding.token found.Finding
                        breach = breach |> Option.map LedgerAnchorBreach.token |> Option.toObj
                        sequence = found.Sequence |> Option.map Sequence.value |> Option.toNullable
                        maintenanceGeneration = generation
                    |}
        }

    let run kind token = perform kind (check kind) token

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

    /// When the next full verification is due, from the signed record of the last one. A record
    /// that cannot be read, does not verify or covers a head the ledger no longer holds is
    /// reported, and the run is due at once.
    let firstFull token =
        task {
            let now = clock.GetUtcNow()

            try
                let! record = lastFull token

                match record with
                | FullAuditRecord.Unverified ->
                    write
                        {|
                            kind = "auditScheduleUnverified"
                            check = AuditCheck.token AuditCheck.Full
                        |}
                | FullAuditRecord.BeyondLedger ->
                    write
                        {|
                            kind = "auditScheduleBeyondLedger"
                            check = AuditCheck.token AuditCheck.Full
                        |}
                | FullAuditRecord.Missing
                | FullAuditRecord.Completed _ -> ()

                return FullAuditRecord.due fullInterval now record
            with
            | :? OperationCanceledException when token.IsCancellationRequested -> return now
            | error ->
                write
                    {|
                        kind = "auditUnavailable"
                        check = AuditCheck.token AuditCheck.Full
                        error = error.GetType().Name
                    |}

                return now
        }

    /// Run before the writer accepts requests: if the check cannot run, startup fails visibly
    /// instead of serving unchecked authority.
    member _.Startup token =
        perform AuditCheck.Authority startup token

    override _.ExecuteAsync token =
        task {
            try
                let mutable nextAuthority = clock.GetUtcNow() + authorityInterval
                let! scheduled = firstFull token
                let mutable nextFull = scheduled
                let mutable nextPause = clock.GetUtcNow()
                let mutable wasPaused = false

                while not token.IsCancellationRequested do
                    let wait = (min (min nextAuthority nextFull) nextPause) - clock.GetUtcNow()

                    if wait > TimeSpan.Zero then
                        do! Task.Delay(wait, clock, token)

                    let now = clock.GetUtcNow()

                    if now >= nextPause then
                        let! observed =
                            task {
                                try
                                    let! value = paused token
                                    return Some value
                                with
                                | :? OperationCanceledException when token.IsCancellationRequested ->
                                    return raise (OperationCanceledException token)
                                | _ -> return None
                            }

                        match observed with
                        | Some false when wasPaused ->
                            wasPaused <- false
                            nextAuthority <- now
                        | Some value -> wasPaused <- value
                        | None -> ()

                        nextPause <- clock.GetUtcNow() + pauseObservation

                    if now >= nextFull then
                        do! attempt AuditCheck.Full token
                        nextFull <- clock.GetUtcNow() + fullInterval

                    if now >= nextAuthority then
                        do! attempt AuditCheck.Authority token
                        nextAuthority <- clock.GetUtcNow() + authorityInterval
            with :? OperationCanceledException when token.IsCancellationRequested ->
                ()
        }
