namespace ClaimGrind.Server.Composition

open ClaimGrind.Domain

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Threading.Tasks
open System.Threading
open ClaimGrind.Application
open ClaimGrind.Server
open ClaimGrind.Application.Contracts

[<RequireQualifiedAccess>]
type internal ActorAdmissionFailure =
    | Stopping
    | WitnessUnavailable
    | RegisterUnavailable
    | WitnessInactive

/// A case-work host receives actor-bound operations and a bounded shutdown operation.
type internal IRuntime =
    inherit IDisposable

    /// The observer receives the requester's actor whenever the core resolves it; it has no default.
    abstract WithActor:
        PrincipalKey * (ActorId -> unit) * CancellationToken * (ServiceContext -> Task<'Value>) ->
            Task<Result<'Value, ActorAdmissionFailure>>

    abstract PrincipalTag: PrincipalKey -> string
    abstract ProviderSessionTag: issuer: Uri * name: string -> string
    abstract SealKeyRing: byte array -> byte array
    abstract OpenKeyRing: byte array -> byte array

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
    /// None while the register is available and open; otherwise why it is not.
    abstract Register: CancellationToken -> Task<ReadinessReason option>
    /// None while the recovery witness holds this primary as its active one; otherwise why not.
    abstract Recovery: CancellationToken -> Task<ReadinessReason option>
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

    let signOuts =
        AdmissionLease.limiter
            AdmissionPolicy.providerSignOuts
            AdmissionPolicy.queuedProviderSignOuts

    let gate =
        RuntimeLeases(fun () ->
            try
                (capacity :> IDisposable).Dispose()
                (signOuts :> IDisposable).Dispose()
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

    /// The provider does not repeat a message, so a proven one waits for its turn, apart from sign-ins
    /// and requests.
    let signOutAction (token: CancellationToken) action =
        task {
            match gate.Acquire() with
            | None -> return raise (RuntimeStoppingException())
            | Some lease ->
                use _lease = lease

                let! admitted =
                    task {
                        use _wait = AdmissionLease.observeWait AdmissionGate.ProviderSignOut
                        use waiting = CancellationTokenSource.CreateLinkedTokenSource token
                        waiting.CancelAfter AdmissionPolicy.providerSignOutWait

                        try
                            return! signOuts.AcquireAsync(1, waiting.Token)
                        with :? OperationCanceledException when not token.IsCancellationRequested ->
                            return raise (AdmissionRejectedException())
                    }

                use admission = admitted

                if not admission.IsAcquired then
                    return raise (AdmissionRejectedException())
                else
                    use _active = AdmissionLease.observeWork AdmissionGate.ProviderSignOut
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

            member _.Retrieve(key, idleFor, token) =
                sessionAction (fun store -> store.Retrieve(key, idleFor, token))

            member _.Renew(key, principal, payload, validateExisting, token) =
                sessionAction (fun store ->
                    store.Renew(key, principal, payload, validateExisting, token))

            member _.Remove(key, reason, token) =
                sessionAction (fun store -> store.Remove(key, reason, token))

            member _.EndFromProvider(signOut, token) =
                signOutAction token (fun store -> store.EndFromProvider(signOut, token))
        }

    member _.Storage = storage
    member _.Gate = gate

    interface IRuntime with
        member _.WithActor(principal, requester, cancellation, action) =
            task {
                match gate.Acquire() with
                | None -> return Error ActorAdmissionFailure.Stopping
                | Some lease ->
                    use _lease = lease

                    let! witness =
                        ClaimGrind.Application.Runtime.witnessAdmission storage cancellation

                    match witness with
                    | Storage.WitnessAdmission.Unavailable ->
                        return Error ActorAdmissionFailure.WitnessUnavailable
                    | Storage.WitnessAdmission.RegisterUnavailable ->
                        return Error ActorAdmissionFailure.RegisterUnavailable
                    | Storage.WitnessAdmission.Inactive ->
                        return Error ActorAdmissionFailure.WitnessInactive
                    | Storage.WitnessAdmission.Active ->
                        let forActor =
                            ClaimGrind.Application.Runtime.service
                                storage
                                requester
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

        member _.PrincipalTag principal = storage.PrincipalTag principal

        member _.ProviderSessionTag(issuer, name) =
            storage.ProviderSessionTag(issuer, name)

        member _.SealKeyRing plain = storage.SealKeyRing plain
        member _.OpenKeyRing envelope = storage.OpenKeyRing envelope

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

        member _.Register token =
            task {
                match gate.Acquire() with
                | None -> return Some ReadinessReason.Stopping
                | Some lease ->
                    use _lease = lease
                    let! ready = storage.Ready token

                    if ready then
                        return! storage.Mode token
                    else
                        return Some ReadinessReason.RegisterUnavailable
            }

        member _.Recovery token =
            task {
                match gate.Acquire() with
                | None -> return Some ReadinessReason.Stopping
                | Some lease ->
                    use _lease = lease
                    let! witness = ClaimGrind.Application.Runtime.observeWitness storage token

                    return
                        match witness with
                        | Storage.WitnessAdmission.Active -> None
                        | Storage.WitnessAdmission.Inactive -> Some ReadinessReason.WitnessInactive
                        | Storage.WitnessAdmission.Unavailable ->
                            Some ReadinessReason.WitnessUnavailable
                        | Storage.WitnessAdmission.RegisterUnavailable ->
                            Some ReadinessReason.RegisterUnavailable
            }

        member _.Accepting = gate.IsOpen
        member _.BeginStop() = gate.Stop() |> ignore
        member _.Shutdown bound = gate.Shutdown bound
        member _.Dispose() = gate.Stop() |> ignore

/// Continuous verification for the writer. Each check holds a runtime lease, so it never runs
/// on keys the runtime has already released.
type internal Auditor(auditor: ClaimGrind.Application.IAuditor, gate: RuntimeLeases) =
    member _.Check
        (check: ClaimGrind.Application.Contracts.AuditCheck)
        (observedAt: DateTimeOffset)
        (token: CancellationToken)
        =
        task {
            match gate.Acquire() with
            | None -> return raise (OperationCanceledException "The runtime is stopping.")
            | Some lease ->
                use _lease = lease
                return! auditor.Check(check, observedAt, token)
        }

    member _.Startup (observedAt: DateTimeOffset) (token: CancellationToken) =
        task {
            match gate.Acquire() with
            | None -> return raise (OperationCanceledException "The runtime is stopping.")
            | Some lease ->
                use _lease = lease
                return! auditor.Startup(observedAt, token)
        }

    member _.LastFull(token: CancellationToken) =
        task {
            match gate.Acquire() with
            | None -> return raise (OperationCanceledException "The runtime is stopping.")
            | Some lease ->
                use _lease = lease
                return! auditor.LastFull token
        }

    interface IDisposable with
        member _.Dispose() = auditor.Dispose()

module internal Runtime =
    /// Opens continuous verification with the SELECT-only auditor login.
    let openAuditor (runtime: IRuntime) connection token =
        task {
            let resource = runtime :?> RuntimeResource

            let! opened =
                ClaimGrind.Application.Runtime.openAuditor resource.Storage connection token

            return opened |> Result.map (fun auditor -> new Auditor(auditor, resource.Gate))
        }

    let private openStorage operation =
        task {
            let! opened = operation

            match opened with
            | Error error -> return Error error
            | Ok storage -> return Ok(new RuntimeResource(storage) :> IRuntime)
        }

    let openConnection connection masterKey ledgerKey token =
        ClaimGrind.Application.Runtime.openConnection connection masterKey ledgerKey token
        |> openStorage

    let openWitnessedConnection connection witness masterKey ledgerKey token =
        ClaimGrind.Application.Runtime.openWitnessedConnection
            connection
            witness
            masterKey
            ledgerKey
            token
        |> openStorage
