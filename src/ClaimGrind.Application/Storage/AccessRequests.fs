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

    let pending (tx: ReadTx) principal =
        task {
            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    "SELECT 1 FROM claimgrind.access_request WHERE principal_key=$1 AND last_seen >= $2"
                    [|
                        box (PrincipalKey.naturalKey principal)
                        box (AccessRequest.cutoff tx.ObservedAt)
                    |]
                    tx.CancellationToken

            return not rows.IsEmpty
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

    let refresh connection principal (claims: RequesterClaims) observed token =
        task {
            // The capacity lock follows the write head and principal locks.
            let! _ =
                DatabaseSession.execute
                    connection
                    "SELECT pg_advisory_xact_lock(173702,0)"
                    [||]
                    token

            let hint value =
                DatabaseSession.parameter (value |> Option.map PartyName.format)

            let! changed =
                DatabaseSession.execute
                    connection
                    "INSERT INTO claimgrind.access_request(principal_kind,issuer,subject,first_seen,last_seen,name,preferred_username,email,email_verified,principal_key) VALUES ($1,$2,$3,$4,$4,$5,$6,$7,$8,$9) ON CONFLICT (principal_key) DO UPDATE SET last_seen=greatest(access_request.last_seen,EXCLUDED.last_seen),name=EXCLUDED.name,preferred_username=EXCLUDED.preferred_username,email=EXCLUDED.email,email_verified=EXCLUDED.email_verified WHERE access_request.principal_kind=EXCLUDED.principal_kind AND access_request.issuer=EXCLUDED.issuer AND access_request.subject=EXCLUDED.subject"
                    (Array.append
                        (parameters principal)
                        [|
                            box observed
                            hint claims.Name
                            hint claims.PreferredUsername
                            hint claims.Email
                            box claims.EmailVerified
                            box (PrincipalKey.naturalKey principal)
                        |])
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

    let page connection (query: PageQuery) token =
        task {
            let seen, key =
                match query.After with
                | Some after -> Some after.LastSeen, Some after.PrincipalKey
                | None -> None, None

            let! rows =
                DatabaseSession.rows
                    connection
                    ("SELECT principal_kind,issuer,subject,first_seen,last_seen,name,preferred_username,email,email_verified,principal_key FROM claimgrind.access_request WHERE NOT ("
                     + expiredPredicate ""
                     + ") AND ($2::timestamptz IS NULL OR last_seen<$2 OR (last_seen=$2 AND principal_key>$3)) ORDER BY last_seen DESC,principal_key LIMIT $4")
                    [|
                        box (AccessRequest.cutoff query.ObservedAt)
                        DatabaseSession.parameter seen
                        DatabaseSession.parameter key
                        box (query.Limit + 1)
                    |]
                    token

            let items =
                rows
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

            let visible = List.truncate query.Limit items

            return
                ({
                    Items = visible
                    Next =
                        if items.Length > query.Limit then
                            List.tryLast visible
                            |> Option.map (fun value ->
                                {
                                    AccessRequestPosition.LastSeen = value.LastSeen
                                    PrincipalKey = PrincipalKey.naturalKey value.Principal
                                })
                        else
                            None
                }
                : Page<AccessRequest, AccessRequestPosition>)
        }
