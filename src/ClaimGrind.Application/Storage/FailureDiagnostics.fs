namespace ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open System
open System.Diagnostics
open System.Threading
open Npgsql
open ClaimGrind.Application.Contracts

module internal FailureDiagnostics =
    type private Context =
        {
            Correlation: Guid
            mutable Phase: FailurePhase
            mutable Entered: int64
            mutable Reported: bool
        }

    let correlation = AsyncLocal<Guid option>()

    let private observers =
        Collections.Concurrent.ConcurrentDictionary<Guid, FailureDiagnostic -> unit>()

    let subscribe observer =
        let key = Guid.NewGuid()
        observers[key] <- observer

        { new IDisposable with
            member _.Dispose() = observers.TryRemove key |> ignore
        }

    let private dependency = AsyncLocal<StorageDependency option>()
    let private current = AsyncLocal<Context option>()
    let listener = new DiagnosticListener("ClaimGrind.Storage.Failures")

    let within target =
        let previous = dependency.Value
        dependency.Value <- Some target

        { new IDisposable with
            member _.Dispose() = dependency.Value <- previous
        }

    let private target () =
        defaultArg dependency.Value StorageDependency.Register

    let private duration =
        ApplicationMetrics.meter.CreateHistogram<double>("claimgrind.storage.phase.duration", "s")

    let measured phase (work: unit -> Threading.Tasks.Task<'result>) =
        task {
            let start = Stopwatch.GetTimestamp()

            try
                return! work ()
            finally
                try
                    let mutable tags = TagList()
                    tags.Add("dependency", string (target ()))
                    tags.Add("phase", string phase)
                    duration.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, &tags)
                with _ ->
                    ()
        }

    let scope phase =
        let previous = current.Value

        current.Value <-
            Some
                {
                    Correlation = Guid.NewGuid()
                    Phase = phase
                    Entered = Stopwatch.GetTimestamp()
                    Reported = false
                }

        { new IDisposable with
            member _.Dispose() = current.Value <- previous
        }

    let phase value =
        current.Value
        |> Option.iter (fun context ->
            context.Phase <- value
            context.Entered <- Stopwatch.GetTimestamp())

    /// `once` reports a scope's first failure only; a cleanup failure is always reported.
    let private publishAfter once elapsed phase (error: exn) =
        // Observer failures must never affect business results or provider cleanup.
        try
            let context = current.Value

            if
                not once
                || phase = FailurePhase.Cleanup
                || not (context |> Option.exists _.Reported)
            then
                if once && phase <> FailurePhase.Cleanup then
                    context |> Option.iter (fun value -> value.Reported <- true)

                let methods =
                    if error :? NpgsqlException then
                        [||]
                    else
                        StackTrace(error, false).GetFrames()
                        |> Array.choose (fun frame ->
                            match frame.GetMethod() with
                            | null -> None
                            | method ->
                                match method.DeclaringType with
                                | null -> None
                                | owner when owner.Assembly = typeof<FailureDiagnostic>.Assembly ->
                                    match owner.FullName with
                                    | null -> None
                                    | name ->
                                        let value = name + "." + method.Name
                                        Some(value.Substring(0, min 160 value.Length))
                                | _ -> None)
                        |> Array.truncate 8

                let value =
                    {
                        Correlation =
                            current.Value
                            |> Option.map _.Correlation
                            |> Option.defaultWith Guid.NewGuid
                        RequestCorrelation = correlation.Value
                        Dependency = target ()
                        Phase = phase
                        Elapsed = elapsed
                        Classification =
                            match error with
                            | :? InstallationConfigurationException -> FailureClass.Installation
                            | :? OperatorFaultException -> FailureClass.Installation
                            | :? OperationCanceledException -> FailureClass.Cancelled
                            | :? TimeoutException -> FailureClass.Timeout
                            | :? NpgsqlException -> FailureClass.Provider
                            | :? IO.IOException -> FailureClass.InputOutput
                            | _ -> FailureClass.Internal
                        Methods = methods
                    }

                for observer in observers.Values do
                    try
                        observer value
                    with _ ->
                        ()

                listener.Write("Failure", value)
        with _ ->
            ()

    let private reportAfter elapsed phase error = publishAfter true elapsed phase error

    let reportAt phase error =
        let elapsed =
            current.Value
            |> Option.filter (fun context -> context.Phase = phase)
            |> Option.map (fun context -> Stopwatch.GetElapsedTime context.Entered)

        reportAfter elapsed phase error

    /// A failure in a wait the caller timed itself, outside any scope's phase. It is reported every
    /// time, whatever the scope it occurs in has reported: each such wait is its own failure.
    let reportTimed phase (elapsed: TimeSpan) error =
        publishAfter false (Some elapsed) phase error

    let report (error: exn) =
        match error with
        | :? MaintenanceRequiredException -> ()
        | :? OperatorFaultException as refusal when
            List.contains
                refusal.Fault
                [
                    OperatorFault.AccessEndRefused
                    OperatorFault.AlreadyInitialized
                    OperatorFault.AttachmentRepairRefused
                    OperatorFault.InitialOwnerInvalid
                    OperatorFault.MaintenanceConflict
                    OperatorFault.OwnerRecoveryIdentityReserved
                    OperatorFault.OwnerRecoveryNameRequired
                    OperatorFault.OwnerRecoveryRefused
                    OperatorFault.PersonNotFound
                    OperatorFault.StaleRecoveryPreparation
                    OperatorFault.TimeZoneInvalid
                ]
            ->
            ()
        | _ ->
            reportAt
                (current.Value |> Option.map _.Phase |> Option.defaultValue FailurePhase.Open)
                error

    /// Synchronous owner disposal follows the same bounded reporting policy as async cleanup.
    let cleanupSync dispose =
        let started = Stopwatch.GetTimestamp()

        try
            dispose ()
        with error ->
            reportAfter (Some(Stopwatch.GetElapsedTime started)) FailurePhase.Cleanup error

    /// Cleanup cannot overwrite either a confirmed result or the primary failure.
    let cleanup (dispose: unit -> Threading.Tasks.ValueTask) =
        task {
            let started = Stopwatch.GetTimestamp()

            try
                do! dispose ()
            with error ->
                reportAfter (Some(Stopwatch.GetElapsedTime started)) FailurePhase.Cleanup error
        }

