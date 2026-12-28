namespace ClaimGrind.Application.Verification

open System
open System.Threading
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Storage
open ClaimGrind.Domain
open Npgsql

/// Continuous verification as the SELECT-only auditor login, recording every divergence.
module internal ContinuousVerification =
    let private divergence finding =
        {
            Sequence = None
            Finding = finding
            Attachment = None
        }

    /// Every row that confers authority (an actor or a grant) must belong to a person whose
    /// projection equals the person folded from accepted history. The cost is one fold per
    /// person, so the check is bounded by the number of people, not by the length of history.
    let authorityWithin
        connection
        (installation: Installation)
        cipher
        (observedAt: DateTimeOffset)
        (token: CancellationToken)
        =
        task {
            let! stored = Baseline.require connection token

            if stored.InstallationId <> installation.InstallationId then
                raise (OperatorFaultException OperatorFault.SchemaMismatch)

            let! holders =
                DatabaseSession.rows
                    connection
                    "SELECT actor_id FROM claimgrind.actors UNION SELECT actor_id FROM claimgrind.grants ORDER BY 1"
                    [||]
                    token

            // An audit serves no requester.
            let tx = ReadTx(connection, installation, cipher, observedAt, token, ignore)
            let mutable found = None
            let mutable index = 0

            while found.IsNone && index < holders.Length do
                let holder = DatabaseSession.value<Guid> 0 holders[index]
                index <- index + 1

                let! person =
                    task {
                        try
                            match ActorId.create holder with
                            | None -> return None
                            | Some actor -> return! PersonAcquisition.person tx actor
                        with
                        | :? RecordCorruptException
                        | :? InvalidCastException
                        | :? FormatException
                        | :? OverflowException
                        | :? ArgumentException -> return None
                    }

                if person.IsNone then
                    found <- Some(divergence VerificationFinding.PeopleProjection)

            return
                match found with
                | Some found -> Error found
                | None -> Ok()
        }

    let authority
        (source: NpgsqlDataSource)
        (installation: Installation)
        cipher
        (observedAt: DateTimeOffset)
        (token: CancellationToken)
        =
        DatabaseSession.read source token (fun connection ->
            task {
                do! AdministrationAdmission.verifier connection token
                return! authorityWithin connection installation cipher observedAt token
            })

    /// Checks that the register still holds the ledger position and the newest disclosure trail
    /// position the recovery witness anchored, and that the primary is not behind a position it
    /// acknowledged, then anchors the current head there. The witness is read first, the primary
    /// and the register afterwards, so nothing acknowledged meanwhile looks lost. A breach of the
    /// ledger anchor comes with the condition that failed. `observedAt` decides, as in the full
    /// verification, whether a pruned trail's oldest row is past retention. A witness that refuses or cannot be reached is a failure to check, not a
    /// divergence; the next check retries.
    let anchor
        (auditor: NpgsqlDataSource)
        (runtime: NpgsqlDataSource)
        (installation: Installation)
        (verifier: LedgerVerifier)
        (witness: RecoveryWitness)
        (admitted: WitnessPrimary)
        (observedAt: DateTimeOffset)
        (token: CancellationToken)
        =
        task {
            let refresh () =
                DatabaseSession.read runtime token (fun connection ->
                    WitnessPrimary.read connection token)

            let! witnessed =
                DisclosureTrailVerification.witnessed
                    witness.Source
                    installation.InstallationId
                    token

            let! primary = refresh ()

            if not (WitnessPrimary.samePrimary admitted primary) then
                raise (InvalidOperationException "The primary is not the one the writer admitted.")

            match witnessed with
            | None ->
                return
                    Error(
                        divergence VerificationFinding.LedgerAnchor,
                        Some LedgerAnchorBreach.NotEnrolled
                    )
            | Some witnessed ->
                let breached breach =
                    Verification.ledgerAnchorDivergence witnessed, Some breach

                let! checkedHead =
                    DatabaseSession.read auditor token (fun connection ->
                        task {
                            let! ledger = Verification.ledgerAnchored connection witnessed token

                            let! trail =
                                DisclosureTrailVerification.headAnchored
                                    connection
                                    installation.InstallationId
                                    verifier
                                    witnessed
                                    observedAt
                                    token

                            let anchored =
                                ledger
                                |> Result.bind (fun () ->
                                    if WitnessPrimary.behind witnessed.Flushed primary then
                                        Error LedgerAnchorBreach.PrimaryBehind
                                    else
                                        Ok())
                                |> Result.mapError breached
                                |> Result.bind (fun () ->
                                    trail |> Result.mapError (fun found -> found, None))

                            let! rows =
                                DatabaseSession.rows
                                    connection
                                    "SELECT sequence,entry_hash FROM claimgrind.ledger_head"
                                    [||]
                                    token

                            let head = List.exactlyOne rows

                            return
                                anchored
                                |> Result.map (fun () ->
                                    DatabaseSession.value<int64> 0 head,
                                    DatabaseSession.value<byte array> 1 head)
                        })

                match checkedHead with
                | Error found -> return Error found
                | Ok(sequence, hash) ->
                    let! acknowledged =
                        WitnessAcknowledgement.withFreshPosition
                            refresh
                            admitted
                            primary
                            (fun primary ->
                                witness.AcknowledgeLedger(primary, sequence, hash, token))

                    if acknowledged <> WitnessAdmission.Active then
                        raise (
                            TimeoutException
                                $"The recovery witness did not anchor the ledger: {acknowledged}."
                        )

                    return Ok()
        }

    /// Records the divergence and pauses the register; returns the maintenance generation.
    let record (source: NpgsqlDataSource) check (found: VerificationDivergence) token =
        DatabaseSession.transaction
            source
            Data.IsolationLevel.ReadCommitted
            token
            (fun connection transaction ->
                task {
                    let! rows =
                        DatabaseSession.rows
                            connection
                            "SELECT claimgrind.record_divergence($1,$2,$3)"
                            [|
                                box (AuditCheck.token check)
                                box (VerificationFinding.token found.Finding)
                                DatabaseSession.parameter (
                                    found.Sequence |> Option.map Sequence.value
                                )
                            |]
                            token

                    do! DatabaseSession.commit transaction token
                    return DatabaseSession.value<int64> 0 rows.Head
                })

    /// The latest recorded full verification, trusted only if it is in the admitted format, the
    /// installation's ledger key signed it, and the head it covered is an entry of the current
    /// ledger.
    let lastFull
        (source: NpgsqlDataSource)
        (installation: Installation)
        (ledger: LedgerVerifier)
        token
        =
        DatabaseSession.read source token (fun connection ->
            task {
                let! rows =
                    DatabaseSession.rows
                        connection
                        "SELECT record_format, key_id, observed_at, head_sequence, head_hash, finding, signature FROM claimgrind.full_audits ORDER BY id DESC LIMIT 1"
                        [||]
                        token

                match rows with
                | [] -> return FullAuditRecord.Missing
                | row :: _ ->
                    let finding = DatabaseSession.optional<string> 5 row

                    let audit =
                        match
                            Sequence.create (DatabaseSession.value<int64> 3 row),
                            EntryHash.ofBytes (DatabaseSession.value<byte array> 4 row),
                            finding
                            |> Option.map (Vocabulary.tryParse VerificationFinding.vocabulary)
                        with
                        | Some sequence, Some hash, (None | Some(Some _) as finding) ->
                            Some
                                {
                                    ObservedAt = DatabaseSession.instant 2 row
                                    Head = LedgerPosition.create sequence hash
                                    Diverged = Option.flatten finding
                                }
                        | _ -> None

                    let keyId = DatabaseSession.value<byte array> 1 row

                    match audit with
                    | Some audit when
                        DatabaseSession.value<int16> 0 row = FullAuditAttestation.Format
                        && keyId = ledger.KeyId
                        && ledger.Verifies(
                            FullAuditAttestation.digest keyId installation.InstallationId audit,
                            DatabaseSession.value<byte array> 6 row
                        )
                        ->
                        let sequence = Sequence.value audit.Head.Sequence

                        let! entry =
                            DatabaseSession.rows
                                connection
                                "SELECT entry_hash FROM claimgrind.ledger WHERE sequence=$1"
                                [| box sequence |]
                                token

                        let covered =
                            match entry with
                            | [] -> sequence = 0L && audit.Head.EntryHash = EntryHash.zero
                            | row :: _ ->
                                EntryHash.ofBytes (DatabaseSession.value<byte array> 0 row) =
                                    Some audit.Head.EntryHash

                        return
                            if covered then
                                FullAuditRecord.Completed audit
                            else
                                FullAuditRecord.BeyondLedger
                    | _ -> return FullAuditRecord.Unverified
            })

    /// The last entry of the stored ledger, or genesis when it holds none.
    let private storedHead connection token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT sequence, entry_hash FROM claimgrind.ledger ORDER BY sequence DESC LIMIT 1"
                    [||]
                    token

            return
                match rows with
                | [] -> LedgerPosition.genesis
                | row :: _ ->
                    match
                        Sequence.create (DatabaseSession.value<int64> 0 row),
                        EntryHash.ofBytes (DatabaseSession.value<byte array> 1 row)
                    with
                    | Some sequence, Some hash -> LedgerPosition.create sequence hash
                    | _ -> raise (RecordCorruptException "The stored ledger head is malformed.")
        }

    /// Records a completed full verification, signed with the ledger key. A run that passed
    /// covered the position it verified; one that diverged covered the stored ledger as it was.
    let recordFull
        (source: NpgsqlDataSource)
        (installation: Installation)
        (signer: LedgerSigningKey)
        (observedAt: DateTimeOffset)
        (verified: LedgerPosition option)
        (finding: VerificationFinding option)
        token
        =
        DatabaseSession.transaction
            source
            Data.IsolationLevel.ReadCommitted
            token
            (fun connection transaction ->
                task {
                    let! head =
                        match verified with
                        | Some position -> Threading.Tasks.Task.FromResult position
                        | None -> storedHead connection token

                    let audit =
                        {
                            ObservedAt = FullAuditAttestation.instant observedAt
                            Head = head
                            Diverged = finding
                        }

                    let keyId = signer.KeyId

                    let signature =
                        signer.Sign(
                            FullAuditAttestation.digest keyId installation.InstallationId audit
                        )

                    let! _ =
                        DatabaseSession.rows
                            connection
                            "SELECT claimgrind.record_full_audit($1,$2,$3,$4,$5,$6,$7)"
                            [|
                                box FullAuditAttestation.Format
                                box keyId
                                box audit.ObservedAt
                                box (Sequence.value head.Sequence)
                                box (EntryHash.toBytes head.EntryHash)
                                DatabaseSession.parameter (
                                    finding |> Option.map VerificationFinding.token
                                )
                                box signature
                            |]
                            token

                    do! DatabaseSession.commit transaction token
                })
