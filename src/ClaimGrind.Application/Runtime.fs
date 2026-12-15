namespace ClaimGrind.Application

open ClaimGrind.Application.Verification

open ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

open System
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Application
open Npgsql

/// The admitted runtime owns storage lifetime without exposing provider types.
type IRuntime =
    inherit IDisposable
    abstract Housekeep: CancellationToken -> Task<HousekeepingReport>
    abstract Calendar: IBusinessCalendar

    abstract RunDigests:
        TimeOnly *
        (Released<EmailAddress * Map<DigestCountKind, int64>>
            -> CancellationToken
            -> Task<DigestRelayResult>) *
        (DigestOutcome -> unit) *
        CancellationToken ->
            Task<DigestRunSummary>

    abstract Sessions: ISessionStore
    abstract Installation: Installation
    abstract Ready: CancellationToken -> System.Threading.Tasks.Task<bool>

type private RuntimeResource
    (
        source: NpgsqlDataSource,
        installation: Installation,
        cipher: InstallationCipher,
        calendar: IBusinessCalendar,
        civilTime: BusinessTime.Zone,
        witness: (RecoveryWitness * WitnessPrimary) option
    ) =

    member _.Store =
        LedgerStore(source, installation, cipher, Transactions.timeouts, ?witness = witness)
        :> IStore

    member _.WitnessAdmission observation token =
        match witness with
        | Some(store, primary) ->
            if observation then
                store.Observe(primary, token)
            else
                store.Admission(primary, token)
        | None -> Task.FromResult WitnessAdmission.Active

    interface IRuntime with
        member _.Calendar = calendar

        member _.Housekeep token =
            task {
                do!
                    Transactions.settleCredentials
                        source
                        Transactions.timeouts
                        (Baseline.requireExpected installation)
                        token

                return!
                    Housekeeping.prune
                        source
                        installation
                        Housekeeping.DefaultBatch
                        calendar.DateAt
                        token
            }

        member _.RunDigests(time, send, record, token) =
            match witness with
            | Some recovery ->
                DigestDispatch.run source installation civilTime time recovery send record token
            | None ->
                task {
                    do! DigestStorage.reconcile source installation token
                    return! DigestStorage.summary source installation token
                }

        member _.Sessions = SessionStore(source, installation) :> ISessionStore
        member _.Installation = installation

        member _.Ready token =
            task {
                try
                    return!
                        DatabaseSession.read source token (fun connection ->
                            task {
                                let! _ =
                                    Transactions.configure connection Transactions.timeouts token

                                do! Baseline.requireExpected installation connection token

                                return!
                                    Baseline.currentEncryptionGeneration
                                        connection
                                        cipher.Generation
                                        token
                            })
                with _ ->
                    return false
            }

        member _.Dispose() =
            try
                try
                    source.Dispose()
                with error ->
                    FailureDiagnostics.reportAt FailurePhase.Cleanup error
                    reraise ()
            finally
                try
                    (cipher :> IDisposable).Dispose()
                finally
                    witness |> Option.iter (fun (store, _) -> (store :> IDisposable).Dispose())

[<RequireQualifiedAccess>]
type RuntimePoolRefusal =
    | InvalidConnectionString
    | PoolingDisabled

