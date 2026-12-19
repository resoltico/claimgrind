-- The administration login holds the operator append and rewrites rebuildable projections, yet
-- owns nothing. Executed by SchemaTests as claimgrind_admin after the owner scenarios.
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

SELECT pg_temp.expect('admin cannot disable ledger triggers',
    'ALTER TABLE claimgrind.ledger DISABLE TRIGGER ALL', '42501');
SELECT pg_temp.expect('admin cannot disable an effect guard',
    'ALTER TABLE claimgrind.ledger_effects DISABLE TRIGGER effects_guard_rows', '42501');
SELECT pg_temp.expect('admin cannot alter the ledger',
    'ALTER TABLE claimgrind.ledger DROP CONSTRAINT ledger_pkey', '42501');
SELECT pg_temp.expect('admin cannot truncate the ledger',
    'TRUNCATE claimgrind.ledger CASCADE', '42501');
SELECT pg_temp.expect('admin cannot truncate a projection',
    'TRUNCATE claimgrind.cases CASCADE', '42501');
SELECT pg_temp.expect('admin cannot add a trigger to a projection',
    'CREATE TRIGGER probe BEFORE INSERT ON claimgrind.cases FOR EACH ROW EXECUTE FUNCTION claimgrind.immutable_ledger_row()', '42501');
SELECT pg_temp.expect('admin cannot become the owner',
    'SET ROLE claimgrind_owner', '42501');
SELECT pg_temp.expect('admin cannot suspend triggers by replication role',
    'SET session_replication_role = replica', '42501');
SELECT pg_temp.expect('admin cannot read the ledger seal key',
    'SELECT seal_key FROM claimgrind.ledger_seal', '42501');
SELECT pg_temp.expect('admin cannot replace the pinned ledger key',
    $s$UPDATE claimgrind.installation SET ledger_public_key = '\x00'$s$, '42501');
SELECT pg_temp.expect('admin cannot change the installation format',
    'UPDATE claimgrind.installation SET installation_format = installation_format', '42501');
SELECT pg_temp.expect('admin cannot insert ledger rows directly',
    'INSERT INTO claimgrind.ledger DEFAULT VALUES', '42501');
SELECT pg_temp.expect('admin cannot move the ledger head',
    'UPDATE claimgrind.ledger_head SET sequence = sequence', '42501');
SELECT pg_temp.expect('admin cannot delete attachment payloads',
    'DELETE FROM claimgrind.attachment_blobs', '42501');
SELECT pg_temp.expect('admin cannot open the attachment repair gate',
    'INSERT INTO claimgrind.attachment_repair_gate VALUES (pg_current_xact_id())', '42501');
SELECT pg_temp.expect('admin cannot append with actor authority',
    'SELECT claimgrind.append_operation(NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL)', '42501');
SELECT pg_temp.expect('admin cannot call the unchecked append body',
    'SELECT claimgrind.accept_operation(NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL)', '42501');
SELECT pg_temp.expect('admin cannot clear erased contents directly',
    $s$SELECT claimgrind.clear_owner('FAMILY', 'a0000000-0000-4000-8000-000000000001')$s$, '42501');
SELECT pg_temp.expect('admin cannot weaken the operator append',
    'ALTER FUNCTION claimgrind.append_operator_operation(uuid,bigint,bytea,bytea,smallint,uuid,timestamptz,text,text,jsonb,jsonb,jsonb,bytea,bytea) SECURITY INVOKER', '42501');
SELECT pg_temp.expect('admin cannot create objects in the schema',
    'CREATE TABLE claimgrind.probe(value integer)', '42501');
SELECT pg_temp.expect('admin cannot create objects in public',
    'CREATE TABLE public.probe(value integer)', '42501');
SELECT pg_temp.expect('admin cannot relabel the schema',
    $s$COMMENT ON SCHEMA claimgrind IS 'probe'$s$, '42501');
\echo PASS admin scenarios complete
