-- Owner-level append-only guards, executed by SchemaTests after the runtime scenarios.
\set ON_ERROR_STOP 1
\set QUIET 1

CREATE FUNCTION pg_temp.expect(label text, statement text, expected text)
RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    BEGIN
        EXECUTE statement;
    EXCEPTION WHEN OTHERS THEN
        IF SQLSTATE = expected THEN
            RAISE NOTICE 'PASS % (%)', label, expected;
            RETURN;
        END IF;
        RAISE EXCEPTION 'FAIL % expected % got %: %', label, expected, SQLSTATE, SQLERRM;
    END;
    RAISE EXCEPTION 'FAIL % expected % but the statement succeeded', label, expected;
END;
$$;

SELECT pg_temp.expect('owner cannot rewrite ledger metadata',
    $s$UPDATE claimgrind.ledger SET actor_id = 'a0000000-0000-4000-8000-000000000009'
       WHERE sequence = 2$s$, 'CC003');
SELECT pg_temp.expect('owner cannot replace private contents',
    $s$UPDATE claimgrind.ledger_compartments SET payload = '\x00', nonce = NULL, nonce_fingerprint = NULL WHERE owner_kind='FAMILY'$s$,
    'CC003');
SELECT pg_temp.expect('owner cannot clear a person profile payload',
    $s$UPDATE claimgrind.ledger_compartments SET payload = NULL, nonce = NULL, nonce_fingerprint = NULL WHERE owner_kind='PROFILE'$s$,
    'CC003');
SELECT pg_temp.expect('owner cannot delete a ledger row',
    'DELETE FROM claimgrind.ledger WHERE sequence = 1', 'CC003');
SELECT pg_temp.expect('owner cannot truncate the ledger',
    'TRUNCATE claimgrind.ledger CASCADE', 'CC003');
SELECT (SELECT sequence FROM claimgrind.ledger_head) = (SELECT max(sequence) FROM claimgrind.ledger)
   AND (SELECT entry_hash FROM claimgrind.ledger_head)
       = (SELECT entry_hash FROM claimgrind.ledger ORDER BY sequence DESC LIMIT 1)
   AS head_matches \gset
\if :head_matches
\echo PASS head equals the last ledger row
\else
\echo FAIL head differs from the last ledger row
\quit 3
\endif
\echo PASS owner scenarios complete
