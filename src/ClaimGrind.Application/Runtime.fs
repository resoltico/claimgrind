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
    /// Whether an owner or a recorded divergence paused the register; None while it is open.
    abstract Mode: CancellationToken -> System.Threading.Tasks.Task<ReadinessReason option>
    /// The installation's keyed tag for a principal, for attributing requests in logs.
    abstract PrincipalTag: PrincipalKey -> string
    /// The keyed tag under which sessions keep the provider's name for its own session.
    abstract ProviderSessionTag: issuer: Uri * name: string -> string
    /// Encrypts and opens the web key ring at rest under the installation data key.
    abstract SealKeyRing: byte array -> byte array
    abstract OpenKeyRing: byte array -> byte array

/// Continuous verification as the SELECT-only auditor login, with the runtime's installation
/// and keys. A divergence is recorded and pauses the register.
type IAuditor =
    inherit IDisposable
    abstract Check: AuditCheck * DateTimeOffset * CancellationToken -> Task<AuditOutcome>
    /// The authority check before the writer accepts requests; when it passes, also reports
    /// every restore the recovery witness accepted under a recorded gap.
    abstract Startup: DateTimeOffset * CancellationToken -> Task<AuditOutcome>
    /// The last full verification recorded as completed, for scheduling the next one.
    abstract LastFull: CancellationToken -> Task<FullAuditRecord>

type private RuntimeResource
    (
        source: NpgsqlDataSource,
        installation: Installation,
        cipher: InstallationCipher,
        signer: LedgerSigningKey,
        calendar: IBusinessCalendar,
        civilTime: BusinessTime.Zone,
        witness: (RecoveryWitness * WitnessPrimary) option
    ) =

    let anchor =
        witness
        |> Option.map (fun (store, admitted) ->
            LedgerAnchor(
                store,
                admitted,
                fun token ->
                    DatabaseSession.read source token (fun connection ->
                        WitnessPrimary.read connection token)
            ))

    member _.Store =
        LedgerStore(
            source,
            installation,
            cipher,
            signer,
            Transactions.timeouts,
            ?witness = witness,
            ?anchor = anchor
        )
        :> IStore

    member _.Installation = installation
    member _.Cipher = cipher
    member _.Source = source
    member _.Witness = witness
    member _.Signer = signer

    member _.Anchor = anchor

    /// An actor request is admitted by a flight that confirms the primary active and anchors the
    /// ledger head after the request arrived; an observation only checks the primary.
    member _.WitnessAdmission observation token =
        match witness, anchor with
        | Some(store, primary), _ when observation -> store.Observe(primary, token)
        | _, Some anchor -> anchor.Fresh token
        | _ -> Task.FromResult WitnessAdmission.Active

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
                DigestDispatch.run
                    source
                    installation
                    cipher
                    signer
                    civilTime
                    time
                    recovery
                    send
                    record
                    token
            | None ->
                task {
                    do! DigestStorage.reconcile source installation token
                    return! DigestStorage.summary source installation token
                }

        member _.Sessions = SessionStore(source, installation) :> ISessionStore
        member _.Installation = installation
        member _.PrincipalTag principal = cipher.PrincipalTag principal
        member _.ProviderSessionTag(issuer, name) = cipher.ProviderSessionTag(issuer, name)
        member _.SealKeyRing plain = cipher.SealKeyRing plain
        member _.OpenKeyRing envelope = cipher.OpenKeyRing envelope

        member _.Mode token =
            DatabaseSession.read source token (fun connection ->
                task {
                    let! rows =
                        DatabaseSession.rows
                            connection
                            "SELECT paused,diverged FROM claimgrind.register_mode()"
                            [||]
                            token

                    let row = List.exactlyOne rows

                    return
                        match
                            DatabaseSession.value<bool> 0 row, DatabaseSession.value<bool> 1 row
                        with
                        | true, true -> Some ReadinessReason.RegisterDiverged
                        | true, false -> Some ReadinessReason.RegisterPaused
                        | false, _ -> None
                })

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

