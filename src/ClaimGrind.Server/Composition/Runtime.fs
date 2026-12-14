namespace ClaimGrind.Server.Composition

open ClaimGrind.Domain

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Threading.Tasks
open System.Threading
open ClaimGrind.Application
open ClaimGrind.Server

[<RequireQualifiedAccess>]
type internal ActorAdmissionFailure =
    | Stopping
    | WitnessBusy
    | WitnessUnavailable
    | WitnessInactive

/// A case-work host receives actor-bound operations and a bounded shutdown operation.
type internal IRuntime =
    inherit IDisposable

    abstract WithActor:
        PrincipalKey * CancellationToken * (ServiceContext -> Task<'Value>) ->
            Task<Result<'Value, ActorAdmissionFailure>>

    abstract Housekeep: CancellationToken -> Task<ClaimGrind.Application.HousekeepingReport>
    abstract Sessions: ClaimGrind.Application.ISessionStore

    abstract RunDigests:
        TimeOnly *
        (Released<EmailAddress * Map<DigestCountKind, int64>>
            -> CancellationToken
            -> Task<DigestRelayResult>) *
        (DigestOutcome -> unit) *
        CancellationToken ->
            Task<DigestRunSummary>

    abstract InstallationId: Guid
    abstract BusinessTimeZone: string
    abstract Ready: CancellationToken -> Task<bool>
    abstract RecoveryReady: CancellationToken -> Task<bool>
    abstract Accepting: bool
    abstract BeginStop: unit -> unit
    abstract Shutdown: TimeSpan -> Task<ShutdownOutcome>

module internal ActorAccess =
    let run (gate: RuntimeLeases) forActor principal action =
        task {
            match gate.Acquire() with
            | None -> return Error ActorAdmissionFailure.Stopping
            | Some lease ->
                use _lease = lease
                let! result = action (forActor principal)
                return Ok result
        }

type private RuntimeResource(storage: ClaimGrind.Application.IRuntime) =
    let calendar = storage.Calendar
    let capacity = AdmissionLease.limiter AdmissionPolicy.sessions 0

    let gate =
        RuntimeLeases(fun () ->
            try
                (capacity :> IDisposable).Dispose()
            finally
                storage.Dispose())

    let sessionAction action =
        task {
            match gate.Acquire() with
            | None -> return raise (RuntimeStoppingException())
            | Some lease ->
                use _lease = lease

                use admission =
                    use _wait = AdmissionLease.observeWait AdmissionGate.SessionStore
                    capacity.AttemptAcquire 1

                if not admission.IsAcquired then
                    return raise (AdmissionRejectedException())
                else
                    use _active = AdmissionLease.observeWork AdmissionGate.SessionStore
                    use _dependency = ClaimGrind.Application.Runtime.sessionDiagnostics ()
                    return! action storage.Sessions
        }

    let sessions =
        { new ClaimGrind.Application.ISessionStore with
            member _.StartFlow token =
                sessionAction (fun store -> store.StartFlow token)

            member _.Create(principal, login, protect, expiry, idle, absolute, token) =
                sessionAction (fun store ->
                    store.Create(principal, login, protect, expiry, idle, absolute, token))

            member _.Retrieve(key, token) =
                sessionAction (fun store -> store.Retrieve(key, token))

            member _.Renew(key, principal, payload, validateExisting, token) =
                sessionAction (fun store ->
                    store.Renew(key, principal, payload, validateExisting, token))

            member _.Remove(key, reason, token) =
                sessionAction (fun store -> store.Remove(key, reason, token))
        }

    interface IRuntime with
        member _.WithActor(principal, cancellation, action) =
            task {
                match gate.Acquire() with
                | None -> return Error ActorAdmissionFailure.Stopping
                | Some lease ->
                    use _lease = lease

                    let! witness =
                        ClaimGrind.Application.Runtime.witnessAdmission storage cancellation

                    match witness with
                    | Storage.WitnessAdmission.Busy ->
                        return Error ActorAdmissionFailure.WitnessBusy
                    | Storage.WitnessAdmission.Unavailable ->
                        return Error ActorAdmissionFailure.WitnessUnavailable
                    | Storage.WitnessAdmission.Inactive ->
                        return Error ActorAdmissionFailure.WitnessInactive
                    | Storage.WitnessAdmission.Active ->
                        let forActor =
                            ClaimGrind.Application.Runtime.service
                                storage
                                BuildIdentity.current.Version

                        return!
                            ActorAccess.run gate forActor principal (fun core ->
                                cancellation.ThrowIfCancellationRequested()
                                action core)
            }

        member _.Housekeep token =
            task {
                match gate.Acquire() with
                | None -> return raise (OperationCanceledException(token))
                | Some lease ->
                    use _lease = lease
                    return! storage.Housekeep token
            }

        member _.RunDigests(time, send, record, token) =
            task {
                match gate.Acquire() with
                | None -> return raise (OperationCanceledException(token))
                | Some lease ->
                    use _lease = lease
                    return! storage.RunDigests(time, send, record, token)
            }

        member _.Sessions = sessions

        member _.InstallationId = storage.Installation.InstallationId

        member _.BusinessTimeZone = calendar.TimeZoneId

        member _.Ready token =
            task {
                match gate.Acquire() with
                | None -> return false
                | Some lease ->
                    use _lease = lease
                    return! storage.Ready token
            }

        member _.RecoveryReady token =
            task {
                match gate.Acquire() with
                | None -> return false
                | Some lease ->
                    use _lease = lease
                    let! witness = ClaimGrind.Application.Runtime.observeWitness storage token
                    return witness = Storage.WitnessAdmission.Active
            }

        member _.Accepting = gate.IsOpen
        member _.BeginStop() = gate.Stop() |> ignore
        member _.Shutdown bound = gate.Shutdown bound
        member _.Dispose() = gate.Stop() |> ignore

module internal Runtime =
    let private openStorage operation =
        task {
            let! opened = operation

            match opened with
            | Error error -> return Error error
            | Ok storage -> return Ok(new RuntimeResource(storage) :> IRuntime)
        }

    let openConnection connection masterKey token =
        ClaimGrind.Application.Runtime.openConnection connection masterKey token
        |> openStorage

    let openWitnessedConnection connection witness masterKey token =
        ClaimGrind.Application.Runtime.openWitnessedConnection connection witness masterKey token
        |> openStorage
