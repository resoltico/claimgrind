namespace ClaimGrind.Application.Administration

open System
open System.Threading
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Verification

[<RequireQualifiedAccess>]
type InitializationResult =
    | Initialized of Installation
    | ExistingInstallation of Installation

module internal LedgerAdministration =
    let verify source masterKey expected witness observedAt cancellationToken =
        Verification.verify source masterKey expected witness observedAt cancellationToken

    let head source masterKey cancellationToken =
        DatabaseSession.read source cancellationToken (fun connection ->
            task {
                do! AdministrationAdmission.require connection cancellationToken
                let! installation = Baseline.require connection cancellationToken

                use! _cipher =
                    Baseline.loadCipher
                        connection
                        installation.InstallationId
                        masterKey
                        cancellationToken

                return!
                    CheckpointEvidence.read
                        connection
                        installation.InstallationId
                        cancellationToken
            })

    let initialize
        source
        masterKey
        (ledgerKey: LedgerSigningKey)
        productVersion
        timeZone
        (owner: InitialOwner)
        initialized
        existing
        token
        =
        if not (PrincipalKey.isHuman owner.Principal) then
            raise (OperatorFaultException OperatorFault.InitialOwnerInvalid)

        match
            ActorProfile.parse owner.Profile,
            ClaimGrind.Domain.Tasks.Registry.validateInitialOwnerRoles owner.Roles
        with
        | Ok _, Ok _ -> ()
        | _ -> raise (OperatorFaultException OperatorFault.InitialOwnerInvalid)

        Baseline.initializeWith
            source
            masterKey
            ledgerKey
            timeZone
            (fun connection (installation: Installation) cipher zone ->
                task {
                    let! _ = Transactions.configure connection Transactions.timeouts token
                    let! head, observed = Transactions.head connection token

                    let store =
                        LedgerStore(source, installation, cipher, ledgerKey, Transactions.timeouts)
                        :> IStore

                    let calendar =
                        BusinessCalendar.calendar
                            installation.BusinessTimeZone
                            (BusinessCalendar.civilTime zone)

                    let services =
                        Service.create
                            // Administration serves an operator, not a request; the ledger records who ran it.
                            ignore
                            productVersion
                            installation.InstallationId
                            store
                            calendar
                            owner.Principal

                    let tx =
                        LedgerStore.InTransaction(
                            connection,
                            installation,
                            cipher,
                            ledgerKey,
                            head,
                            observed,
                            token,
                            ignore
                        )

                    let! result =
                        Service.provisionOwnerInTransaction
                            services
                            tx
                            (Transactions.operationId observed)
                            owner.Profile
                            owner.Roles

                    match result with
                    | Verdict.Proceed _ -> return ()
                    | Verdict.Refuse _ ->
                        return invalidOp "The initial owner could not be recorded."
                    | Verdict.Fail _
                    | Verdict.Replay _ ->
                        return raise (RecordCorruptException "Initial owner recording failed.")
                })
            initialized
            existing
            token

    let private refuse fault = raise (OperatorFaultException fault)

    /// Runs one operator operation in a transaction of its own. `work` gets the services of a chosen
    /// principal and the operation's identity, and answers its result and whether it recorded anything;
    /// only then is the transaction committed.
    let private record
        (source: NpgsqlDataSource)
        masterKey
        (ledgerKey: LedgerSigningKey)
        productVersion
        token
        work
        =
        task {
            let! reserved =
                EncryptionBudget.reserveActive source InstallationCipher.operationAllowance token

            let! result, recorded =
                DatabaseSession.transaction
                    source
                    Data.IsolationLevel.ReadCommitted
                    token
                    (fun connection transaction ->
                        task {
                            do! AdministrationAdmission.require connection token
                            let! installation, zone = Baseline.requireWithZone connection token

                            use! cipher =
                                Baseline.loadCipher
                                    connection
                                    installation.InstallationId
                                    masterKey
                                    token

                            let! _ = Transactions.configure connection Transactions.timeouts token
                            let! head, observed = Transactions.head connection token

                            let! current =
                                Baseline.currentEncryptionGeneration connection reserved token

                            if cipher.Generation <> reserved || not current then
                                refuse OperatorFault.DataKeyInvalid

                            do!
                                Baseline.requireLedgerKey
                                    connection
                                    installation.InstallationId
                                    ledgerKey
                                    token

                            use encrypting =
                                cipher.ForEncryption InstallationCipher.operationAllowance

                            let tx =
                                LedgerStore.InTransaction(
                                    connection,
                                    installation,
                                    encrypting,
                                    ledgerKey,
                                    head,
                                    observed,
                                    token,
                                    ignore
                                )

                            let store =
                                LedgerStore(
                                    source,
                                    installation,
                                    cipher,
                                    ledgerKey,
                                    Transactions.timeouts
                                )
                                :> IStore

                            let services principal =
                                Service.create
                                    // Administration serves an operator, not a request; the ledger records who ran it.
                                    ignore
                                    productVersion
                                    installation.InstallationId
                                    store
                                    (BusinessCalendar.calendar
                                        installation.BusinessTimeZone
                                        (BusinessCalendar.civilTime zone))
                                    principal

                            let operation =
                                Transactions.operationId observed
                                |> OperationId.create
                                |> Option.get

                            let! result, recorded = work connection tx services operation

                            if recorded then
                                do! DatabaseSession.commit transaction token

                            return result, recorded
                        })

            if recorded then
                do!
                    Transactions.settleCredentials
                        source
                        Transactions.timeouts
                        (fun connection ct ->
                            task { let! _ = Baseline.require connection ct in return () })
                        token

            return result
        }

    /// Owner recovery, with `beforeCommit` run on its connection after the operation is recorded
    /// and before the commit, so a test can add work to the very transaction that records it.
    let internal recoverOwnerWith
        (beforeCommit: NpgsqlConnection -> System.Threading.Tasks.Task)
        source
        masterKey
        ledgerKey
        productVersion
        (input: OwnerRecoveryInput)
        token
        =
        record
            source
            masterKey
            ledgerKey
            productVersion
            token
            (fun connection tx services operation ->
                task {
                    let! actorId =
                        match input.ActorId with
                        | Some _ -> System.Threading.Tasks.Task.FromResult input.ActorId
                        | None -> PersonAcquisition.principalOwner tx input.Principal

                    let! target =
                        match actorId with
                        | Some id -> PersonAcquisition.person tx id
                        | None -> System.Threading.Tasks.Task.FromResult None

                    let binding =
                        match actorId, target with
                        | Some id, Some person -> Binding.People(id, person.Revision)
                        | None, None -> Binding.PeopleNew Revision.zero
                        | _ -> refuse OperatorFault.OwnerRecoveryRefused

                    let! result =
                        OperationService.recoverOwnerInTransaction
                            (services input.Principal)
                            tx
                            operation
                            binding
                            input.Name

                    match result with
                    | Verdict.Proceed _ ->
                        let owner =
                            actorId |> Option.defaultValue (ActorId.ofOperationId operation)

                        do! beforeCommit connection
                        return OwnerRecoveryResult.Recovered(owner, operation), true
                    | Verdict.Refuse(Refusal.NoChanges) when actorId.IsSome ->
                        return OwnerRecoveryResult.Unchanged actorId.Value, false
                    | Verdict.Refuse(Refusal.People PeopleRefusal.IdentityReserved) ->
                        return refuse OperatorFault.OwnerRecoveryIdentityReserved
                    | Verdict.Refuse(Refusal.InvalidInput _) when
                        input.Name.IsNone && target.IsNone
                        ->
                        return refuse OperatorFault.OwnerRecoveryNameRequired
                    | Verdict.Refuse _ -> return refuse OperatorFault.OwnerRecoveryRefused
                    | Verdict.Fail _
                    | Verdict.Replay _ ->
                        return raise (RecordCorruptException "Owner recovery recording failed.")
                })

    let recoverOwner source masterKey ledgerKey productVersion input token =
        recoverOwnerWith
            (fun _ -> System.Threading.Tasks.Task.CompletedTask)
            source
            masterKey
            ledgerKey
            productVersion
            input
            token

    /// Ends the access a person has obtained so far. An identity that is no longer the person's own
    /// selects nobody.
    let endAccess source masterKey ledgerKey productVersion selector token =
        record source masterKey ledgerKey productVersion token (fun _ tx services operation ->
            task {
                let! actorId =
                    match selector with
                    | AccessSelector.Person id -> System.Threading.Tasks.Task.FromResult(Some id)
                    | AccessSelector.SignInIdentity principal ->
                        PersonAcquisition.principalOwner tx principal

                let! person =
                    match actorId with
                    | Some id -> PersonAcquisition.person tx id
                    | None -> System.Threading.Tasks.Task.FromResult None

                let person =
                    match person, selector with
                    | Some person, AccessSelector.SignInIdentity principal when
                        person.Actor.Principal <> principal
                        ->
                        refuse OperatorFault.PersonNotFound
                    | Some person, _ -> person
                    | None, _ -> refuse OperatorFault.PersonNotFound

                let! result =
                    OperationService.endAccessInTransaction
                        (services person.Actor.Principal)
                        tx
                        operation
                        (Binding.People(person.Id, person.Revision))

                match result with
                | Verdict.Proceed _ ->
                    return
                        {
                            AccessEnded.ActorId = person.Id
                            OperationId = operation
                        },
                        true
                | Verdict.Refuse _ -> return refuse OperatorFault.AccessEndRefused
                | Verdict.Fail _
                | Verdict.Replay _ ->
                    return
                        raise (RecordCorruptException "The end of access could not be recorded.")
            })