type private AuditorResource(source: NpgsqlDataSource, runtime: RuntimeResource) =
    interface IAuditor with
        member _.Check(check, observedAt, token) =
            task {
                let mutable verifiedHead = None

                let! result =
                    match check with
                    | AuditCheck.Authority ->
                        task {
                            let! people =
                                ContinuousVerification.authority
                                    source
                                    runtime.Installation
                                    runtime.Cipher
                                    observedAt
                                    token

                            match people, runtime.Witness with
                            | Error found, _ -> return Error(found, None)
                            | Ok(), None -> return Ok()
                            | Ok(), Some(witness, admitted) ->
                                return!
                                    ContinuousVerification.anchor
                                        source
                                        runtime.Source
                                        runtime.Installation
                                        runtime.Cipher.Ledger
                                        witness
                                        admitted
                                        observedAt
                                        token
                        }
                    | AuditCheck.Full ->
                        task {
                            let! verified =
                                Verification.verifyAdmitted
                                    source
                                    runtime.Installation
                                    runtime.Cipher
                                    (runtime.Witness
                                     |> Option.map (fun (witness, _) -> witness.Source))
                                    observedAt
                                    token

                            return
                                match verified with
                                | VerificationResult.Verified(position, notices) ->
                                    verifiedHead <- Some position

                                    notices
                                    |> List.choose (function
                                        | VerificationNotice.HistoryGapAccepted gap -> Some gap
                                        | VerificationNotice.AnchorCorrected _ -> None)
                                    |> SecurityEvents.reportAcceptedGaps

                                    notices
                                    |> List.choose (function
                                        | VerificationNotice.AnchorCorrected correction ->
                                            Some correction
                                        | VerificationNotice.HistoryGapAccepted _ -> None)
                                    |> SecurityEvents.reportAnchorCorrections

                                    Ok()
                                | VerificationResult.Diverged found -> Error(found, None)
                        }

                let! outcome =
                    match result with
                    | Ok() -> Task.FromResult AuditOutcome.Passed
                    | Error(found, breach) ->
                        task {
                            let! generation = ContinuousVerification.record source check found token
                            return AuditOutcome.Diverged(found, breach, generation)
                        }

                // A full verification that reached an outcome, passed or diverged, has run; the
                // schedule counts from its observation.
                if check = AuditCheck.Full then
                    do!
                        ContinuousVerification.recordFull
                            source
                            runtime.Installation
                            runtime.Signer
                            observedAt
                            verifiedHead
                            (match result with
                             | Ok() -> None
                             | Error(found, _) -> Some found.Finding)
                            token

                return outcome
            }

        member this.Startup(observedAt, token) =
            task {
                let! outcome = (this :> IAuditor).Check(AuditCheck.Authority, observedAt, token)

                match outcome, runtime.Witness with
                | AuditOutcome.Passed, Some(witness, _) ->
                    let! gaps =
                        DisclosureTrailVerification.acceptedGaps
                            witness.Source
                            runtime.Installation.InstallationId
                            token

                    SecurityEvents.reportAcceptedGaps gaps

                    let! corrections =
                        DisclosureTrailVerification.anchorCorrections
                            witness.Source
                            runtime.Installation.InstallationId
                            token

                    SecurityEvents.reportAnchorCorrections corrections
                | _ -> ()

                return outcome
            }

        member _.LastFull token =
            ContinuousVerification.lastFull source runtime.Installation runtime.Cipher.Ledger token

    interface IDisposable with
        member _.Dispose() = source.Dispose()

