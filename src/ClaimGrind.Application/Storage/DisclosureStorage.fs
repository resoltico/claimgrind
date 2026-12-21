namespace ClaimGrind.Application.Storage

open System
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain

module internal DisclosureStorage =
    let private kind = Vocabulary.token DisclosureKind.vocabulary

    let private parameter project value =
        value |> Option.map project |> DatabaseSession.parameter

    /// A disclosure row as storage holds it: the exact values the writer signs and verify recomputes.
    type StoredDisclosure =
        {
            EventId: Guid
            RecordedAt: DateTimeOffset
            ActorId: Guid
            Kind: string
            CaseId: Guid option
            AttachmentId: Guid option
            Outcome: string
            ExportQuery: string option
            ExportFiltered: bool option
            ExportPaged: bool option
            ExportOrder: string option
            ExportGrouping: string option
            ExportRowCount: int option
            DisclosedCount: int option
            DisclosedCases: Guid array option
            DisclosedPeople: Guid array option
        }

    /// A chain position: the gap-free row id and the hash that commits to every row up to it.
    type DisclosurePosition = { Id: int64; Hash: byte array }

    module DisclosureChain =
        let private eventDomain =
            Text.Encoding.ASCII.GetBytes "claimgrind disclosure event v1"

        let private sealDomain =
            Text.Encoding.ASCII.GetBytes "claimgrind disclosure seal v2"

        let private linkDomain =
            Text.Encoding.ASCII.GetBytes "claimgrind disclosure link v2"

        let private chainDomain =
            Text.Encoding.ASCII.GetBytes "claimgrind disclosure chain v1"

        /// Genesis: position 0 with 32 zero bytes, as storage creates the head.
        let genesis = { Id = 0L; Hash = Array.zeroCreate 32 }

        /// SHA-256 over a length-prefixed encoding of the installation and every stored value.
        /// Times are UTC ticks, which hold PostgreSQL's microseconds exactly.
        let digest (installation: Guid) (row: StoredDisclosure) =
            use stream = new IO.MemoryStream()
            use writer = new IO.BinaryWriter(stream)

            let text (value: string) =
                let bytes = Text.Encoding.UTF8.GetBytes value
                writer.Write bytes.Length
                writer.Write bytes

            let optional write value =
                match value with
                | None -> writer.Write 0uy
                | Some value ->
                    writer.Write 1uy
                    write value

            let guid (value: Guid) = text (value.ToString "D")

            let guids (values: Guid array) =
                writer.Write values.Length
                Array.iter guid values

            writer.Write eventDomain
            guid installation
            guid row.EventId
            writer.Write row.RecordedAt.UtcTicks
            guid row.ActorId
            text row.Kind
            optional guid row.CaseId
            optional guid row.AttachmentId
            text row.Outcome
            optional text row.ExportQuery
            optional (fun (value: bool) -> writer.Write value) row.ExportFiltered
            optional (fun (value: bool) -> writer.Write value) row.ExportPaged
            optional text row.ExportOrder
            optional text row.ExportGrouping
            optional (fun (value: int) -> writer.Write value) row.ExportRowCount
            optional (fun (value: int) -> writer.Write value) row.DisclosedCount
            optional guids row.DisclosedCases
            optional guids row.DisclosedPeople
            writer.Flush()
            Security.Cryptography.SHA256.HashData(stream.ToArray())

        /// What the writer signs and seals for one row: SHA-256 over the installation, the row's
        /// chain id, the previous hash and the content digest. Re-linking rows changes it.
        let signedLink
            (installation: Guid)
            (id: int64)
            (previous: byte array)
            (digest: byte array)
            =
            let position = Array.zeroCreate<byte> 8
            Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(Span position, id)

            Security.Cryptography.SHA256.HashData(
                Array.concat
                    [ linkDomain; installation.ToByteArray(true); position; previous; digest ]
            )

        /// The seal storage requires: HMAC under the ledger seal key over the signed link,
        /// domain-separated from entries.
        let seal (signer: LedgerSigningKey) (signedLink: byte array) =
            signer.Seal(Array.append sealDomain signedLink)

        /// The link storage computes when it appends; verify recomputes it independently.
        let link (previous: byte array) (digest: byte array) =
            Security.Cryptography.SHA256.HashData(Array.concat [ chainDomain; previous; digest ])

    let private stored eventId recordedAt (event: DisclosureEvent) =
        let selection =
            event.Export |> Option.map (fun (value: DisclosureExport) -> value.Selection)

        {
            EventId = eventId
            RecordedAt = recordedAt
            ActorId = ActorId.value event.ActorId
            Kind = kind event.Kind
            CaseId = event.CaseId |> Option.map CaseId.value
            AttachmentId = event.AttachmentId |> Option.map AttachmentId.value
            Outcome = Vocabulary.token DisclosureOutcome.vocabulary event.Outcome
            ExportQuery =
                event.Export
                |> Option.map (fun value -> DisclosureExportQuery.token value.Query)
            ExportFiltered = selection |> Option.map _.Filtered
            ExportPaged = selection |> Option.map _.Paged
            ExportOrder =
                selection
                |> Option.bind _.Order
                |> Option.map (Vocabulary.token CaseListOrder.vocabulary)
            ExportGrouping =
                selection
                |> Option.bind _.Grouping
                |> Option.map (Vocabulary.token CaseGrouping.vocabulary)
            ExportRowCount =
                event.Export |> Option.map (fun (value: DisclosureExport) -> value.RowCount)
            DisclosedCount =
                event.Page |> Option.map (fun (page: DisclosurePageEvidence) -> page.RowCount)
            DisclosedCases =
                event.Page
                |> Option.map (fun (page: DisclosurePageEvidence) ->
                    page.Cases |> List.map CaseId.value |> List.toArray)
            DisclosedPeople =
                event.Page
                |> Option.map (fun (page: DisclosurePageEvidence) ->
                    page.People |> List.map ActorId.value |> List.toArray)
        }

    /// Signs, seals and appends one disclosure in the caller's transaction, and returns its chain
    /// position for the witness. The time is the database clock, read in this transaction.
    let append
        connection
        (signer: LedgerSigningKey)
        (installation: Guid)
        (event: DisclosureEvent)
        token
        =
        task {
            let! clock = DatabaseSession.rows connection "SELECT clock_timestamp()" [||] token
            let recordedAt = DatabaseSession.instant 0 (List.exactlyOne clock)
            let row = stored (Guid.NewGuid()) recordedAt event
            let digest = DisclosureChain.digest installation row

            let! locked =
                DatabaseSession.rows
                    connection
                    "SELECT head_id,head_hash FROM claimgrind.lock_disclosure_head()"
                    [||]
                    token

            let head = List.exactlyOne locked
            let id = DatabaseSession.value<int64> 0 head + 1L
            let previous = DatabaseSession.value<byte array> 1 head
            let link = DisclosureChain.signedLink installation id previous digest

            let! appended =
                DatabaseSession.rows
                    connection
                    "SELECT appended_id,appended_hash FROM claimgrind.append_disclosure($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15::uuid[],$16::uuid[],$17,$18,$19,$20,$21)"
                    [|
                        box row.EventId
                        box row.RecordedAt
                        box row.ActorId
                        box row.Kind
                        DatabaseSession.parameter row.CaseId
                        DatabaseSession.parameter row.AttachmentId
                        box row.Outcome
                        DatabaseSession.parameter row.ExportQuery
                        DatabaseSession.parameter row.ExportFiltered
                        DatabaseSession.parameter row.ExportPaged
                        DatabaseSession.parameter row.ExportOrder
                        DatabaseSession.parameter row.ExportGrouping
                        DatabaseSession.parameter row.ExportRowCount
                        DatabaseSession.parameter row.DisclosedCount
                        DatabaseSession.parameter row.DisclosedCases
                        DatabaseSession.parameter row.DisclosedPeople
                        box id
                        box previous
                        box digest
                        box (signer.Sign link)
                        box (DisclosureChain.seal signer link)
                    |]
                    token

            let position = List.exactlyOne appended

            return
                {
                    Id = DatabaseSession.value<int64> 0 position
                    Hash = DatabaseSession.value<byte array> 1 position
                }
        }

    /// The primary's chain head, which bounds a witness anchor the primary itself acknowledged.
    let head connection token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT id,entry_hash FROM claimgrind.disclosure_head WHERE singleton"
                    [||]
                    token

            let row = List.exactlyOne rows

            return
                {
                    Id = DatabaseSession.value<int64> 0 row
                    Hash = DatabaseSession.value<byte array> 1 row
                }
        }

    let prune connection observedAt token =
        DatabaseSession.execute
            connection
            "SELECT claimgrind.prune_disclosure_trail($1,$2)"
            [|
                box (DisclosureTrail.cutoff observedAt)
                box DisclosureTrail.retentionMonths
            |]
            token

    let private corrupt () =
        raise (RecordCorruptException "Invalid stored disclosure event.")

    let private event row =
        let optional vocabulary ordinal =
            DatabaseSession.optional<string> ordinal row
            |> Option.map (DatabaseSession.admitted (Vocabulary.tryParse vocabulary))

        let order = optional CaseListOrder.vocabulary 10
        let grouping = optional CaseGrouping.vocabulary 11

        let export =
            match
                optional DisclosureExportQuery.vocabulary 7,
                DatabaseSession.optional<bool> 8 row,
                DatabaseSession.optional<bool> 9 row,
                DatabaseSession.optional<int> 12 row
            with
            | None, None, None, None when order.IsNone && grouping.IsNone -> None
            | Some query, Some filtered, Some paged, Some count when count >= 0 ->
                Some
                    {
                        Query = query
                        Selection =
                            {
                                Filtered = filtered
                                Paged = paged
                                Order = order
                                Grouping = grouping
                            }
                        RowCount = count
                    }
            | _ -> corrupt ()

        let page =
            match
                DatabaseSession.optional<int> 13 row,
                DatabaseSession.optional<Guid array> 14 row,
                DatabaseSession.optional<Guid array> 15 row
            with
            | None, None, None -> None
            | Some count, Some cases, Some people ->
                Some(
                    DisclosurePageEvidence.create
                        count
                        (cases |> Array.map (DatabaseSession.admitted CaseId.create) |> Array.toList)
                        (people
                         |> Array.map (DatabaseSession.admitted ActorId.create)
                         |> Array.toList)
                )
            | _ -> corrupt ()

        {
            RecordedDisclosure.Id = DatabaseSession.value<int64> 0 row
            RecordedAt = DatabaseSession.instant 1 row
            Event =
                {
                    ActorId =
                        DatabaseSession.value<Guid> 2 row |> DatabaseSession.admitted ActorId.create
                    Kind =
                        DatabaseSession.value<string> 3 row
                        |> DatabaseSession.admitted (Vocabulary.tryParse DisclosureKind.vocabulary)
                    CaseId =
                        DatabaseSession.optional<Guid> 4 row
                        |> Option.map (DatabaseSession.admitted CaseId.create)
                    AttachmentId =
                        DatabaseSession.optional<Guid> 5 row
                        |> Option.map (DatabaseSession.admitted AttachmentId.create)
                    Outcome =
                        DatabaseSession.value<string> 6 row
                        |> DatabaseSession.admitted (
                            Vocabulary.tryParse DisclosureOutcome.vocabulary
                        )
                    Export = export
                    Page = page
                }
        }

    let upperBound (tx: ReadTx) =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    "SELECT claimgrind.disclosure_trail_upper_bound()"
                    [||]
                    tx.CancellationToken

            return DatabaseSession.value<int64> 0 rows.Head
        }

    let page (tx: ReadTx) (request: DisclosureTrailRequest) before throughId limit =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    ("SELECT id,recorded_at,actor_id,kind,case_id,attachment_id,outcome,export_query,export_filtered,export_paged,export_order,export_grouping,export_row_count,disclosed_count,disclosed_cases,disclosed_people"
                     + " FROM claimgrind.read_disclosure_trail($1::uuid,$2::uuid,$3::text,$4::timestamptz,$5::timestamptz,$6::timestamptz,$7::bigint,$8::bigint,$9::integer)"
                     + " ORDER BY recorded_at DESC,id DESC")
                    [|
                        parameter ActorId.value request.ActorId
                        parameter CaseId.value request.CaseId
                        parameter kind request.Kind
                        parameter
                            (fun (instant: DateTimeOffset) -> instant.ToUniversalTime())
                            request.From
                        parameter
                            (fun (instant: DateTimeOffset) -> instant.ToUniversalTime())
                            request.Until
                        parameter fst before
                        parameter snd before
                        box throughId
                        box limit
                    |]
                    tx.CancellationToken

            return List.map event rows
        }
