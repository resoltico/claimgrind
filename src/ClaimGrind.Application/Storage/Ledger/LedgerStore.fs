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
        ?witness: RecoveryWitness * WitnessPrimary
    ) =
    static let drawEntropy () =
        System.Security.Cryptography.RandomNumberGenerator.GetBytes CaseReference.EntropyBytes

    let caseReferenceEntropy = defaultArg caseReferenceEntropy drawEntropy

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
            Transactions.read source query.CancellationToken (fun connection observedAt ->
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
            Transactions.read source token (fun connection observedAt ->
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

                        return
                            if acknowledged = WitnessAdmission.Active then
                                Ok()
                            else
                                Error StoreFailure.Unavailable
                }

        member _.Write(operation) =
            let token = operation.CancellationToken

            let run () =
                task {
                    let mutable personProjected = false

                    let! result =
                        Transactions.write source settings token (fun connection ->
                            task {
                                do! Baseline.requireExpected installation connection token
                                let! head, observedAt = Transactions.head connection token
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
                    | Ok(Verdict.Proceed _) when personProjected ->
                        do!
                            Transactions.settleCredentials
                                source
                                settings
                                (Baseline.requireExpected installation)
                                token
                    | _ -> ()

                    return result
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