module Runtime =
    let correlate correlation =
        StorageDiagnostics.correlate correlation

    let subscribeFailures observer = StorageDiagnostics.subscribe observer

    /// Read the configured pool without opening a connection or choosing a workload size.
    let connectionPoolCapacity (connectionString: string) =
        try
            let settings = NpgsqlConnectionStringBuilder connectionString

            if settings.Pooling then
                Ok settings.MaxPoolSize
            else
                Error RuntimePoolRefusal.PoolingDisabled
        with :? ArgumentException ->
            Error RuntimePoolRefusal.InvalidConnectionString

    let sessionDiagnostics () =
        FailureDiagnostics.within StorageDependency.Sessions

    let isSessionStoreUnavailable (error: exn) =
        match error with
        | :? PostgresException as postgres when
            postgres.SqlState = PostgresErrorCodes.QueryCanceled
            || postgres.SqlState = PostgresErrorCodes.LockNotAvailable
            ->
            true
        | :? NpgsqlException as provider -> provider.IsTransient
        | :? TimeoutException
        | :? IO.IOException -> true
        | _ -> false

    let minimumWitnessPoolCapacity = RecoveryWitness.WorkloadCapacity + 1

    let internal store (runtime: IRuntime) = (runtime :?> RuntimeResource).Store

    let witnessAdmission (runtime: IRuntime) token =
        (runtime :?> RuntimeResource).WitnessAdmission false token

    let observeWitness (runtime: IRuntime) token =
        (runtime :?> RuntimeResource).WitnessAdmission true token

    let service (runtime: IRuntime) productVersion principal =
        Service.create
            productVersion
            runtime.Installation.InstallationId
            (store runtime)
            runtime.Calendar
            principal

    let private openConfigured
        (connectionString: string)
        (witnessConnection: string option)
        masterKey
        cancellationToken
        =
        task {
            let mutable owned: NpgsqlDataSource option = None
            let mutable ownedWitness: RecoveryWitness option = None

            try
                let source = InstallationCheck.dataSource connectionString
                owned <- Some source

                let! installation, cipher, calendar, rules =
                    InstallationCheck.openRuntimeWithCalendar source masterKey cancellationToken

                try
                    let! witness =
                        task {
                            match witnessConnection with
                            | None -> return None
                            | Some connection ->
                                let settings = NpgsqlConnectionStringBuilder connection
                                InstallationCheck.transport settings

                                settings.CancellationTimeout <- 500

                                let! primary =
                                    DatabaseSession.read source cancellationToken (fun conn ->
                                        WitnessPrimary.read conn cancellationToken)

                                let target = InstallationCheck.dataSource settings.ConnectionString

                                let witness =
                                    new RecoveryWitness(target, installation.InstallationId)

                                ownedWitness <- Some witness

                                do!
                                    DatabaseSession.read target cancellationToken (fun connection ->
                                        WitnessCluster.requireIndependent
                                            primary.SystemId
                                            connection
                                            cancellationToken)

                                return Some(witness, primary)
                        }

                    do!
                        Transactions.settleCredentials
                            source
                            Transactions.timeouts
                            (Baseline.requireExpected installation)
                            cancellationToken

                    return
                        Ok(
                            new RuntimeResource(
                                source,
                                installation,
                                cipher,
                                calendar,
                                rules,
                                witness
                            )
                            :> IRuntime
                        )
                with error ->
                    (cipher :> IDisposable).Dispose()
                    return raise error
            with error ->
                match ownedWitness with
                | Some witness ->
                    do!
                        FailureDiagnostics.cleanup (fun () ->
                            (witness :> IDisposable).Dispose()
                            ValueTask())
                | None -> ()

                match owned with
                | Some source -> do! FailureDiagnostics.cleanup source.DisposeAsync
                | None -> ()

                return
                    Error(
                        match error with
                        | InstallationRefusal fault -> fault
                        | :? OperatorFaultException as fault ->
                            match fault.Fault with
                            | OperatorFault.SchemaMismatch
                            | OperatorFault.FormatMismatch -> RuntimeOpenFault.SchemaMismatch
                            | OperatorFault.WitnessMismatch -> RuntimeOpenFault.WitnessMismatch
                            | OperatorFault.DataKeyInvalid -> RuntimeOpenFault.DataKeyInvalid
                            | OperatorFault.UnsupportedServer -> RuntimeOpenFault.UnsupportedServer
                            | OperatorFault.UnsupportedDatabase ->
                                RuntimeOpenFault.UnsupportedDatabase
                            | _ -> RuntimeOpenFault.InstallationInvalid
                        | :? InstallationConfigurationException
                        | :? RecordCorruptException -> RuntimeOpenFault.InstallationInvalid
                        | :? OperationCanceledException -> RuntimeOpenFault.Cancelled
                        | :? PostgresException as error when
                            error.SqlState.StartsWith("42", StringComparison.Ordinal)
                            ->
                            RuntimeOpenFault.SchemaMismatch
                        | :? InvalidOperationException -> RuntimeOpenFault.SchemaMismatch
                        | :? ArgumentException -> RuntimeOpenFault.InvalidTransport
                        | _ -> RuntimeOpenFault.Unavailable
                    )
        }

    let openConnection connection masterKey token =
        openConfigured connection None masterKey token

    let openWitnessedConnection connection witness masterKey token =
        openConfigured connection (Some witness) masterKey token