module internal AdministrationFailures =
    let private installation =
        function
        | RuntimeOpenFault.InvalidTransport -> OperatorFault.UnsafeTransport
        | RuntimeOpenFault.UnsupportedServer -> OperatorFault.UnsupportedServer
        | RuntimeOpenFault.UnsupportedDatabase -> OperatorFault.UnsupportedDatabase
        | RuntimeOpenFault.UnsafeRole -> OperatorFault.PermissionDenied
        | RuntimeOpenFault.SchemaMismatch -> OperatorFault.SchemaMismatch
        | RuntimeOpenFault.WitnessMismatch -> OperatorFault.WitnessMismatch
        | RuntimeOpenFault.InstallationInvalid -> OperatorFault.InstallationInvalid
        | RuntimeOpenFault.DataKeyInvalid -> OperatorFault.DataKeyInvalid
        | RuntimeOpenFault.LedgerKeyMismatch -> OperatorFault.LedgerKeyMismatch
        | RuntimeOpenFault.HeadMismatch -> OperatorFault.HeadMismatch
        | RuntimeOpenFault.Unavailable -> OperatorFault.Unavailable
        | RuntimeOpenFault.Cancelled -> OperatorFault.Cancelled

    let private classifyError (error: exn) =
        match error with
        | :? AdministrationOutcomeUnknownException -> AdministrationFailure.OutcomeUnknown
        | :? OperatorFaultException as error -> AdministrationFailure.Fault error.Fault
        | InstallationRefusal fault -> AdministrationFailure.Fault(installation fault)
        | :? MaintenanceRequiredException ->
            AdministrationFailure.Fault OperatorFault.MaintenanceRequired
        | :? InstallationConfigurationException ->
            AdministrationFailure.Fault OperatorFault.InstallationInvalid
        | :? RecordCorruptException -> AdministrationFailure.Fault OperatorFault.IntegrityFailure
        | :? OperationCanceledException -> AdministrationFailure.Fault OperatorFault.Cancelled
        | :? PostgresException as error ->
            let fault =
                match error.SqlState with
                | "42501" -> OperatorFault.PermissionDenied
                | code when code.StartsWith("28", StringComparison.Ordinal) ->
                    OperatorFault.ConnectionRejected
                | "42P01"
                | "42703"
                | "42883"
                | "3F000" -> OperatorFault.SchemaMismatch
                | "57P01"
                | "57P02"
                | "57P03" -> OperatorFault.Unavailable
                // The lock and statement timeouts administration sets bound a busy register's
                // wait; the change did not commit and may be retried.
                | "55P03"
                | "57014" -> OperatorFault.Unavailable
                | code when code.StartsWith("08", StringComparison.Ordinal) ->
                    OperatorFault.Unavailable
                | "CC001"
                | "CC002"
                | "CC003"
                | "CC004"
                | "CC005" -> OperatorFault.IntegrityFailure
                | _ -> OperatorFault.InternalFailure

            AdministrationFailure.Fault fault
        | error when InstallationCheck.handshakeRefused error ->
            AdministrationFailure.Fault OperatorFault.UnsafeTransport
        | :? NpgsqlException
        | :? TimeoutException
        | :? IO.IOException -> AdministrationFailure.Fault OperatorFault.Unavailable
        | _ -> AdministrationFailure.Fault OperatorFault.InternalFailure

    /// An operator's cancellation reaches the database out of band, so a lock or statement timeout
    /// or a lost connection can end the wait first. Once cancellation was requested, such an end
    /// of a wait is the cancellation the operator asked for; every other outcome keeps its kind.
    /// A command of several commits that ends this way between them has changed something, which
    /// neither of these faults may deny.
    let classify (cancellationRequested: bool) (mayHaveCommitted: bool) (error: exn) =
        match classifyError error with
        | AdministrationFailure.Fault(OperatorFault.Cancelled | OperatorFault.Unavailable | OperatorFault.InternalFailure) when
            mayHaveCommitted
            ->
            AdministrationFailure.OutcomeUnknown
        | AdministrationFailure.Fault OperatorFault.Unavailable when cancellationRequested ->
            AdministrationFailure.Fault OperatorFault.Cancelled
        | failure -> failure

    /// How long an owner command may take to answer once the operator asked to cancel it. The
    /// provider's own cancellation waits on the server's answer, however long that takes.
    let cancellationAnswer = InstallationCheck.ownerCancellation

    /// A command abandoned after cancellation: once it sent a COMMIT, what it committed is not
    /// known from here; otherwise nothing was committed, since no COMMIT follows cancellation.
    let abandoned (mayHaveCommitted: bool) =
        if mayHaveCommitted then
            AdministrationFailure.OutcomeUnknown
        else
            AdministrationFailure.Fault OperatorFault.Cancelled

