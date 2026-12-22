namespace ClaimGrind.Application.Storage

open ClaimGrind.Application.Verification

open ClaimGrind.Application.Reads

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open System
open System.Threading
open System.Threading.Tasks
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

type internal LedgerStore
    (
        source: NpgsqlDataSource,
        installation: Installation,
        cipher: InstallationCipher,
        signer: LedgerSigningKey,
        settings,
        ?caseReferenceEntropy: unit -> byte array,
        ?witness: RecoveryWitness * WitnessPrimary,
        ?anchor: LedgerAnchor
    ) =
    static let drawEntropy () =
        System.Security.Cryptography.RandomNumberGenerator.GetBytes CaseReference.EntropyBytes

    let caseReferenceEntropy = defaultArg caseReferenceEntropy drawEntropy

    /// A read answers only from history the recovery witness has anchored.
    let anchoredRead token (read: Task<Result<'value * int64, StoreFailure>>) =
        task {
            match! read with
            | Ok(value, head) ->
                match anchor with
                | Some anchor when not (anchor.Covers head) ->
                    match! anchor.Ensure(head, token) with
                    | WitnessAdmission.Active -> return Ok value
                    | _ -> return Error StoreFailure.Unavailable
                | _ -> return Ok value
            | Error failure -> return Error failure
        }

    /// A recorded change is answered only once the recovery witness anchored a head at or after
    /// it: a flight that starts after the commit reads such a head. A replayed change is already
    /// covered when the anchor reaches the head its transaction observed.
    let anchoredChange token (sequence: int64 option) =
        task {
            match anchor with
            | None -> return true
            | Some anchor ->
                try
                    let! admission =
                        match sequence with
                        | Some sequence -> anchor.Ensure(sequence, token)
                        | None -> anchor.Fresh token

                    return admission = WitnessAdmission.Active
                with :? OperationCanceledException ->
                    return false
        }

    static member InTransaction
        (connection, installation, cipher, signer, head, observedAt, token, requester)
        =
        WriteTx(
            connection,
            installation,
            cipher,
            signer,
            head,
            observedAt,
            drawEntropy,
            token,
            requester
        )

    interface IStore with
        member _.KeyAttachment attachment = cipher.KeyAttachment attachment

        member _.Context query =
            anchoredRead query.CancellationToken
            <| Transactions.readAtHead source query.CancellationToken (fun connection observedAt ->
                task {
                    do! Baseline.requireExpected installation connection query.CancellationToken

                    let tx =
                        ReadTx(
                            connection,
                            installation,
                            cipher,
                            observedAt,
                            query.CancellationToken,
                            query.Requester
                        )

                    let! facts =
                        Projections.globalReadFacts
                            tx.Connection
                            query.Principal
                            tx.CancellationToken

                    match facts.People.View.Actor with
                    | Some actor -> do! AccessReads.verifyRequester tx actor
                    | None -> ()

                    tx.Credential <- query.Credential
                    let! usable, retryAt = Credentials.contextAdmission tx query.Principal

                    let! association =
                        PersonAcquisition.association tx query.Principal facts.People.View.Actor

                    match association with
                    | PrincipalAssociation.Current actor -> query.Requester actor.ActorId
                    | _ -> ()

                    let! pending =
                        match association with
                        | PrincipalAssociation.NeverBound ->
                            AccessRequests.pending tx query.Principal
                        | _ -> System.Threading.Tasks.Task.FromResult false

                    let! authorityVersion =
                        match association with
                        | PrincipalAssociation.Current actor when actor.Enabled && usable ->
                            PersonAcquisition.authorityVersion tx actor.ActorId
                        | _ -> System.Threading.Tasks.Task.FromResult 0L

                    let! terminationCutoff =
                        SessionRows.terminationCutoff connection query.CancellationToken

                    return
                        {
                            TerminationCutoff = terminationCutoff
                            ContextFacts.Facts = facts
                            Association = association
                            RequestPending = pending
                            CredentialUsable = usable
                            CredentialRetryAt = retryAt
                            AuthorityVersion = authorityVersion
                            ObservedAt = observedAt
                        }
                })

        member _.Read
            ({
                 ReadOperation.Work = work
                 Requester = requester
                 CancellationToken = token
             })
            =
            anchoredRead token
            <| Transactions.readAtHead source token (fun connection observedAt ->
                task {
                    do! Baseline.requireExpected installation connection token

                    return!
                        work (
                            ReadTx(connection, installation, cipher, observedAt, token, requester)
                        )
                })

        member _.RecordDisclosure(event, token) =
            let append connection =
                task {
                    do! Baseline.requireExpected installation connection token
                    let! _ = WitnessPrimary.configureDisclosure connection token

                    let! position =
                        DisclosureStorage.append
                            connection
                            signer
                            installation.InstallationId
                            event
                            token

                    return position, true
                }

            match witness with
            | None ->
                task {
                    let! appended = Transactions.write source settings token append
                    return appended |> Result.map ignore
                }
            | Some(evidence, admitted) ->
                task {
                    let! committed =
                        Transactions.writeAndObserveCommit
                            source
                            settings
                            token
                            append
                            WitnessPrimary.read

                    match committed with
                    | Error failure -> return Error failure
                    | Ok(position, primary) ->
                        let refresh () =
                            DatabaseSession.read source token (fun connection ->
                                WitnessPrimary.read connection token)

                        // The provider has disposed its main connection before any independent wait.
                        let! acknowledged =
                            WitnessAcknowledgement.withFreshPosition
                                refresh
                                admitted
                                primary
                                (fun primary -> evidence.Acknowledge(primary, position, token))

                        match acknowledged with
                        | WitnessAdmission.Active -> return Ok()
                        | WitnessAdmission.Unavailable ->
                            evidence.Availability.Refused()
                            return Error StoreFailure.Unavailable
                        | WitnessAdmission.Inactive
                        | WitnessAdmission.RegisterUnavailable ->
                            return Error StoreFailure.Unavailable
                }

        member _.Write(operation) =
            let token = operation.CancellationToken

            let run () =
                task {
                    let mutable personProjected = false
                    let mutable erasedProfiles = []
                    let observedHead = ref 0L
                    let appended = ref None

                    let! result =
                        Transactions.write source settings token (fun connection ->
                            task {
                                do! Baseline.requireExpected installation connection token
                                let! head, observedAt = Transactions.head connection token
                                observedHead.Value <- Sequence.value head.Sequence
                                FailureDiagnostics.phase FailurePhase.Read

                                if operation.RequiresEncryption then
                                    let! current =
                                        Baseline.currentEncryptionGeneration
                                            connection
                                            cipher.Generation
                                            token

                                    if not current then
                                        raise (
                                            RecordCorruptException
                                                "The write reservation belongs to a retired encryption generation."
                                        )

                                let invoke scope =
                                    task {
                                        let tx =
                                            WriteTx(
                                                connection,
                                                installation,
                                                scope,
                                                signer,
                                                head,
                                                observedAt,
                                                caseReferenceEntropy,
                                                token,
                                                operation.Requester
                                            )

                                        let! outcome = operation.Work tx
                                        personProjected <- tx.PersonProjected
                                        erasedProfiles <- tx.ErasedProfiles
                                        appended.Value <- tx.Appended
                                        return outcome
                                    }

                                let! verdict =
                                    task {
                                        if operation.RequiresEncryption then
                                            use allocated =
                                                cipher.ForEncryption
                                                    InstallationCipher.operationAllowance

                                            return! invoke allocated
                                        else
                                            return! invoke cipher
                                    }

                                let commit =
                                    match verdict with
                                    | Verdict.Proceed _ -> true
                                    | Verdict.Replay _
                                    | Verdict.Refuse _
                                    | Verdict.Fail _ -> false

                                return verdict, commit
                            })

                    match result with
                    | Ok(Verdict.Proceed _)
                    // The commit may have succeeded without being confirmed.
                    | Error _ ->
                        for person, revision in erasedProfiles do
                            PersonAcquisition.folds.Erase(
                                struct (installation.InstallationId, person),
                                revision
                            )
                    | _ -> ()

                    match result with
                    | Ok(Verdict.Proceed _) when personProjected ->
                        do!
                            Transactions.settleCredentials
                                source
                                settings
                                (Baseline.requireExpected installation)
                                token
                    | _ -> ()

                    let! anchored =
                        match result with
                        | Ok(Verdict.Proceed _) -> anchoredChange token appended.Value
                        | Ok(Verdict.Replay _) -> anchoredChange token (Some observedHead.Value)
                        | _ -> Task.FromResult true

                    return
                        if anchored then
                            result
                        else
                            Error StoreFailure.CommittedUnanchored
                }

            if not operation.RequiresEncryption then
                run ()
            else
                task {
                    match!
                        EncryptionBudget.reserve
                            source
                            cipher.Generation
                            InstallationCipher.operationAllowance
                            token
                    with
                    | Ok true -> return! run ()
                    | Ok false -> return Error StoreFailure.Unavailable
                    | Error failure -> return Error failure
                }