module Runtime =
    let correlate correlation =
        StorageDiagnostics.correlate correlation

    let subscribeFailures observer = StorageDiagnostics.subscribe observer
    let subscribeSecurityEvents observer = SecurityEvents.subscribe observer
    /// One occurrence of an event an adapter observes, such as its own configuration's.
    let reportSecurityEvent event = SecurityEvents.report event 1
    /// One occurrence of an event an adapter observes, with what it is about.
    let reportSecurityEventWith event details = SecurityEvents.reportWith event details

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

    /// Protected work, one observation and one ledger-anchor flight.
    let minimumWitnessPoolCapacity = RecoveryWitness.WorkloadCapacity + 2

    /// The longest a witness observation can take to report failure, with a margin so the witness's
    /// own budgets, not the observer's, decide it.
    let witnessObservationBudget =
        RecoveryWitness.OpenBudget
        + RecoveryWitness.CallBudget
        + TimeSpan.FromSeconds 1.

    let internal store (runtime: IRuntime) = (runtime :?> RuntimeResource).Store

    let witnessAdmission (runtime: IRuntime) token =
        (runtime :?> RuntimeResource).WitnessAdmission false token

    let observeWitness (runtime: IRuntime) token =
        (runtime :?> RuntimeResource).WitnessAdmission true token

    let service (runtime: IRuntime) requesterResolved productVersion principal =
        Service.create
            requesterResolved
            productVersion
            runtime.Installation.InstallationId
            (store runtime)
            runtime.Calendar
            principal

    let private openConfigured
        (connectionString: string)
        (witnessConnection: string option)
        masterKey
        (ledgerKey: LedgerSigningKey)
        cancellationToken
        =
        task {
            let mutable owned: NpgsqlDataSource option = None
            let mutable ownedWitness: RecoveryWitness option = None

            try
                let source = InstallationCheck.requestSource connectionString
                owned <- Some source

                let! installation, cipher, calendar, rules =
                    InstallationCheck.openRuntimeWithCalendar source masterKey cancellationToken

                if cipher.Ledger.PublicKey <> ledgerKey.PublicKey then
                    raise (OperatorFaultException OperatorFault.LedgerKeyMismatch)

                try
                    let! witness =
                        task {
                            match witnessConnection with
                            | None -> return None
                            | Some connection ->
                                let settings = NpgsqlConnectionStringBuilder connection
                                InstallationCheck.transport settings

                                RecoveryWitness.Bound settings

                                let! primary =
                                    DatabaseSession.read source cancellationToken (fun conn ->
                                        WitnessPrimary.read conn cancellationToken)

                                let target = InstallationCheck.dataSource settings.ConnectionString

                                let witness =
                                    new RecoveryWitness(
                                        target,
                                        installation.InstallationId,
                                        ledgerKey
                                    )

                                ownedWitness <- Some witness

                                // The first witness connection: a failure here is the witness's.
                                do!
                                    task {
                                        use _dependency =
                                            FailureDiagnostics.within StorageDependency.Witness

                                        do!
                                            DatabaseSession.read
                                                target
                                                cancellationToken
                                                (fun connection ->
                                                    WitnessCluster.requireIndependent
                                                        primary.SystemId
                                                        connection
                                                        cancellationToken)
                                    }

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
                                ledgerKey,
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
                            | OperatorFault.LedgerKeyMismatch -> RuntimeOpenFault.LedgerKeyMismatch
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
                        | error when InstallationCheck.handshakeRefused error ->
                            RuntimeOpenFault.InvalidTransport
                        | _ -> RuntimeOpenFault.Unavailable
                    )
        }

    let openConnection connection masterKey ledgerKey token =
        openConfigured connection None masterKey ledgerKey token

    let openWitnessedConnection connection witness masterKey ledgerKey token =
        openConfigured connection (Some witness) masterKey ledgerKey token

    /// Opens continuous verification for an admitted runtime. The login must read the register
    /// without owning or administering it, and must reach the installation the runtime admitted.
    let openAuditor (runtime: IRuntime) (connectionString: string) (token: CancellationToken) =
        task {
            let resource = runtime :?> RuntimeResource
            let mutable owned: NpgsqlDataSource option = None

            try
                InstallationCheck.transport (NpgsqlConnectionStringBuilder connectionString)
                let source = InstallationCheck.dataSource connectionString
                owned <- Some source

                do!
                    DatabaseSession.read source token (fun connection ->
                        task {
                            do! AdministrationAdmission.verifier connection token
                            let! stored = Baseline.require connection token

                            if stored.InstallationId <> resource.Installation.InstallationId then
                                raise (OperatorFaultException OperatorFault.SchemaMismatch)
                        })

                return Ok(new AuditorResource(source, resource) :> IAuditor)
            with error ->
                match owned with
                | Some source -> do! FailureDiagnostics.cleanup source.DisposeAsync
                | None -> ()

                return
                    Error(
                        match error with
                        | InstallationRefusal fault -> fault
                        | :? OperatorFaultException as fault ->
                            match fault.Fault with
                            | OperatorFault.PermissionDenied -> RuntimeOpenFault.UnsafeRole
                            | OperatorFault.UnsupportedServer -> RuntimeOpenFault.UnsupportedServer
                            | OperatorFault.UnsupportedDatabase ->
                                RuntimeOpenFault.UnsupportedDatabase
                            | _ -> RuntimeOpenFault.SchemaMismatch
                        | :? OperationCanceledException -> RuntimeOpenFault.Cancelled
                        | :? PostgresException as error when
                            error.SqlState.StartsWith("42", StringComparison.Ordinal)
                            ->
                            RuntimeOpenFault.UnsafeRole
                        | :? ArgumentException -> RuntimeOpenFault.InvalidTransport
                        | error when InstallationCheck.handshakeRefused error ->
                            RuntimeOpenFault.InvalidTransport
                        | _ -> RuntimeOpenFault.Unavailable
                    )
        }
