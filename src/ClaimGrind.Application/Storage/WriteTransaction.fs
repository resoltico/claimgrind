namespace ClaimGrind.Application.Storage

open System
open System.Threading
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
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

    let mutable appending = false

    member val PersonProjected = false with get, private set

    /// The highest ledger sequence this transaction appended, if any.
    member val Appended: int64 option = None with get, private set

    /// People whose profile this transaction erased, with the erasing revision.
    member val ErasedProfiles: (Guid * int64) list = [] with get, private set

    override _.SeesUncommitted = appending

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
            appending <- true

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

                this.ErasedProfiles <-
                    entry.Changes
                    |> List.choose (fun change ->
                        match change.Erases with
                        | Some(CompartmentOwner.Profile person) ->
                            Some(ActorId.value person, Revision.value change.Revision)
                        | _ -> None)
                    |> List.append this.ErasedProfiles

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
