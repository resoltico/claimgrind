namespace ClaimGrind.Application.Storage

open ClaimGrind.Application.Verification

open ClaimGrind.Application.Reads

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open System
open System.Threading
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

/// Operational expiry is independent of ledger order. Each locked candidate is rechecked before deletion.
module internal Housekeeping =
    let DefaultBatch = 128
    let MaximumBatch = 1000

    let private pruneOrdinary
        (source: NpgsqlDataSource)
        installation
        limit
        (token: CancellationToken)
        =
        if limit < 1 || limit > MaximumBatch then
            invalidArg (nameof limit) "Use a bounded positive housekeeping batch."

        DatabaseSession.transaction
            source
            Data.IsolationLevel.ReadCommitted
            token
            (fun connection transaction ->
                task {
                    let! _ = Transactions.configure connection Transactions.timeouts token
                    FailureDiagnostics.phase FailurePhase.Housekeeping
                    do! Baseline.requireExpected installation connection token
                    let! instant = SessionRows.now connection token
                    // Acquire the browser order before ticket rows, without taking the head here.
                    do! SessionRows.pruneResults connection instant token
                    do! SessionRows.pruneFlows connection instant token

                    let sessionsSql =
                        "WITH candidates AS MATERIALIZED (SELECT session_key FROM claimgrind.sessions WHERE "
                        + SessionRows.expiredPredicate
                        + " ORDER BY absolute_expiry,session_key LIMIT $2 FOR UPDATE SKIP LOCKED), deleted AS (DELETE FROM claimgrind.sessions s USING candidates c WHERE s.session_key=c.session_key AND "
                        + SessionRows.expiredPredicate
                        + " RETURNING 1) SELECT count(*) FROM deleted"

                    let! sessions =
                        DatabaseSession.rows
                            connection
                            sessionsSql
                            [| box instant; box limit |]
                            token

                    let! requests =
                        DatabaseSession.rows
                            connection
                            ("WITH candidates AS MATERIALIZED (SELECT issuer,principal_kind,subject FROM claimgrind.access_request WHERE "
                             + AccessRequests.expiredPredicate ""
                             + " ORDER BY last_seen,issuer,principal_kind,subject LIMIT $2 FOR UPDATE SKIP LOCKED), deleted AS (DELETE FROM claimgrind.access_request a USING candidates c WHERE (a.issuer,a.principal_kind,a.subject)=(c.issuer,c.principal_kind,c.subject) AND "
                             + AccessRequests.expiredPredicate "a."
                             + " RETURNING 1) SELECT count(*) FROM deleted")
                            [| box (AccessRequest.cutoff instant); box limit |]
                            token

                    let! _ = DisclosureStorage.prune connection instant token

                    do! DatabaseSession.commit transaction token

                    return
                        {
                            ObservedAt = instant
                            SessionsDeleted = DatabaseSession.value<int64> 0 sessions.Head
                            AccessRequestsDeleted = DatabaseSession.value<int64> 0 requests.Head
                        }
                })

    let private pruneDigests source installation limit dateAt token =
        DatabaseSession.transaction
            source
            Data.IsolationLevel.ReadCommitted
            token
            (fun connection transaction ->
                task {
                    let! _ = Transactions.configure connection Transactions.timeouts token
                    do! Baseline.requireExpected installation connection token
                    let! _, observed = Transactions.head connection token
                    let cutoff = ReminderDigest.retainFrom (dateAt observed)

                    let! _ =
                        DatabaseSession.execute
                            connection
                            "SELECT claimgrind.prune_digest_attempts($1,$2)"
                            [| box cutoff; box limit |]
                            token

                    do! DatabaseSession.commit transaction token
                })

    let prune source installation limit dateAt token =
        task {
            let! report = pruneOrdinary source installation limit token
            do! pruneDigests source installation limit dateAt token
            return report
        }