/// The owner administration process supplies its connection; runtime composition does not expose it.
[<Sealed>]
type Administration
    (
        connectionString: string,
        productVersion: string,
        masterKey: MasterKey,
        ?ledgerKey: LedgerSigningKey
    ) =
    /// Only commands that append to the ledger need the signing key.
    let signing () =
        ledgerKey
        |> Option.defaultWith (fun () ->
            raise (OperatorFaultException OperatorFault.LedgerKeyFileRequired))

    let source =
        let settings =
            try
                NpgsqlConnectionStringBuilder connectionString
            with :? ArgumentException ->
                raise (OperatorFaultException OperatorFault.ConnectionInvalid)

        if String.IsNullOrWhiteSpace settings.Host then
            raise (OperatorFaultException OperatorFault.ConnectionInvalid)

        InstallationCheck.transport settings

        try
            InstallationCheck.ownerSource connectionString
        with :? ArgumentException ->
            raise (OperatorFaultException OperatorFault.ConnectionInvalid)

    static member ClassifyFailure(cancellationRequested, commits: CommitWatch, error) =
        AdministrationFailures.classify cancellationRequested commits.MayHaveCommitted error

    static member CancellationAnswer = AdministrationFailures.cancellationAnswer

    /// The outcome of a command that is abandoned after cancellation.
    static member Abandoned(commits: CommitWatch) =
        AdministrationFailures.abandoned commits.MayHaveCommitted

    member _.CheckWitness(connection: string, token) =
        task {
            let settings = NpgsqlConnectionStringBuilder connection
            InstallationCheck.transport settings
            use witness = InstallationCheck.ownerSource connection

            let! systemId, durable =
                DatabaseSession.read source token (fun connection ->
                    task {
                        let! rows =
                            DatabaseSession.rows
                                connection
                                "SELECT system_identifier, current_setting('fsync')='on' FROM pg_catalog.pg_control_system()"
                                [||]
                                token

                        let row = List.exactlyOne rows

                        return
                            DatabaseSession.value<int64> 0 row, DatabaseSession.value<bool> 1 row
                    })

            // Enrollment refuses a register that does not flush its commits, but only after the
            // installation exists.
            if not durable then
                raise (OperatorFaultException OperatorFault.UnsupportedDatabase)

            do!
                DatabaseSession.read witness token (fun connection ->
                    WitnessCluster.requireIndependent systemId connection token)
        }

    member _.EnrollWitness(connection: string, installation: Installation, token) =
        task {
            let settings = NpgsqlConnectionStringBuilder connection
            InstallationCheck.transport settings
            let register = NpgsqlConnectionStringBuilder connectionString

            if settings.Host = register.Host && settings.Port = register.Port then
                raise (OperatorFaultException OperatorFault.ConnectionFileInvalid)

            use target = InstallationCheck.ownerSource connection

            let signer = signing ()

            let! primary =
                WitnessEnrollment.enroll source target signer installation.InstallationId token
            // Enrollment is idempotent for the exact already admitted primary.
            let witness = new RecoveryWitness(target, installation.InstallationId, signer)
            let! admission = witness.Admission(primary, token)

            match admission with
            | WitnessAdmission.Active -> ()
            | WitnessAdmission.Inactive ->
                raise (OperatorFaultException OperatorFault.ConnectionFileInvalid)
            | WitnessAdmission.Unavailable
            | WitnessAdmission.RegisterUnavailable ->
                raise (NpgsqlException "The witness did not confirm the enrollment.")
        }

    member _.Initialize(timeZone, owner, cancellationToken) =
        LedgerAdministration.initialize
            source
            masterKey
            (signing ())
            productVersion
            timeZone
            owner
            id
            Baseline.refuseExisting
            cancellationToken

    member _.InitializeIfMissing(timeZone, owner, cancellationToken) =
        LedgerAdministration.initialize
            source
            masterKey
            (signing ())
            productVersion
            timeZone
            owner
            InitializationResult.Initialized
            (fun connection installation token ->
                task {
                    let! ledger =
                        Baseline.ledgerVerifier connection installation.InstallationId token

                    do! Baseline.requireBootstrap installation ledger connection token

                    return InitializationResult.ExistingInstallation installation
                })
            cancellationToken

    member _.RecoverOwner(input, cancellationToken) =
        LedgerAdministration.recoverOwner
            source
            masterKey
            (signing ())
            productVersion
            input
            cancellationToken

    member _.EndAccess(selector, cancellationToken) =
        LedgerAdministration.endAccess
            source
            masterKey
            (signing ())
            productVersion
            selector
            cancellationToken

    /// With the recovery witness connection, verify also requires the anchored trail position.
    member _.Verify(expected, witnessConnection: string option, observedAt, cancellationToken) =
        task {
            match witnessConnection with
            | None ->
                return!
                    LedgerAdministration.verify
                        source
                        masterKey
                        expected
                        None
                        observedAt
                        cancellationToken
            | Some witnessConnection ->
                InstallationCheck.transport (NpgsqlConnectionStringBuilder witnessConnection)
                use witness = InstallationCheck.ownerSource witnessConnection

                return!
                    LedgerAdministration.verify
                        source
                        masterKey
                        expected
                        (Some witness)
                        observedAt
                        cancellationToken
        }

    /// Whether the recovery witness holds this database as its active primary at a position the
    /// primary has reached; asked after a verification passes.
    member _.WitnessAgreement(witnessConnection: string, named: Guid option, cancellationToken) =
        task {
            InstallationCheck.transport (NpgsqlConnectionStringBuilder witnessConnection)
            use witness = InstallationCheck.ownerSource witnessConnection
            return! Verification.witnessAgreement source witness named cancellationToken
        }

    member _.Rebuild(expected, handle, cancellationToken) =
        ProjectionRebuild.rebuild source masterKey expected handle cancellationToken

    member _.RepairAttachment
        (expected, handle, caseId, blobId, bytes: ReadOnlyMemory<byte>, cancellationToken)
        =
        ProjectionRebuild.repairAttachment
            source
            masterKey
            expected
            handle
            caseId
            blobId
            bytes
            cancellationToken

    /// Call only with all application/bearer/CLI traffic externally isolated and maintenance active.
    member _.AdmitRestoredInstallation(checkpoint, handle, cancellationToken) =
        RestoreAdmission.admit source masterKey checkpoint handle cancellationToken

    member _.AdmitWitnessedRestore
        (checkpoint, handle, witnessConnection: string, transition, history, token)
        =
        task {
            let settings = NpgsqlConnectionStringBuilder witnessConnection
            InstallationCheck.transport settings
            let register = NpgsqlConnectionStringBuilder connectionString

            if settings.Host = register.Host && settings.Port = register.Port then
                raise (OperatorFaultException OperatorFault.ConnectionFileInvalid)

            use witness = InstallationCheck.ownerSource witnessConnection

            return!
                RestoreAdmission.admitWitnessed
                    source
                    masterKey
                    checkpoint
                    handle
                    witness
                    transition
                    history
                    token
        }

    member _.RotateEncryptionGeneration(handle, token) =
        DatabaseSession.transaction
            source
            Data.IsolationLevel.ReadCommitted
            token
            (fun connection transaction ->
                task {
                    do! AdministrationAdmission.require connection token
                    let! _ = Transactions.configure connection Transactions.timeouts token
                    let! _ = Transactions.head connection token
                    do! RegisterMaintenanceStore.requireActive handle connection token
                    let! installation = Baseline.require connection token

                    use! _admitted =
                        Baseline.loadCipher connection installation.InstallationId masterKey token

                    let! newGeneration = Baseline.rotateEncryptionGeneration connection None token
                    do! Baseline.advanceRecoveryPublication connection token
                    do! DatabaseSession.commit transaction token
                    return newGeneration
                })

    member _.Status(cancellationToken) =
        InstallationStatus.read source masterKey cancellationToken

    member _.Maintenance(change, cancellationToken) =
        MaintenanceChanges.change source masterKey change cancellationToken

    member _.ResumeWithWitness(handle, witnessConnection: string, token) =
        let settings = NpgsqlConnectionStringBuilder witnessConnection
        InstallationCheck.transport settings

        task {
            use witness = InstallationCheck.ownerSource witnessConnection
            return! RestoreAdmission.resume source masterKey witness handle token
        }

    member _.Head(cancellationToken) =
        LedgerAdministration.head source masterKey cancellationToken

    member _.RotateMasterKey(newMasterKey, cancellationToken) =
        Baseline.rotate source masterKey newMasterKey cancellationToken

    interface IDisposable with
        member _.Dispose() =
            FailureDiagnostics.cleanupSync source.Dispose
