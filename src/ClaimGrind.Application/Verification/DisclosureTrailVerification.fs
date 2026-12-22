namespace ClaimGrind.Application.Verification

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Storage.DisclosureStorage

/// Checks the disclosure trail against its own chain, the pinned ledger key and the witness anchor.
/// An owner-level attacker can rewrite rows and recompute hashes, but cannot sign without the
/// ledger key, cannot move the witness anchor back, and cannot shorten a chain that is anchored.
module internal DisclosureTrailVerification =
    /// The append window storage enforces; ids follow commit order, so times can lag by this much.
    let private appendWindow = TimeSpan.FromMinutes 5.

    let private batch = 1024

    type private TrailRow =
        {
            Id: int64
            Stored: StoredDisclosure
            Digest: byte array
            Signature: byte array
            Previous: byte array
            Entry: byte array
        }

    let private columns =
        "id,recorded_at,actor_id,kind,case_id,attachment_id,outcome,export_query,export_filtered,export_paged,export_order,export_grouping,export_row_count,disclosed_count,disclosed_cases,disclosed_people,event_id,content_digest,signature,previous_hash,entry_hash"

    let private trailRow row =
        {
            Id = DatabaseSession.value<int64> 0 row
            Stored =
                {
                    RecordedAt = DatabaseSession.instant 1 row
                    ActorId = DatabaseSession.value<Guid> 2 row
                    Kind = DatabaseSession.value<string> 3 row
                    CaseId = DatabaseSession.optional<Guid> 4 row
                    AttachmentId = DatabaseSession.optional<Guid> 5 row
                    Outcome = DatabaseSession.value<string> 6 row
                    ExportQuery = DatabaseSession.optional<string> 7 row
                    ExportFiltered = DatabaseSession.optional<bool> 8 row
                    ExportPaged = DatabaseSession.optional<bool> 9 row
                    ExportOrder = DatabaseSession.optional<string> 10 row
                    ExportGrouping = DatabaseSession.optional<string> 11 row
                    ExportRowCount = DatabaseSession.optional<int> 12 row
                    DisclosedCount = DatabaseSession.optional<int> 13 row
                    DisclosedCases = DatabaseSession.optional<Guid array> 14 row
                    DisclosedPeople = DatabaseSession.optional<Guid array> 15 row
                    EventId = DatabaseSession.value<Guid> 16 row
                }
            Digest = DatabaseSession.value<byte array> 17 row
            Signature = DatabaseSession.value<byte array> 18 row
            Previous = DatabaseSession.value<byte array> 19 row
            Entry = DatabaseSession.value<byte array> 20 row
        }

    let private equal (left: byte array) (right: byte array) =
        Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            ReadOnlySpan left,
            ReadOnlySpan right
        )

    let private diverged finding =
        Error
            {
                Sequence = None
                Finding = finding
                Attachment = None
            }

    /// Each row's content digest and its signature over the row's link, checked in parallel with one
    /// verifier per thread.
    let private authentic installation (verifier: LedgerVerifier) (rows: TrailRow array) =
        let mutable failed = 0

        Parallel.For(
            0,
            rows.Length,
            (fun () -> LedgerVerifier.admit verifier.PublicKey |> Option.get),
            (fun index _ (local: LedgerVerifier) ->
                let row = rows[index]

                if
                    not (equal (DisclosureChain.digest installation row.Stored) row.Digest)
                    || not (
                        local.Verifies(
                            DisclosureChain.signedLink installation row.Id row.Previous row.Digest,
                            row.Signature
                        )
                    )
                then
                    Interlocked.Exchange(&failed, 1) |> ignore

                local),
            ignore
        )
        |> ignore

        failed = 0

    /// The witness's record of this trail and of the ledger, bounded when it is read. Ids follow
    /// commit order and acknowledgements follow commits, so every witnessed position up to
    /// `Through`, and the anchored ledger position, belong to rows committed before the read: read
    /// it before the primary snapshot opens.
    [<NoComparison; NoEquality>]
    type Witnessed =
        {
            Source: NpgsqlDataSource
            Generation: int
            Through: int64
            LedgerSequence: int64
            LedgerHash: byte array
            /// The primary's flushed position, when given, is behind one it acknowledged.
            Behind: bool
            /// The ledger public key the register pinned when it enrolled.
            LedgerPublicKey: byte array
        }

    /// The witness's current anchors for this installation, or nothing when it is not enrolled.
    /// With the primary's flushed position, also whether the primary is behind an acknowledged one.
    let witnessed (witness: NpgsqlDataSource) (installation: Guid) (flushed: string option) token =
        task {
            use! connection = witness.OpenConnectionAsync(token)

            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT trail_generation,through,ledger_sequence,ledger_hash,behind,ledger_public_key FROM claimgrind_witness.anchor($1,$2::pg_lsn)"
                    [| box installation; DatabaseSession.parameter flushed |]
                    token

            return
                rows
                |> List.tryExactlyOne
                |> Option.map (fun row ->
                    {
                        Source = witness
                        Generation = DatabaseSession.value<int> 0 row
                        Through = DatabaseSession.value<int64> 1 row
                        LedgerSequence = DatabaseSession.value<int64> 2 row
                        LedgerHash = DatabaseSession.value<byte array> 3 row
                        Behind = DatabaseSession.value<bool> 4 row
                        LedgerPublicKey = DatabaseSession.value<byte array> 5 row
                    })
        }

    /// The restores accepted at the witness under a recorded gap, oldest first.
    let acceptedGaps (witness: NpgsqlDataSource) (installation: Guid) token =
        task {
            use! connection = witness.OpenConnectionAsync(token)

            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT activation,activated_at,reason,waived_sequence,waived_hash,waived_disclosures FROM claimgrind_witness.accepted_gaps($1)"
                    [| box installation |]
                    token

            return
                rows
                |> List.map (fun row ->
                    let reason =
                        match RestoreGapReason.tryParse (DatabaseSession.value<string> 2 row) with
                        | Some reason -> reason
                        | None -> raise (RecordCorruptException "Unknown witness gap reason.")

                    let waived =
                        match
                            DatabaseSession.optional<int64> 3 row,
                            DatabaseSession.optional<byte array> 4 row
                        with
                        | None, None -> None
                        | Some sequence, Some hash ->
                            match
                                ClaimGrind.Domain.Sequence.create sequence,
                                ClaimGrind.Domain.EntryHash.ofBytes hash
                            with
                            | Some sequence, Some hash ->
                                Some(ClaimGrind.Domain.LedgerPosition.create sequence hash)
                            | _ -> raise (RecordCorruptException "Invalid waived witness anchor.")
                        | _ -> raise (RecordCorruptException "Invalid waived witness anchor.")

                    {
                        Activation = DatabaseSession.value<Guid> 0 row
                        ActivatedAt = DatabaseSession.instant 1 row
                        Reason = reason
                        Waived = waived
                        WaivedDisclosures = DatabaseSession.value<int64> 5 row
                    })
        }

    /// The anchor corrections recorded at the witness, oldest first.
    let anchorCorrections (witness: NpgsqlDataSource) (installation: Guid) token =
        task {
            use! connection = witness.OpenConnectionAsync(token)

            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT correction,corrected_at,reason,waived_sequence,waived_hash,waived_disclosures FROM claimgrind_witness.anchor_corrections($1)"
                    [| box installation |]
                    token

            return
                rows
                |> List.map (fun row ->
                    let waived =
                        match
                            ClaimGrind.Domain.Sequence.create (DatabaseSession.value<int64> 3 row),
                            ClaimGrind.Domain.EntryHash.ofBytes (
                                DatabaseSession.value<byte array> 4 row
                            )
                        with
                        | Some sequence, Some hash ->
                            ClaimGrind.Domain.LedgerPosition.create sequence hash
                        | _ -> raise (RecordCorruptException "Invalid corrected witness anchor.")

                    {
                        Correction = DatabaseSession.value<int64> 0 row
                        CorrectedAt = DatabaseSession.instant 1 row
                        Reason = DatabaseSession.value<string> 2 row
                        Waived = waived
                        WaivedDisclosures = DatabaseSession.value<int64> 5 row
                    })
        }

    /// Each trail generation a correction or gap restore superseded, with its newest position at or
    /// before the one kept then.
    let private supersededTrails (witness: NpgsqlDataSource) (installation: Guid) token =
        task {
            use! connection = witness.OpenConnectionAsync(token)

            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT trail_generation,held_through FROM claimgrind_witness.superseded_trails($1)"
                    [| box installation |]
                    token

            return
                rows
                |> List.map (fun row ->
                    DatabaseSession.value<int> 0 row, DatabaseSession.value<int64> 1 row)
        }

    /// Witnessed positions of a trail generation in (lower, upper], in id order.
    let private positions installation (witness: Witnessed) (generation: int) lower upper token =
        task {
            if upper <= lower then
                return []
            else
                use! connection = witness.Source.OpenConnectionAsync(token)

                let! rows =
                    DatabaseSession.rows
                        connection
                        "SELECT id,entry_hash FROM claimgrind_witness.positions($1,$2,$3,$4)"
                        [| box installation; box generation; box lower; box upper |]
                        token

                return
                    rows
                    |> List.map (fun row ->
                        DatabaseSession.value<int64> 0 row, DatabaseSession.value<byte array> 1 row)
        }

    /// Whether the register still holds the newest position the witness anchored in its current
    /// trail generation, with the hash the witness recorded: a few indexed reads, so the writer
    /// checks it before it is ready and never extends a trail the witness does not anchor. Only
    /// retention pruning removes that position legitimately, and it always keeps a signed boundary
    /// row recorded before the retention cutoff; so a trail that no longer holds the position
    /// passes only when its oldest row is such a boundary at `observedAt`, the rule and clock the
    /// full verification applies to the first retained row.
    let headAnchored
        (connection: NpgsqlConnection)
        (installation: Guid)
        (verifier: LedgerVerifier)
        (witness: Witnessed)
        (observedAt: DateTimeOffset)
        token
        =
        task {
            if witness.Through = 0L then
                return Ok()
            else
                let! rows =
                    DatabaseSession.rows
                        connection
                        "SELECT (SELECT id FROM claimgrind.disclosure_head WHERE singleton),(SELECT min(id) FROM claimgrind.disclosure_trail),(SELECT entry_hash FROM claimgrind.disclosure_trail WHERE id=$1)"
                        [| box witness.Through |]
                        token

                let row = List.exactlyOne rows
                let head = DatabaseSession.value<int64> 0 row
                let oldest = DatabaseSession.optional<int64> 1 row
                let stored = DatabaseSession.optional<byte array> 2 row

                match oldest with
                | _ when head < witness.Through ->
                    return diverged VerificationFinding.DisclosureAnchor
                | None -> return diverged VerificationFinding.DisclosureAnchor
                | Some oldest when witness.Through < oldest ->
                    let! boundary =
                        DatabaseSession.rows
                            connection
                            $"SELECT {columns} FROM claimgrind.disclosure_trail WHERE id=$1"
                            [| box oldest |]
                            token

                    let boundary = boundary |> List.exactlyOne |> trailRow

                    return
                        if
                            boundary.Stored.RecordedAt < DisclosureTrail.cutoff observedAt
                            && equal
                                (DisclosureChain.link boundary.Previous boundary.Digest)
                                boundary.Entry
                            && authentic installation verifier [| boundary |]
                        then
                            Ok()
                        else
                            diverged VerificationFinding.DisclosureAnchor
                | Some _ ->
                    let! anchored =
                        positions
                            installation
                            witness
                            witness.Generation
                            (witness.Through - 1L)
                            witness.Through
                            token

                    return
                        match anchored, stored with
                        | [ _, recorded ], Some stored when equal recorded stored -> Ok()
                        | _ -> diverged VerificationFinding.DisclosureAnchor
        }

    /// Verifies the whole retained trail in the caller's snapshot. `observedAt` is the verifier's
    /// own clock: it decides whether the oldest retained row may stand without its predecessor.
    /// With the witness, every witnessed position from the first retained row on must be in the
    /// trail with the hash the witness recorded.
    let verify
        (connection: NpgsqlConnection)
        (installation: Guid)
        (verifier: LedgerVerifier)
        (witness: Witnessed option)
        (observedAt: DateTimeOffset)
        (token: CancellationToken)
        =
        task {
            let! head = DisclosureStorage.head connection token

            // The current generation up to the newest witnessed position, and every superseded
            // one up to the position kept when it was superseded.
            let! checkedGenerations =
                task {
                    match witness with
                    | None -> return []
                    | Some witness ->
                        let! superseded = supersededTrails witness.Source installation token
                        return (witness.Generation, witness.Through) :: superseded
                }

            let recent = Queue<DateTimeOffset * Guid>()
            let seen = HashSet<Guid>()
            let mutable previous: TrailRow option = None
            let mutable failure = None
            let mutable after = 0L
            let mutable finished = false

            let fail finding =
                if failure.IsNone then
                    failure <- Some finding

            while not finished && failure.IsNone do
                let! rows =
                    DatabaseSession.rows
                        connection
                        $"SELECT {columns} FROM claimgrind.disclosure_trail WHERE id>$1 ORDER BY id LIMIT $2"
                        [| box after; box batch |]
                        token

                let rows = rows |> List.map trailRow |> List.toArray

                if rows.Length < batch then
                    finished <- true

                if rows.Length > 0 then
                    after <- rows[rows.Length - 1].Id

                    if not (authentic installation verifier rows) then
                        fail VerificationFinding.DisclosureTrail

                for row in rows do
                    if failure.IsNone then
                        match previous with
                        | None ->
                            // The first retained row starts at genesis, or is a pruning boundary
                            // that is already past retention.
                            let starts =
                                row.Id = 1L && equal row.Previous DisclosureChain.genesis.Hash

                            if
                                not starts
                                && row.Stored.RecordedAt >= DisclosureTrail.cutoff observedAt
                            then
                                fail VerificationFinding.DisclosureTrail
                        | Some prior ->
                            if
                                row.Id <> prior.Id + 1L
                                || not (equal row.Previous prior.Entry)
                                || row.Stored.RecordedAt < prior.Stored.RecordedAt - appendWindow
                            then
                                fail VerificationFinding.DisclosureTrail

                        if not (equal (DisclosureChain.link row.Previous row.Digest) row.Entry) then
                            fail VerificationFinding.DisclosureTrail

                        // A replayed row must share its predecessor's time window; older replays
                        // fail the ordering check above.
                        while recent.Count > 0
                              && fst (recent.Peek()) <
                                  row.Stored.RecordedAt - appendWindow - appendWindow do
                            seen.Remove(snd (recent.Dequeue())) |> ignore

                        if not (seen.Add row.Stored.EventId) then
                            fail VerificationFinding.DisclosureTrail

                        recent.Enqueue((row.Stored.RecordedAt, row.Stored.EventId))
                        previous <- Some row

                // The chain checks above make this batch gap-free, so a witnessed id indexes it.
                match witness with
                | Some witness when failure.IsNone && rows.Length > 0 ->
                    let first = rows[0].Id

                    for generation, through in checkedGenerations do
                        let! witnessedRows =
                            positions
                                installation
                                witness
                                generation
                                (first - 1L)
                                (min after through)
                                token

                        for id, hash in witnessedRows do
                            if not (equal rows[int (id - first)].Entry hash) then
                                fail VerificationFinding.DisclosureAnchor
                | _ -> ()

            match failure with
            | Some finding -> return diverged finding
            | None ->
                let last =
                    previous
                    |> Option.map (fun row -> row.Id, row.Entry)
                    |> Option.defaultValue (
                        DisclosureChain.genesis.Id,
                        DisclosureChain.genesis.Hash
                    )

                if fst last <> head.Id || not (equal (snd last) head.Hash) then
                    return diverged VerificationFinding.DisclosureTrail
                else if
                    checkedGenerations |> List.exists (fun (_, through) -> through > fst last)
                then
                    // The witness recorded positions the trail no longer holds.
                    return diverged VerificationFinding.DisclosureAnchor
                else
                    return Ok()
        }
