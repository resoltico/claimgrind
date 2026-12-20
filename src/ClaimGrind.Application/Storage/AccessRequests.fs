namespace ClaimGrind.Application.Storage

open System

open ClaimGrind.Application.Reads

open ClaimGrind.Application.Execution

open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

/// Every requester upsert and identity-creating write holds the same transaction-scoped lock.
module internal AccessRequests =
    type PageQuery =
        {
            After: AccessRequestPosition option
            ObservedAt: DateTimeOffset
            Limit: int
        }

    let expiredPredicate alias = $"{alias}last_seen<$1::timestamptz"

    /// The stored columns, in this order, that a row's MAC covers.
    let columns =
        "principal_kind,issuer,subject,first_seen,last_seen,name,preferred_username,email,email_verified,principal_key,mac"

    /// A length-prefixed encoding of every column but the MAC; instants in the microseconds
    /// storage keeps.
    let private canonical (row: obj array) =
        use buffer = new IO.MemoryStream()
        use writer = new IO.BinaryWriter(buffer)

        let text (value: string option) =
            match value with
            | None -> writer.Write 0uy
            | Some value ->
                let bytes = Text.Encoding.UTF8.GetBytes value
                writer.Write 1uy
                writer.Write bytes.Length
                writer.Write bytes

        // Stored rows hold DateTime; a row about to be written holds the DateTimeOffset it binds.
        let instant index =
            let utc =
                match row[index] with
                | :? DateTimeOffset as value -> value.UtcTicks
                | _ -> (DatabaseSession.instant index row).UtcTicks

            writer.Write((utc - utc % 10L - DateTimeOffset.UnixEpoch.UtcTicks) / 10L)

        writer.Write(Text.Encoding.ASCII.GetBytes "claimgrind access request v1")
        text (Some(DatabaseSession.value<string> 0 row))
        text (Some(DatabaseSession.value<string> 1 row))
        text (Some(DatabaseSession.value<string> 2 row))
        instant 3
        instant 4
        text (DatabaseSession.optional<string> 5 row)
        text (DatabaseSession.optional<string> 6 row)
        text (DatabaseSession.optional<string> 7 row)
        writer.Write(DatabaseSession.value<bool> 8 row)
        text (Some(DatabaseSession.value<string> 9 row))
        writer.Flush()
        buffer.ToArray()

    /// The installation's MAC of a row read with `columns`.
    let mac (cipher: InstallationCipher) (row: obj array) = cipher.AccessRequestMac(canonical row)

    /// True when the row's MAC is the installation's MAC of its other columns.
    let private verifies (cipher: InstallationCipher) (row: obj array) =
        match DatabaseSession.optional<byte array> 10 row with
        | Some mac ->
            Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                ReadOnlySpan(cipher.AccessRequestMac(canonical row)),
                ReadOnlySpan mac
            )
        | None -> false

    let pending (tx: ReadTx) principal =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    $"SELECT {columns} FROM claimgrind.access_request WHERE principal_key=$1 AND last_seen >= $2"
                    [|
                        box (PrincipalKey.naturalKey principal)
                        box (AccessRequest.cutoff tx.ObservedAt)
                    |]
                    tx.CancellationToken

            let verified, omitted = rows |> List.partition (verifies tx.Cipher)
            SecurityEvents.report SecurityEvent.AccessRequestUnverified omitted.Length
            return not verified.IsEmpty
        }

    let parameters principal =
        let kind, issuer, subject = PrincipalKey.parts principal

        [|
            box ((Vocabulary.token PrincipalKind.vocabulary) kind)
            box issuer
            box subject
        |]

    let delete connection principal token =
        DatabaseSession.execute
            connection
            "DELETE FROM claimgrind.access_request WHERE principal_kind=$1 AND issuer=$2 AND subject=$3 AND principal_key=$4"
            (Array.append (parameters principal) [| box (PrincipalKey.naturalKey principal) |])
            token

    /// Records or refreshes the requester's row. A stored row that does not verify is replaced as
    /// if absent, so no unverified value survives into a newly authenticated row.
    let refresh
        (cipher: InstallationCipher)
        connection
        principal
        (claims: RequesterClaims)
        observed
        token
        =
        task {
            // The capacity lock follows the write head and principal locks.
            let! _ =
                DatabaseSession.execute
                    connection
                    "SELECT pg_advisory_xact_lock(173702,0)"
                    [||]
                    token

            let key = PrincipalKey.naturalKey principal

            let! existing =
                DatabaseSession.rows
                    connection
                    $"SELECT {columns} FROM claimgrind.access_request WHERE principal_key=$1 FOR UPDATE"
                    [| box key |]
                    token

            let observed: DateTimeOffset = observed

            let firstSeen, lastSeen =
                match existing with
                | [ row ] when verifies cipher row ->
                    DatabaseSession.instant 3 row, max (DatabaseSession.instant 4 row) observed
                | _ -> observed, observed

            let hint value =
                DatabaseSession.parameter (value |> Option.map PartyName.format)

            let values =
                Array.append
                    (parameters principal)
                    [|
                        box firstSeen
                        box lastSeen
                        hint claims.Name
                        hint claims.PreferredUsername
                        hint claims.Email
                        box claims.EmailVerified
                        box key
                    |]

            let mac =
                values
                |> Array.map (function
                    | null -> DBNull.Value :> obj
                    | value -> value)
                |> canonical
                |> cipher.AccessRequestMac

            let! changed =
                DatabaseSession.execute
                    connection
                    "INSERT INTO claimgrind.access_request(principal_kind,issuer,subject,first_seen,last_seen,name,preferred_username,email,email_verified,principal_key,mac) VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11) ON CONFLICT (principal_key) DO UPDATE SET first_seen=EXCLUDED.first_seen,last_seen=EXCLUDED.last_seen,name=EXCLUDED.name,preferred_username=EXCLUDED.preferred_username,email=EXCLUDED.email,email_verified=EXCLUDED.email_verified,mac=EXCLUDED.mac WHERE access_request.principal_kind=EXCLUDED.principal_kind AND access_request.issuer=EXCLUDED.issuer AND access_request.subject=EXCLUDED.subject"
                    (Array.append values [| box mac |])
                    token

            if changed <> 1 then
                raise (
                    RecordCorruptException
                        "Access-request principal key disagrees with its identity."
                )

            let! _ =
                DatabaseSession.execute
                    connection
                    "DELETE FROM claimgrind.access_request WHERE principal_key IN (SELECT principal_key FROM claimgrind.access_request ORDER BY last_seen DESC,principal_key OFFSET $1)"
                    [| box AccessRequest.MaximumRetained |]
                    token

            return ()
        }

    // The inbox already caps membership at AccessRequest.MaximumRetained rows. Witness only identity and last-seen
    // order. Hint edits on the same row can remain live.
    let witness connection observed token =
        let timestamp = DatabaseSession.instantExpression "last_seen"
        let expires = expiredPredicate ""

        let sql =
            $"SELECT jsonb_build_array(principal_key,{timestamp})::text FROM claimgrind.access_request WHERE NOT ({expires}) ORDER BY principal_key"

        DatabaseSession.witness connection sql [| box (AccessRequest.cutoff observed) |] token

    let traversalBasis connection observed token =
        task {
            let expires = expiredPredicate ""
            // One indexed lookup finds the earliest still visible expiry in the current snapshot.
            let sql =
                $"SELECT g.generation,(SELECT last_seen FROM claimgrind.access_request WHERE NOT ({expires}) ORDER BY last_seen LIMIT 1) FROM claimgrind.access_request_generation g"

            let! rows =
                DatabaseSession.rows connection sql [| box (AccessRequest.cutoff observed) |] token

            let row = List.exactlyOne rows

            return
                DatabaseSession.value<int64> 0 row,
                (DatabaseSession.optional<DateTime> 1 row
                 |> Option.map (DateTimeOffset >> AccessRequest.expiresAt))
        }

    /// A page of verified requests. A row that does not verify is omitted from the page but still
    /// counts for its position, so continuation is unchanged.
    let page (cipher: InstallationCipher) connection (query: PageQuery) token =
        task {
            let seen, key =
                match query.After with
                | Some after -> Some after.LastSeen, Some after.PrincipalKey
                | None -> None, None

            let! rows =
                DatabaseSession.rows
                    connection
                    ($"SELECT {columns} FROM claimgrind.access_request WHERE NOT ("
                     + expiredPredicate ""
                     + ") AND ($2::timestamptz IS NULL OR last_seen<$2 OR (last_seen=$2 AND principal_key>$3)) ORDER BY last_seen DESC,principal_key LIMIT $4")
                    [|
                        box (AccessRequest.cutoff query.ObservedAt)
                        DatabaseSession.parameter seen
                        DatabaseSession.parameter key
                        box (query.Limit + 1)
                    |]
                    token

            let position (row: obj array) =
                {
                    AccessRequestPosition.LastSeen = DatabaseSession.instant 4 row
                    PrincipalKey = DatabaseSession.value<string> 9 row
                }

            let window = List.truncate query.Limit rows

            let verified, omitted = window |> List.partition (verifies cipher)
            SecurityEvents.report SecurityEvent.AccessRequestUnverified omitted.Length

            let items =
                verified
                |> List.map (fun row ->
                    let kind =
                        DatabaseSession.value<string> 0 row
                        |> (Vocabulary.tryParse PrincipalKind.vocabulary)
                        |> Option.defaultWith (fun () ->
                            raise (
                                RecordCorruptException "Invalid access-request principal kind."
                            ))

                    let principal =
                        PrincipalKey.ofKind
                            kind
                            (DatabaseSession.value<string> 1 row)
                            (DatabaseSession.value<string> 2 row)
                        |> Result.defaultWith (fun _ ->
                            raise (RecordCorruptException "Invalid access-request principal."))

                    if
                        DatabaseSession.value<string> 9 row <> PrincipalKey.naturalKey principal
                    then
                        raise (
                            RecordCorruptException
                                "Access-request principal key disagrees with its identity."
                        )

                    {
                        AccessRequest.Principal = principal
                        FirstSeen = DatabaseSession.instant 3 row
                        LastSeen = DatabaseSession.instant 4 row
                        Claims =
                            RequesterClaims.admit
                                (DatabaseSession.optional<string> 5 row)
                                (DatabaseSession.optional<string> 6 row)
                                (DatabaseSession.optional<string> 7 row)
                                (DatabaseSession.value<bool> 8 row)
                    })

            return
                ({
                    Items = items
                    Next =
                        if rows.Length > query.Limit then
                            List.tryLast window |> Option.map position
                        else
                            None
                }
                : Page<AccessRequest, AccessRequestPosition>)
        }