/// Production hosts consume only sanitized values; no provider or exception crosses this seam.
/// Security events storage observes, delivered to subscribed adapters.
module internal SecurityEvents =
    let private observers =
        Collections.Concurrent.ConcurrentDictionary<Guid, SecurityObservation -> unit>()

    let subscribe observer =
        let key = Guid.NewGuid()
        observers[key] <- observer

        { new IDisposable with
            member _.Dispose() = observers.TryRemove key |> ignore
        }

    let private publish event count details =
        if count > 0 then
            let value =
                {
                    Event = event
                    Count = count
                    RequestCorrelation = FailureDiagnostics.correlation.Value
                    Details = details
                }

            for observer in observers.Values do
                try
                    observer value
                with _ ->
                    ()

    let report event count = publish event count []

    let private divergedPeople =
        Collections.Concurrent.ConcurrentDictionary<struct (Guid * Guid), unit>()

    /// The first time this process finds a person whose stored authority differs from accepted
    /// history; later finds of the same person are not repeated, so a tampered row cannot flood
    /// the log.
    let reportPersonDiverged (installation: Guid) (actor: Guid) =
        if divergedPeople.TryAdd(struct (installation, actor), ()) then
            publish SecurityEvent.PersonDiverged 1 [ SecurityEventDetail.Person actor ]

    /// One occurrence of an event with what it is about.
    let reportWith event details = publish event 1 details

    /// One observation for every accepted gap the witness lists, so a check reports once.
    let reportAcceptedGaps (gaps: AcceptedHistoryGap list) =
        publish
            SecurityEvent.HistoryGapAccepted
            gaps.Length
            (gaps |> List.map SecurityEventDetail.AcceptedGap)

    /// One observation for every anchor correction the witness lists, as for accepted gaps.
    let reportAnchorCorrections (corrections: AnchorCorrection list) =
        publish
            SecurityEvent.AnchorCorrected
            corrections.Length
            (corrections |> List.map SecurityEventDetail.AnchorCorrection)

    let reportWitnessRecovered duration refused =
        publish
            SecurityEvent.WitnessRecovered
            1
            [ SecurityEventDetail.WitnessOutage(duration, refused) ]

module internal StorageDiagnostics =
    let subscribe observer = FailureDiagnostics.subscribe observer

    let correlate id =
        let previous = FailureDiagnostics.correlation.Value
        FailureDiagnostics.correlation.Value <- Some id

        { new IDisposable with
            member _.Dispose() =
                FailureDiagnostics.correlation.Value <- previous
        }
