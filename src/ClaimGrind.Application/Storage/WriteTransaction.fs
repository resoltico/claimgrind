namespace ClaimGrind.Application.Storage

open System
open System.Threading
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

/// The store constructs writes only after lock_ledger_head returns in IStore.Write.
type internal WriteTx
    (
        connection,
        installation,
        cipher,
        signer: LedgerSigningKey,
        head: LedgerPosition,
        observedAt,
        caseReferenceEntropy,
        token,
        requesterResolved
    ) =
    inherit ReadTx(connection, installation, cipher, observedAt, token, requesterResolved)

    member val PersonProjected = false with get, private set

    /// The highest ledger sequence this transaction appended, if any.
    member val Appended: int64 option = None with get, private set

    member _.Head = head

    member _.DrawCaseReference() =
        CaseReference.generate (caseReferenceEntropy ())

    member _.AdvanceExpiryFrontier candidate =
        ExpiryFrontierStorage.advance connection candidate token

    member _.NewPayloadNonce() =
        System.Security.Cryptography.RandomNumberGenerator.GetBytes 32

    member private this.AppendCore
        (entry: RetainedOperation, attachment: AttachmentWritePayload option)
        =
        task {
            FailureDiagnostics.phase FailurePhase.Append
            let started = System.Diagnostics.Stopwatch.GetTimestamp()

            try
                let! _ =
                    match attachment with
                    | Some payload ->
                        OperationStorage.appendWithAttachment
                            connection
                            cipher
                            signer
                            entry
                            payload
                            token
                    | None -> OperationStorage.append connection cipher signer entry token

                let sequence = Sequence.value entry.Root.Header.Sequence
                this.Appended <- Some(max sequence (defaultArg this.Appended 0L))
                return ()
            finally
                ApplicationMetrics.appended (System.Diagnostics.Stopwatch.GetElapsedTime started)
        }

    member this.Append(entry: RetainedOperation) = this.AppendCore(entry, None)

    member this.Append(entry: RetainedOperation, attachment: AttachmentWritePayload) =
        this.AppendCore(entry, Some attachment)

    member _.ProjectFamily projection =
        FailureDiagnostics.phase FailurePhase.Projection
        PartProjections.family connection projection token

    member this.ProjectPerson projection =
        this.PersonProjected <- true
        FailureDiagnostics.phase FailurePhase.Projection
        PartProjections.person connection projection token
