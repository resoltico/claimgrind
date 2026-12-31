namespace ClaimGrind.Server.Administration

open System
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open System.Threading
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage

module Execution =
    let private perform (administration: Administration) token command =
        task {
            match command with
            | Initialize(zone, owner, ifMissing) ->
                match Inputs.witnessConnection () with
                | Error fault -> return Replies.configurationFault fault
                | Ok witness ->
                    match witness with
                    | Some connection -> do! administration.CheckWitness(connection, token)
                    | None -> ()

                    let! result =
                        if ifMissing then
                            administration.InitializeIfMissing(zone, owner, token)
                        else
                            task {
                                let! installation = administration.Initialize(zone, owner, token)
                                return InitializationResult.Initialized installation
                            }

                    let installation, reply =
                        match result with
                        | InitializationResult.Initialized value -> value, Replies.initialized value
                        | InitializationResult.ExistingInstallation value ->
                            value, Replies.initializationSkipped value

                    match witness with
                    | Some connection ->
                        do! administration.EnrollWitness(connection, installation, token)
                    | None -> ()

                    return reply
            | RecoverOwner input ->
                let! result = administration.RecoverOwner(input, token)
                return Replies.ownerRecovery result
            | EndAccess selector ->
                let! ended = administration.EndAccess(selector, token)
                return Replies.accessEnded ended
            | RotateMasterKey keyFile ->
                match Inputs.replacementKey keyFile with
                | Error fault -> return Replies.configurationFault fault
                | Ok replacement ->
                    use replacement = replacement
                    let! installation = administration.RotateMasterKey(replacement, token)
                    return Replies.masterKeyRotated installation
            | RotateEncryptionGeneration handle ->
                let! generation = administration.RotateEncryptionGeneration(handle, token)
                return Replies.encryptionGenerationRotated generation
            | Verify expected ->
                match Inputs.witnessConnection (), Inputs.namedTransition () with
                | Error fault, _
                | _, Error fault -> return Replies.configurationFault fault
                | Ok witness, Ok named ->
                    let started = System.Diagnostics.Stopwatch.GetTimestamp()

                    let! result =
                        administration.Verify(expected, witness, DateTimeOffset.UtcNow, token)

                    let! agreement =
                        match result, witness with
                        | VerificationResult.Verified _, Some witness ->
                            administration.WitnessAgreement(witness, named, token)
                        | _ -> System.Threading.Tasks.Task.FromResult WitnessAgreement.Agrees

                    return
                        Replies.verification
                            (int64 (
                                System.Diagnostics.Stopwatch
                                    .GetElapsedTime(started)
                                    .TotalMilliseconds
                            ))
                            (result, agreement)
            | Rebuild(expected, handle) ->
                let! result = administration.Rebuild(expected, handle, token)
                return Replies.rebuild result
            | RepairAttachment((checkpoint, handle), caseId, blob, file) ->
                match ClaimGrind.HostSecurity.PrivateFile.read AttachmentLimits.FileBytes file with
                | Error _ -> return Replies.operatorFault OperatorFault.AttachmentFileRefused
                | Ok bytes ->
                    try
                        let! result =
                            administration.RepairAttachment(
                                checkpoint,
                                handle,
                                caseId,
                                blob,
                                ReadOnlyMemory bytes,
                                token
                            )

                        return Replies.attachmentRepair result
                    finally
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(Span bytes)
            | AdmitRestoredInstallation(checkpoint, handle) ->
                match Inputs.restoreWitness () with
                | Error fault -> return Replies.configurationFault fault
                | Ok(connection, transition, history) ->
                    let! result =
                        administration.AdmitWitnessedRestore(
                            checkpoint,
                            handle,
                            connection,
                            transition,
                            history,
                            token
                        )

                    return Replies.restoreAdmission result
            | Status ->
                let! status = administration.Status(token)
                return Replies.status status
            | Maintenance(MaintenanceChange.Resume handle as change) ->
                match Inputs.witnessConnection () with
                | Error fault -> return Replies.configurationFault fault
                | Ok connection ->
                    let! result =
                        match connection with
                        | Some witness -> administration.ResumeWithWitness(handle, witness, token)
                        | None -> administration.Maintenance(change, token)

                    return Replies.maintenance result
            | Maintenance change ->
                let! result = administration.Maintenance(change, token)
                return Replies.maintenance result
            | Head ->
                let! head = administration.Head(token)

                return Replies.head head
        }

    let private reply =
        function
        | AdministrationFailure.OutcomeUnknown -> Replies.unknown None
        | AdministrationFailure.Fault fault -> Replies.operatorFault fault

    let private execute (commits: CommitWatch) token command =
        task {
            let inputs =
                let appends =
                    match command with
                    | Initialize _
                    | RecoverOwner _
                    | EndAccess _ -> true
                    | _ -> false

                Inputs.connection ()
                |> Result.bind (fun connection ->
                    Inputs.masterKey () |> Result.map (fun masterKey -> connection, masterKey))
                |> Result.bind (fun (connection, masterKey) ->
                    match Inputs.ledgerKey appends with
                    | Ok ledgerKey -> Ok(connection, masterKey, ledgerKey)
                    | Error fault ->
                        (masterKey :> IDisposable).Dispose()
                        Error fault)

            match inputs with
            | Error fault -> return Replies.configurationFault fault
            | Ok(connection, masterKey, ledgerKey) ->
                use masterKey = masterKey

                use _ledgerKey =
                    ledgerKey |> Option.map (fun key -> key :> IDisposable) |> Option.toObj

                try
                    use administration =
                        new Administration(
                            connection,
                            BuildIdentity.current.Version,
                            masterKey,
                            ?ledgerKey = ledgerKey
                        )

                    return! perform administration token command
                with error ->
                    return
                        reply (
                            ClaimGrind.Application.Administration.Administration.ClassifyFailure(
                                token.IsCancellationRequested,
                                commits,
                                error
                            )
                        )
        }

    /// The result of the work, or the answer of an abandoned command once the bound has passed since
    /// the operator asked to cancel it.
    let answerWithin
        (clock: TimeProvider)
        (stopped: System.Threading.Tasks.Task)
        (work: System.Threading.Tasks.Task<'reply>)
        abandoned
        =
        task {
            let abandonment =
                task {
                    do! stopped

                    do!
                        System.Threading.Tasks.Task.Delay(
                            ClaimGrind.Application.Administration.Administration.CancellationAnswer,
                            clock
                        )
                }

            let! first =
                System.Threading.Tasks.Task.WhenAny(
                    work :> System.Threading.Tasks.Task,
                    abandonment
                )

            if Object.ReferenceEquals(first, work) then
                return! work
            else
                return abandoned ()
        }

    /// Runs the command, answering within a bound once the operator asked to cancel it. A command
    /// still running then is abandoned: the process answers and exits, which closes its
    /// connections, so the server rolls back whatever was not committed.
    let run (token: CancellationToken) stopped command =
        let commits = CommitWatch()

        answerWithin
            TimeProvider.System
            stopped
            (commits.Observe(fun () -> execute commits token command))
            (fun () ->
                reply (ClaimGrind.Application.Administration.Administration.Abandoned commits))
