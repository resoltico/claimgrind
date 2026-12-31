-- ClaimGrind installation baseline.
--
-- Applied once by the database provisioner as the NOLOGIN schema owner (a superuser session with
-- SET ROLE claimgrind_owner), inside one transaction, to a database that has no `claimgrind` schema.
-- The provisioner records this file's SHA-256 in `baseline_identity` in the same transaction.
-- `claimgrind-server initialize`, connected as `claimgrind_admin`, later inserts the `installation`
-- settings, the ledger seal and the first owner; it runs no DDL.
--
-- The roles `claimgrind_runtime` and `claimgrind_admin` must already exist (cluster roles are an
-- operator concern, not a schema concern). The HTTPS service connects as the runtime role and
-- administration as the admin role; neither owns any object, so neither can change the schema or
-- disable its triggers.
--
-- Integer domains: sequences and revisions are 1 .. 2^53-1 so every value is an exact JSON
-- number in every client (I-JSON, RFC 7493). Checks below encode format invariants only:
-- shape, typed ranges, permanent byte bounds and state invariants. Admission policy (character
-- counts, whitespace, invisible or directional characters, dates not in the future) belongs to
-- Domain and is applied to newly asserted values only; it is deliberately absent here so that a
-- later policy change never invalidates accepted rows.
--
-- Permanent scalar grammars and business-text byte bounds: src/ClaimGrind.Domain/Values.fs.
-- Durable operation and private compartment framing: src/ClaimGrind.RecordFormat/{OperationRoot,Compartment}.fs.
-- Narrative syntax is at most 4096 UTF-8 bytes; reminder action syntax is at most 1024 bytes.
-- Each owner compartment holds at most 32768 canonical private bytes.

-- Server module supplied with PostgreSQL; used only by indexes for existing literal LIKE searches.
CREATE EXTENSION pg_trgm WITH SCHEMA public VERSION '1.6';

CREATE SCHEMA claimgrind;
COMMENT ON SCHEMA claimgrind IS 'claimgrind-format-11-bounded-corrections';
REVOKE ALL ON SCHEMA claimgrind FROM PUBLIC;
-- Functions created by the owner, now or by any later hand-applied change, grant PUBLIC nothing.
ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

-- PostgreSQL already guarantees well-formed UTF-8 and excludes U+0000. I-JSON also excludes
-- noncharacters; this permanent representability check deliberately permits admission-policy
-- violations such as length, whitespace or directional formatting in retained business text.
CREATE FUNCTION claimgrind.is_interchange_text(value text)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
SET search_path = pg_catalog, pg_temp
AS $$ SELECT value COLLATE "C" !~ U&'[\FDD0-\FDEF\FFFE\FFFF\+01FFFE\+01FFFF\+02FFFE\+02FFFF\+03FFFE\+03FFFF\+04FFFE\+04FFFF\+05FFFE\+05FFFF\+06FFFE\+06FFFF\+07FFFE\+07FFFF\+08FFFE\+08FFFF\+09FFFE\+09FFFF\+0AFFFE\+0AFFFF\+0BFFFE\+0BFFFF\+0CFFFE\+0CFFFF\+0DFFFE\+0DFFFF\+0EFFFE\+0EFFFF\+0FFFFE\+0FFFFF\+10FFFE\+10FFFF]' $$;

CREATE TABLE claimgrind.baseline_identity (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    identifier text NOT NULL CHECK (identifier ~ '^[a-z][a-z0-9-]{0,63}$'),
    script_sha256 bytea NOT NULL CHECK (octet_length(script_sha256) = 32),
    applied_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

CREATE TABLE claimgrind.installation (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    installation_format smallint NOT NULL CHECK (installation_format = 5),
    installation_id uuid NOT NULL
        CHECK (installation_id <> '00000000-0000-0000-0000-000000000000'),
    -- Immutable canonical IANA identifier, validated by the administration tool.
    business_time_zone text NOT NULL CHECK (
        char_length(business_time_zone) BETWEEN 1 AND 128
        AND business_time_zone = btrim(business_time_zone)
        AND business_time_zone !~ '[[:cntrl:]]'
    ),
    wrapped_data_key bytea NOT NULL CHECK (octet_length(wrapped_data_key)=92),
    -- DER SubjectPublicKeyInfo of the ECDSA P-256 key that signs every ledger entry.
    ledger_public_key bytea NOT NULL CHECK (octet_length(ledger_public_key)=91),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

-- The seal key is derived from the ledger signing key. Only the owner and its definer functions
-- read it, so the runtime credential alone cannot append to the ledger.
CREATE TABLE claimgrind.ledger_seal (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    seal_key bytea NOT NULL CHECK (octet_length(seal_key)=32)
);

CREATE TABLE claimgrind.encryption_generations (
    generation uuid PRIMARY KEY CHECK (generation <> '00000000-0000-0000-0000-000000000000'),
    active boolean NOT NULL,
    reserved bigint NOT NULL DEFAULT 0 CHECK (reserved BETWEEN 0 AND 16777216)
);
CREATE UNIQUE INDEX one_active_encryption_generation ON claimgrind.encryption_generations(active) WHERE active;

-- The application supplies a conservative count before any business transaction.
CREATE FUNCTION claimgrind.reserve_encryptions(p_generation uuid,p_count bigint)
RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    WITH spent AS (
        UPDATE claimgrind.encryption_generations
        SET reserved=reserved+p_count
        WHERE generation=p_generation AND active AND p_count>0 AND reserved<=16777216-p_count
        RETURNING 1
    )
    SELECT EXISTS(SELECT FROM spent)
$$;
-- Recovery admission compares this local identity with the independently durable witness.
CREATE TABLE claimgrind.recovery_generation (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    generation uuid NOT NULL UNIQUE CHECK (generation <> '00000000-0000-0000-0000-000000000000'),
    primary_id uuid NOT NULL UNIQUE CHECK (primary_id <> '00000000-0000-0000-0000-000000000000'),
    reopen_pending boolean NOT NULL DEFAULT false,
    credential_floor timestamptz CHECK (credential_floor IS NULL OR isfinite(credential_floor))
);
INSERT INTO claimgrind.recovery_generation(generation,primary_id) VALUES (gen_random_uuid(),gen_random_uuid());

-- Allocate a candidate identity before the witness seals the approved target.
CREATE TABLE claimgrind.restore_targets (
    generation uuid PRIMARY KEY,
    primary_id uuid NOT NULL UNIQUE DEFAULT gen_random_uuid(),
    UNIQUE (generation,primary_id)
);

-- Exact approval and the result committed with a witnessed target. The local record
-- carries the checkpoint; only its commitment is shared with the witness.
CREATE TABLE claimgrind.restore_preparations (
    generation uuid PRIMARY KEY REFERENCES claimgrind.encryption_generations(generation),
    primary_id uuid NOT NULL UNIQUE,
    system_id bigint NOT NULL,
    timeline text NOT NULL CHECK (timeline ~ '^[0-9A-F]{8}$'),
    fence_digest bytea NOT NULL CHECK (octet_length(fence_digest)=32),
    history_digest bytea CHECK (octet_length(history_digest)=32),
    approved_checkpoint bytea NOT NULL CHECK (octet_length(approved_checkpoint) BETWEEN 1 AND 4096),
    admitted_checkpoint bytea NOT NULL CHECK (octet_length(admitted_checkpoint) BETWEEN 1 AND 4096),
    invalidated_sessions bigint NOT NULL CHECK (invalidated_sessions>=0),
    credential_floor timestamptz NOT NULL CHECK (isfinite(credential_floor)),
    publication_generation bigint NOT NULL CHECK (publication_generation>0),
    FOREIGN KEY (generation,primary_id) REFERENCES claimgrind.restore_targets(generation,primary_id)
);

-- Operational mode is owner-controlled and survives process restarts. It is not a ledger projection.
CREATE TABLE claimgrind.register_maintenance (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    generation bigint NOT NULL CHECK (generation BETWEEN 0 AND 9007199254740991),
    publication_generation bigint NOT NULL DEFAULT 0 CHECK (publication_generation BETWEEN 0 AND 9007199254740991),
    pause_id uuid CHECK (pause_id <> '00000000-0000-0000-0000-000000000000'),
    CHECK (pause_id IS NULL OR generation>0)
);
INSERT INTO claimgrind.register_maintenance(singleton,generation,pause_id) VALUES (true,0,NULL);

CREATE FUNCTION claimgrind.recovery_publication_successor()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF NEW.publication_generation<>OLD.publication_generation+1 THEN
        RAISE EXCEPTION 'recovery publication must immediately follow its predecessor' USING ERRCODE='CC005';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER recovery_publication_successor BEFORE UPDATE OF publication_generation
ON claimgrind.register_maintenance FOR EACH ROW EXECUTE FUNCTION claimgrind.recovery_publication_successor();

-- Divergences found by continuous verification. Each record pauses the register in the same
-- transaction, so writes stop until an operator investigates and resumes. Records are permanent.
CREATE TABLE claimgrind.divergences (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    detected_at timestamptz NOT NULL DEFAULT clock_timestamp() CHECK (isfinite(detected_at)),
    audit_check text NOT NULL CHECK (audit_check ~ '^[A-Z][A-Z_]{0,63}$'),
    finding text NOT NULL CHECK (finding ~ '^[A-Z][A-Z_]{0,63}$'),
    sequence bigint CHECK (sequence BETWEEN 1 AND 9007199254740991),
    detected_by name NOT NULL DEFAULT session_user,
    maintenance_generation bigint NOT NULL CHECK (maintenance_generation BETWEEN 1 AND 9007199254740991),
    -- One row per distinct finding in a pause: repeated detection of the same finding adds nothing.
    UNIQUE NULLS NOT DISTINCT (maintenance_generation, audit_check, finding, sequence)
);
CREATE FUNCTION claimgrind.permanent_divergence()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN RAISE EXCEPTION 'recorded divergences are permanent' USING ERRCODE='CC003'; END;
$$;
CREATE TRIGGER divergences_guard_rows BEFORE UPDATE OR DELETE ON claimgrind.divergences FOR EACH ROW EXECUTE FUNCTION claimgrind.permanent_divergence();
CREATE TRIGGER divergences_guard_truncate BEFORE TRUNCATE ON claimgrind.divergences FOR EACH STATEMENT EXECUTE FUNCTION claimgrind.permanent_divergence();

-- Records a divergence and pauses the register if it is not already paused. The caller names the
-- check and the finding in the core's vocabulary; this function only stores them.
CREATE FUNCTION claimgrind.record_divergence(p_check text,p_finding text,p_sequence bigint)
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE current claimgrind.register_maintenance;
BEGIN
    SELECT * INTO STRICT current FROM claimgrind.register_maintenance FOR UPDATE;
    IF current.pause_id IS NULL THEN
        UPDATE claimgrind.register_maintenance
        SET generation=current.generation+1,pause_id=gen_random_uuid()
        RETURNING * INTO current;
    END IF;
    INSERT INTO claimgrind.divergences(audit_check,finding,sequence,maintenance_generation)
    VALUES (p_check,p_finding,p_sequence,current.generation)
    ON CONFLICT (maintenance_generation, audit_check, finding, sequence) DO NOTHING;
    RETURN current.generation;
END;
$$;

-- What readiness reports about the register's mode: whether it is paused, and whether a recorded
-- divergence paused it. The runtime learns no finding.
CREATE FUNCTION claimgrind.register_mode(OUT paused boolean,OUT diverged boolean)
LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT m.pause_id IS NOT NULL,
           m.pause_id IS NOT NULL AND EXISTS(SELECT FROM claimgrind.divergences d
                                             WHERE d.maintenance_generation=m.generation)
    FROM claimgrind.register_maintenance m
$$;

-- Completed full verifications, so the schedule survives restarts. Each record states what the run
-- covered (the ledger head it verified) and its outcome (NULL when it passed, else the finding),
-- and the writer signs it under the key key_id names (SHA-256 of its public key). A record that
-- does not verify, or whose head is not in the ledger, schedules the next run at once.
CREATE TABLE claimgrind.full_audits (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    record_format smallint NOT NULL CHECK (record_format=1),
    key_id bytea NOT NULL CHECK (octet_length(key_id)=32),
    observed_at timestamptz NOT NULL CHECK (observed_at BETWEEN TIMESTAMPTZ '0001-01-01T00:00:00Z' AND TIMESTAMPTZ '9999-12-31T23:59:59.999999Z'),
    head_sequence bigint NOT NULL CHECK (head_sequence BETWEEN 0 AND 9007199254740991),
    head_hash bytea NOT NULL CHECK (octet_length(head_hash)=32),
    finding text CHECK (finding ~ '^[A-Z][A-Z_]{0,63}$'),
    -- IEEE P1363 ECDSA P-256 signature.
    signature bytea NOT NULL CHECK (octet_length(signature)=64),
    recorded_by name NOT NULL DEFAULT session_user
);
CREATE FUNCTION claimgrind.permanent_full_audit()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN RAISE EXCEPTION 'recorded full verifications are permanent' USING ERRCODE='CC003'; END;
$$;
CREATE TRIGGER full_audits_guard_rows BEFORE UPDATE OR DELETE ON claimgrind.full_audits FOR EACH ROW EXECUTE FUNCTION claimgrind.permanent_full_audit();
CREATE TRIGGER full_audits_guard_truncate BEFORE TRUNCATE ON claimgrind.full_audits FOR EACH STATEMENT EXECUTE FUNCTION claimgrind.permanent_full_audit();

CREATE FUNCTION claimgrind.record_full_audit(p_format smallint,p_key_id bytea,p_observed_at timestamptz,p_head_sequence bigint,p_head_hash bytea,p_finding text,p_signature bytea)
RETURNS void LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    INSERT INTO claimgrind.full_audits(record_format,key_id,observed_at,head_sequence,head_hash,finding,signature)
    VALUES (p_format,p_key_id,p_observed_at,p_head_sequence,p_head_hash,p_finding,p_signature);
$$;

-- One immutable root and its ordered part versions advance the installation head.
CREATE TABLE claimgrind.ledger (
    sequence bigint PRIMARY KEY CHECK (sequence BETWEEN 1 AND 9007199254740991),
    previous_hash bytea NOT NULL CHECK (octet_length(previous_hash)=32),
    entry_hash bytea NOT NULL UNIQUE CHECK (octet_length(entry_hash)=32),
    installation_format smallint NOT NULL CHECK (installation_format=5),
    -- IEEE P1363 ECDSA P-256 signature of entry_hash under installation.ledger_public_key.
    signature bytea NOT NULL CHECK (octet_length(signature)=64),
    operation_id uuid NOT NULL UNIQUE CHECK (operation_id<>'00000000-0000-0000-0000-000000000000'),
    actor_id uuid CHECK (actor_id<>'00000000-0000-0000-0000-000000000000'),
    recorded_at timestamptz NOT NULL CHECK (recorded_at BETWEEN TIMESTAMPTZ '0001-01-01T00:00:00Z' AND TIMESTAMPTZ '9999-12-31T23:59:59.999999Z'),
    business_date date CHECK (business_date BETWEEN DATE '0001-01-01' AND DATE '9999-12-31'),
    aggregate_kind text NOT NULL CHECK (aggregate_kind IN ('FAMILY','PERSON')),
    task text COLLATE "C" NOT NULL CHECK (task ~ $task$\A[a-z]+(\.[a-z][A-Za-z]*)+\Z$task$),
    structure jsonb NOT NULL CHECK (jsonb_typeof(structure)='object'),
    -- The database login that appended the entry; recorded by the append, not by the caller.
    session_role text COLLATE "C" NOT NULL CHECK (session_role<>''),
    CHECK ((aggregate_kind='PERSON')=(business_date IS NULL)),
    CONSTRAINT ledger_family_actor CHECK (actor_id IS NOT NULL OR aggregate_kind='PERSON')
);
CREATE TABLE claimgrind.ledger_effects (
    operation_sequence bigint NOT NULL REFERENCES claimgrind.ledger(sequence),
    effect_index integer NOT NULL CHECK (effect_index BETWEEN 0 AND 49),
    aggregate_kind text NOT NULL CHECK (aggregate_kind IN ('FAMILY','PERSON')),
    aggregate_id uuid NOT NULL CHECK (aggregate_id<>'00000000-0000-0000-0000-000000000000'),
    part_kind text COLLATE "C" NOT NULL CHECK (part_kind ~ $part$\A[A-Z][A-Z_]{0,31}\Z$part$),
    part_id uuid NOT NULL CHECK (part_id<>'00000000-0000-0000-0000-000000000000'),
    revision bigint NOT NULL CHECK (revision BETWEEN 1 AND 9007199254740991),
    natural_key text CHECK (natural_key IS NULL OR claimgrind.is_interchange_text(natural_key)),
    retained jsonb,
    erases_kind text CHECK (erases_kind IN ('FAMILY','PROFILE')),
    erases_id uuid CHECK (erases_id<>'00000000-0000-0000-0000-000000000000'),
    compartment integer CHECK (compartment BETWEEN 0 AND 1),
    PRIMARY KEY(operation_sequence,effect_index),
    UNIQUE(part_kind,part_id,revision),
    CHECK ((erases_kind IS NULL)=(erases_id IS NULL))
);
CREATE UNIQUE INDEX ledger_natural_key ON claimgrind.ledger_effects(part_kind,upper(natural_key COLLATE "C")) WHERE natural_key IS NOT NULL;
CREATE INDEX ledger_aggregate_events ON claimgrind.ledger_effects(aggregate_kind,aggregate_id,operation_sequence DESC,effect_index DESC);
CREATE INDEX ledger_part_events ON claimgrind.ledger_effects(part_kind,part_id,revision);
CREATE INDEX ledger_owner_erasure ON claimgrind.ledger_effects(erases_kind,erases_id,operation_sequence DESC,effect_index DESC) WHERE erases_kind IS NOT NULL;
CREATE TABLE claimgrind.ledger_compartments (
    operation_sequence bigint NOT NULL REFERENCES claimgrind.ledger(sequence),
    ordinal integer NOT NULL CHECK (ordinal BETWEEN 0 AND 1),
    owner_kind text NOT NULL CHECK (owner_kind IN ('FAMILY','PROFILE')),
    owner_id uuid NOT NULL CHECK (owner_id<>'00000000-0000-0000-0000-000000000000'),
    commitment bytea NOT NULL CHECK (octet_length(commitment)=32),
    nonce bytea,
    nonce_fingerprint bytea UNIQUE,
    payload bytea STORAGE EXTERNAL,
    relationship_cleared boolean NOT NULL DEFAULT false CHECK (NOT relationship_cleared OR payload IS NULL),
    PRIMARY KEY(operation_sequence,ordinal),
    UNIQUE(operation_sequence,owner_kind,owner_id),
    CHECK ((nonce IS NULL AND nonce_fingerprint IS NULL AND payload IS NULL)
        OR (nonce IS NOT NULL AND nonce_fingerprint IS NOT NULL AND payload IS NOT NULL
            AND octet_length(nonce)=76 AND octet_length(nonce_fingerprint)=32
            AND octet_length(payload) BETWEEN 45 AND 32812))
);
ALTER TABLE claimgrind.ledger_effects ADD CONSTRAINT effect_compartment
    FOREIGN KEY(operation_sequence,compartment) REFERENCES claimgrind.ledger_compartments(operation_sequence,ordinal) DEFERRABLE INITIALLY DEFERRED;
CREATE INDEX ledger_compartment_owner ON claimgrind.ledger_compartments(owner_kind,owner_id,operation_sequence);

-- Live dependencies have the same privacy lifetime as the protected relationship.
-- The coverage record retains only the accepting erasure's position and cleared count.
CREATE TABLE claimgrind.ledger_link_dependencies (
    operation_sequence bigint NOT NULL,
    ordinal integer NOT NULL,
    effect_index integer NOT NULL,
    source_case_id uuid NOT NULL,
    target_case_id uuid NOT NULL,
    CHECK (source_case_id <> target_case_id AND target_case_id <> '00000000-0000-0000-0000-000000000000'),
    PRIMARY KEY(operation_sequence,ordinal),
    FOREIGN KEY(operation_sequence,ordinal) REFERENCES claimgrind.ledger_compartments(operation_sequence,ordinal),
    FOREIGN KEY(operation_sequence,effect_index) REFERENCES claimgrind.ledger_effects(operation_sequence,effect_index)
);
CREATE INDEX ledger_link_dependency_target ON claimgrind.ledger_link_dependencies(target_case_id,operation_sequence);
CREATE INDEX ledger_link_dependency_source ON claimgrind.ledger_link_dependencies(source_case_id,operation_sequence);

CREATE TABLE claimgrind.ledger_link_coverage (
    operation_sequence bigint NOT NULL,
    effect_index integer NOT NULL,
    cleared_count bigint NOT NULL CHECK (cleared_count >= 0),
    PRIMARY KEY(operation_sequence,effect_index),
    FOREIGN KEY(operation_sequence,effect_index) REFERENCES claimgrind.ledger_effects(operation_sequence,effect_index)
);

-- Authoritative attachment payloads and their indexed accepting links. Neither depends on case
-- projections. A family erasure clears the private columns and keeps the accepting identities.
CREATE TABLE claimgrind.attachment_blobs (
    case_id uuid NOT NULL,
    blob_id uuid NOT NULL,
    operation_sequence bigint NOT NULL,
    effect_index integer NOT NULL,
    length bigint,
    digest bytea,
    payload bytea STORAGE EXTERNAL,
    PRIMARY KEY(case_id,blob_id),
    UNIQUE(operation_sequence,effect_index),
    FOREIGN KEY(operation_sequence,effect_index) REFERENCES claimgrind.ledger_effects(operation_sequence,effect_index),
    CHECK ((length IS NULL AND digest IS NULL AND payload IS NULL)
        OR (length IS NOT NULL AND digest IS NOT NULL AND payload IS NOT NULL
            AND length>=0 AND octet_length(payload)::bigint-44=length
            AND octet_length(digest)=32))
);
CREATE UNIQUE INDEX attachment_family_digest ON claimgrind.attachment_blobs(case_id,digest) WHERE digest IS NOT NULL;

CREATE TABLE claimgrind.attachment_references (
    case_id uuid NOT NULL,
    attachment_id uuid NOT NULL,
    operation_sequence bigint NOT NULL,
    effect_index integer NOT NULL,
    blob_id uuid,
    PRIMARY KEY(case_id,attachment_id),
    UNIQUE(operation_sequence,effect_index),
    FOREIGN KEY(operation_sequence,effect_index) REFERENCES claimgrind.ledger_effects(operation_sequence,effect_index),
    FOREIGN KEY(case_id,blob_id) REFERENCES claimgrind.attachment_blobs(case_id,blob_id)
);
CREATE INDEX attachment_blob_references ON claimgrind.attachment_references(case_id,blob_id,operation_sequence DESC) WHERE blob_id IS NOT NULL;

CREATE TABLE claimgrind.ledger_head (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    sequence bigint NOT NULL CHECK (sequence BETWEEN 0 AND 9007199254740991),
    entry_hash bytea NOT NULL CHECK (octet_length(entry_hash)=32),
    -- UTC .NET ticks preserve cutoff precision independently of PostgreSQL recording instants.
    expired_before_ticks bigint CHECK (expired_before_ticks BETWEEN 0 AND 3155378975999999999)
);
INSERT INTO claimgrind.ledger_head(sequence,entry_hash) VALUES(0,decode(repeat('00',32),'hex'));

CREATE FUNCTION claimgrind.lock_ledger_head(OUT sequence bigint,OUT entry_hash bytea,OUT observed_at timestamptz)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    SELECT h.sequence,h.entry_hash INTO STRICT sequence,entry_hash FROM claimgrind.ledger_head h WHERE singleton FOR UPDATE;
    observed_at:=clock_timestamp();
END;
$$;

CREATE FUNCTION claimgrind.expiry_frontier_monotonic()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF OLD.expired_before_ticks IS NOT NULL AND
       (NEW.expired_before_ticks IS NULL OR NEW.expired_before_ticks<OLD.expired_before_ticks) THEN
        RAISE EXCEPTION 'expiry frontier cannot decrease' USING ERRCODE='CC005';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER expiry_frontier_monotonic BEFORE UPDATE OF expired_before_ticks ON claimgrind.ledger_head
FOR EACH ROW EXECUTE FUNCTION claimgrind.expiry_frontier_monotonic();

CREATE FUNCTION claimgrind.advance_expiry_frontier(p_ticks bigint)
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE current_ticks bigint;
BEGIN
    IF p_ticks IS NULL OR p_ticks NOT BETWEEN 0 AND 3155378975999999999 THEN
        RAISE EXCEPTION 'invalid expiry frontier' USING ERRCODE='CC005';
    END IF;
    -- A frontier never passes the present, so no caller can expire operations not yet issued.
    -- .NET ticks count 100 ns from 0001-01-01; the Unix epoch is 621355968000000000 ticks.
    IF p_ticks>(extract(epoch FROM clock_timestamp())*10000000)::bigint+621355968000000000 THEN
        RAISE EXCEPTION 'expiry frontier cannot pass the present' USING ERRCODE='CC005';
    END IF;
    SELECT expired_before_ticks INTO STRICT current_ticks FROM claimgrind.ledger_head WHERE singleton FOR UPDATE;
    UPDATE claimgrind.ledger_head SET expired_before_ticks=GREATEST(current_ticks,p_ticks) WHERE singleton
        RETURNING expired_before_ticks INTO current_ticks;
    RETURN current_ticks;
END;
$$;

CREATE FUNCTION claimgrind.json_shape(value jsonb,names text[])
RETURNS boolean LANGUAGE sql IMMUTABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT jsonb_typeof(value)='object' AND
       (SELECT array_agg(key ORDER BY key) FROM jsonb_object_keys(value) key)=
       (SELECT array_agg(name ORDER BY name) FROM unnest(names) name)
$$;
CREATE FUNCTION claimgrind.immutable_ledger_row()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN RAISE EXCEPTION 'accepted operation structure is immutable' USING ERRCODE='CC003'; END;
$$;
CREATE TRIGGER ledger_guard_rows BEFORE UPDATE OR DELETE ON claimgrind.ledger FOR EACH ROW EXECUTE FUNCTION claimgrind.immutable_ledger_row();
CREATE TRIGGER ledger_guard_truncate BEFORE TRUNCATE ON claimgrind.ledger FOR EACH STATEMENT EXECUTE FUNCTION claimgrind.immutable_ledger_row();
CREATE TRIGGER effects_guard_rows BEFORE UPDATE OR DELETE ON claimgrind.ledger_effects FOR EACH ROW EXECUTE FUNCTION claimgrind.immutable_ledger_row();
CREATE TRIGGER effects_guard_truncate BEFORE TRUNCATE ON claimgrind.ledger_effects FOR EACH STATEMENT EXECUTE FUNCTION claimgrind.immutable_ledger_row();
CREATE TRIGGER link_coverage_guard_rows BEFORE UPDATE OR DELETE ON claimgrind.ledger_link_coverage FOR EACH ROW EXECUTE FUNCTION claimgrind.immutable_ledger_row();
CREATE TRIGGER link_coverage_guard_truncate BEFORE TRUNCATE ON claimgrind.ledger_link_coverage FOR EACH STATEMENT EXECUTE FUNCTION claimgrind.immutable_ledger_row();

-- The repair function, which runs as the owner, opens this gate for its own transaction after
-- checking the permanent accepting identity. No role has privileges on the table, so no caller
-- can open the gate by any setting or login. Append and erasure never open it.
CREATE TABLE claimgrind.attachment_repair_gate (
    transaction_id xid8 PRIMARY KEY
);
CREATE FUNCTION claimgrind.attachment_repair_active()
RETURNS boolean LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS(SELECT 1 FROM claimgrind.attachment_repair_gate WHERE transaction_id=pg_current_xact_id())
       AND EXISTS(SELECT 1 FROM claimgrind.register_maintenance WHERE pause_id IS NOT NULL)
$$;

CREATE FUNCTION claimgrind.new_operation_child()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_TABLE_NAME='attachment_blobs' AND claimgrind.attachment_repair_active() THEN
        RETURN NEW;
    END IF;
    IF NOT EXISTS(SELECT 1 FROM claimgrind.ledger root CROSS JOIN claimgrind.ledger_head head
                  WHERE head.singleton AND root.sequence=NEW.operation_sequence
                    AND root.sequence=head.sequence+1 AND root.previous_hash=head.entry_hash) THEN
        RAISE EXCEPTION 'accepted operations cannot acquire new children' USING ERRCODE='CC003';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER effects_insert_guard BEFORE INSERT ON claimgrind.ledger_effects FOR EACH ROW EXECUTE FUNCTION claimgrind.new_operation_child();
CREATE TRIGGER compartments_insert_guard BEFORE INSERT ON claimgrind.ledger_compartments FOR EACH ROW EXECUTE FUNCTION claimgrind.new_operation_child();

CREATE TRIGGER attachment_blobs_insert_guard BEFORE INSERT ON claimgrind.attachment_blobs FOR EACH ROW EXECUTE FUNCTION claimgrind.new_operation_child();
CREATE TRIGGER attachment_references_insert_guard BEFORE INSERT ON claimgrind.attachment_references FOR EACH ROW EXECUTE FUNCTION claimgrind.new_operation_child();

CREATE FUNCTION claimgrind.attachment_private_insert()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF EXISTS(SELECT 1 FROM claimgrind.ledger_effects e
              WHERE e.erases_kind='FAMILY' AND e.erases_id=NEW.case_id) THEN
        RAISE EXCEPTION 'a cleared family cannot acquire attachment contents' USING ERRCODE='CC004';
    END IF;
    IF TG_TABLE_NAME='attachment_blobs' THEN
        IF NEW.payload IS NULL OR NEW.length IS NULL OR NEW.length<0
           OR octet_length(NEW.payload)::bigint-44<>NEW.length THEN
            RAISE EXCEPTION 'attachment ciphertext does not match its declared length' USING ERRCODE='CC004';
        END IF;
    ELSIF NEW.blob_id IS NULL THEN
        RAISE EXCEPTION 'an attachment requires a retained payload reference' USING ERRCODE='CC004';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER attachment_blobs_private_insert BEFORE INSERT ON claimgrind.attachment_blobs FOR EACH ROW EXECUTE FUNCTION claimgrind.attachment_private_insert();
CREATE TRIGGER attachment_references_private_insert BEFORE INSERT ON claimgrind.attachment_references FOR EACH ROW EXECUTE FUNCTION claimgrind.attachment_private_insert();

CREATE FUNCTION claimgrind.attachment_payload_guard()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_OP<>'UPDATE' THEN
        RAISE EXCEPTION 'attachment evidence rows are never removed' USING ERRCODE='CC003';
    END IF;
    IF TG_TABLE_NAME='attachment_blobs' THEN
        IF claimgrind.attachment_repair_active()
           AND (NEW.case_id,NEW.blob_id,NEW.operation_sequence,NEW.effect_index)
               IS NOT DISTINCT FROM (OLD.case_id,OLD.blob_id,OLD.operation_sequence,OLD.effect_index)
           AND OLD.payload IS NOT NULL AND NEW.payload IS NOT NULL THEN
            RETURN NEW;
        END IF;
    END IF;
    IF (NEW.case_id,NEW.operation_sequence,NEW.effect_index) IS DISTINCT FROM
       (OLD.case_id,OLD.operation_sequence,OLD.effect_index)
       OR NOT EXISTS(SELECT 1 FROM claimgrind.ledger_effects e
                     WHERE e.erases_kind='FAMILY' AND e.erases_id=OLD.case_id
                       AND (e.operation_sequence,e.effect_index)>(OLD.operation_sequence,OLD.effect_index)) THEN
        RAISE EXCEPTION 'attachment evidence clears only under a later accepted family erasure' USING ERRCODE='CC003';
    END IF;
    IF TG_TABLE_NAME='attachment_blobs' THEN
        IF NEW.blob_id<>OLD.blob_id OR NEW.length IS NOT NULL OR NEW.digest IS NOT NULL OR NEW.payload IS NOT NULL THEN
            RAISE EXCEPTION 'attachment payload may only be cleared' USING ERRCODE='CC003';
        END IF;
    ELSIF NEW.attachment_id<>OLD.attachment_id OR NEW.blob_id IS NOT NULL THEN
        RAISE EXCEPTION 'attachment reference may only be cleared' USING ERRCODE='CC003';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER attachment_blobs_protect BEFORE UPDATE OR DELETE ON claimgrind.attachment_blobs FOR EACH ROW EXECUTE FUNCTION claimgrind.attachment_payload_guard();
CREATE TRIGGER attachment_blobs_no_truncate BEFORE TRUNCATE ON claimgrind.attachment_blobs FOR EACH STATEMENT EXECUTE FUNCTION claimgrind.attachment_payload_guard();
CREATE TRIGGER attachment_references_protect BEFORE UPDATE OR DELETE ON claimgrind.attachment_references FOR EACH ROW EXECUTE FUNCTION claimgrind.attachment_payload_guard();
CREATE TRIGGER attachment_references_no_truncate BEFORE TRUNCATE ON claimgrind.attachment_references FOR EACH STATEMENT EXECUTE FUNCTION claimgrind.attachment_payload_guard();

CREATE FUNCTION claimgrind.part_revision_chain()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
DECLARE prior claimgrind.ledger_effects%ROWTYPE;
BEGIN
    SELECT * INTO prior FROM claimgrind.ledger_effects WHERE part_kind=NEW.part_kind AND part_id=NEW.part_id ORDER BY revision DESC LIMIT 1;
    IF FOUND THEN
        IF NEW.revision<>prior.revision+1 OR NEW.operation_sequence<=prior.operation_sequence THEN
            RAISE EXCEPTION 'part revision must immediately follow its predecessor' USING ERRCODE='CC004',CONSTRAINT='part_revision_chain';
        END IF;
        IF (NEW.aggregate_kind,NEW.aggregate_id) IS DISTINCT FROM (prior.aggregate_kind,prior.aggregate_id) THEN
            RAISE EXCEPTION 'a part cannot change its aggregate' USING ERRCODE='CC004',CONSTRAINT='part_aggregate_owner';
        END IF;
    ELSIF NEW.revision<>1 THEN
        RAISE EXCEPTION 'a part starts at revision one' USING ERRCODE='CC004',CONSTRAINT='part_revision_chain';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER part_revision_chain BEFORE INSERT ON claimgrind.ledger_effects FOR EACH ROW EXECUTE FUNCTION claimgrind.part_revision_chain();

CREATE FUNCTION claimgrind.compartment_guard()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
DECLARE last_reference integer;
BEGIN
    IF TG_OP<>'UPDATE' THEN RAISE EXCEPTION 'compartments are never removed' USING ERRCODE='CC003'; END IF;
    SELECT COALESCE(max(effect_index),-1) INTO last_reference FROM claimgrind.ledger_effects WHERE operation_sequence=OLD.operation_sequence AND compartment=OLD.ordinal;
    IF NEW.nonce IS NOT NULL OR NEW.nonce_fingerprint IS NOT NULL OR NEW.payload IS NOT NULL OR
       (NEW.operation_sequence,NEW.ordinal,NEW.owner_kind,NEW.owner_id,NEW.commitment)
       IS DISTINCT FROM (OLD.operation_sequence,OLD.ordinal,OLD.owner_kind,OLD.owner_id,OLD.commitment)
       OR OLD.relationship_cleared
       OR NEW.relationship_cleared IS DISTINCT FROM EXISTS(
           SELECT 1 FROM claimgrind.ledger_link_dependencies link
             JOIN claimgrind.ledger_effects erased ON erased.erases_kind='FAMILY'
                AND erased.erases_id IN (link.source_case_id,link.target_case_id)
                AND (erased.operation_sequence,erased.effect_index)>(OLD.operation_sequence,last_reference)
             WHERE (link.operation_sequence,link.ordinal)=(OLD.operation_sequence,OLD.ordinal))
       OR (NOT NEW.relationship_cleared AND NOT EXISTS(
           SELECT 1 FROM claimgrind.ledger_effects erased WHERE erased.erases_kind=OLD.owner_kind AND erased.erases_id=OLD.owner_id
           AND (erased.operation_sequence,erased.effect_index)>(OLD.operation_sequence,last_reference))) THEN
        RAISE EXCEPTION 'private contents clear only under a later accepted owner erasure' USING ERRCODE='CC003';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER compartments_guard_rows BEFORE UPDATE OR DELETE ON claimgrind.ledger_compartments FOR EACH ROW EXECUTE FUNCTION claimgrind.compartment_guard();
CREATE TRIGGER compartments_guard_truncate BEFORE TRUNCATE ON claimgrind.ledger_compartments FOR EACH STATEMENT EXECUTE FUNCTION claimgrind.compartment_guard();

CREATE FUNCTION claimgrind.complete_attachment_effect(root_sequence bigint)
RETURNS void LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
DECLARE effect claimgrind.ledger_effects%ROWTYPE; link claimgrind.attachment_references%ROWTYPE; blob claimgrind.attachment_blobs%ROWTYPE;
        compartment_present boolean; erased boolean; introduces boolean;
BEGIN
    FOR effect IN SELECT * FROM claimgrind.ledger_effects
        WHERE operation_sequence=root_sequence AND part_kind='ATTACHMENT'
    LOOP
        SELECT * INTO link FROM claimgrind.attachment_references r
          WHERE (r.operation_sequence,r.effect_index)=(effect.operation_sequence,effect.effect_index);
        SELECT * INTO blob FROM claimgrind.attachment_blobs b
          WHERE (b.operation_sequence,b.effect_index)=(effect.operation_sequence,effect.effect_index);

        introduces:=effect.retained->'introducesBlob'='true'::jsonb;
        IF effect.retained->'withdrawn'='true'::jsonb THEN
            IF link.attachment_id IS NOT NULL OR blob.blob_id IS NOT NULL THEN
                RAISE EXCEPTION 'attachment withdrawal cannot acquire payload evidence' USING ERRCODE='CC004';
            END IF;
        ELSE
            IF effect.aggregate_kind<>'FAMILY' OR introduces IS NULL OR effect.compartment IS NULL
               OR link.attachment_id IS DISTINCT FROM effect.part_id OR link.case_id IS DISTINCT FROM effect.aggregate_id
               OR introduces IS DISTINCT FROM (blob.blob_id IS NOT NULL)
               OR (introduces AND (blob.case_id,blob.blob_id) IS DISTINCT FROM (effect.aggregate_id,effect.part_id)) THEN
                RAISE EXCEPTION 'attachment evidence must bind to its accepting effect and family' USING ERRCODE='CC004';
            END IF;

            SELECT c.payload IS NOT NULL INTO compartment_present FROM claimgrind.ledger_compartments c
              WHERE (c.operation_sequence,c.ordinal)=(root_sequence,effect.compartment);
            SELECT EXISTS(SELECT 1 FROM claimgrind.ledger_effects e
                WHERE e.erases_kind='FAMILY' AND e.erases_id=effect.aggregate_id
                  AND (e.operation_sequence,e.effect_index)>(effect.operation_sequence,effect.effect_index))
              INTO erased;

            IF erased THEN
                IF link.blob_id IS NOT NULL OR compartment_present IS TRUE OR (introduces AND blob.payload IS NOT NULL) THEN
                    RAISE EXCEPTION 'erased attachment evidence retains private values' USING ERRCODE='CC003';
                END IF;
            ELSE
                SELECT * INTO blob FROM claimgrind.attachment_blobs b
                  WHERE (b.case_id,b.blob_id)=(effect.aggregate_id,link.blob_id);
                IF blob.payload IS NULL OR compartment_present IS NOT TRUE
                   OR (introduces AND (blob.operation_sequence,blob.effect_index) IS DISTINCT FROM (effect.operation_sequence,effect.effect_index))
                   OR (NOT introduces AND (blob.operation_sequence,blob.effect_index)>=(effect.operation_sequence,effect.effect_index)) THEN
                    RAISE EXCEPTION 'attachment reference must agree with its retained payload' USING ERRCODE='CC004';
                END IF;
            END IF;
        END IF;
    END LOOP;

    IF EXISTS(SELECT 1 FROM claimgrind.attachment_blobs b JOIN claimgrind.ledger_effects e USING(operation_sequence,effect_index)
              WHERE b.operation_sequence=root_sequence AND e.part_kind<>'ATTACHMENT')
       OR EXISTS(SELECT 1 FROM claimgrind.attachment_references r JOIN claimgrind.ledger_effects e USING(operation_sequence,effect_index)
                 WHERE r.operation_sequence=root_sequence AND e.part_kind<>'ATTACHMENT') THEN
        RAISE EXCEPTION 'attachment evidence requires an attachment effect' USING ERRCODE='CC004';
    END IF;
END;
$$;

CREATE FUNCTION claimgrind.repair_attachment_payload(
    p_family uuid,p_blob uuid,p_sequence bigint,p_index integer,
    p_length bigint,p_digest bytea,p_payload bytea
) RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE affected integer;
BEGIN
    PERFORM claimgrind.lock_ledger_head();
    IF NOT EXISTS(SELECT 1 FROM claimgrind.register_maintenance WHERE pause_id IS NOT NULL)
       OR NOT EXISTS(
          SELECT 1 FROM claimgrind.ledger_effects e
          JOIN claimgrind.attachment_references r USING(operation_sequence,effect_index)
          JOIN claimgrind.ledger_compartments c ON (c.operation_sequence,c.ordinal)=(e.operation_sequence,e.compartment)
          WHERE (e.operation_sequence,e.effect_index)=(p_sequence,p_index)
            AND (e.aggregate_kind,e.aggregate_id,e.part_kind,e.part_id,e.revision)=('FAMILY',p_family,'ATTACHMENT',p_blob,1)
            AND (r.case_id,r.attachment_id,r.blob_id)=(p_family,p_blob,p_blob)
            AND c.payload IS NOT NULL
       )
       OR EXISTS(SELECT 1 FROM claimgrind.ledger_effects e
                 WHERE e.erases_kind='FAMILY' AND e.erases_id=p_family)
       OR EXISTS(SELECT 1 FROM claimgrind.attachment_blobs b
                 WHERE (b.operation_sequence,b.effect_index)=(p_sequence,p_index)
                   AND (b.case_id,b.blob_id)<>(p_family,p_blob)) THEN
        RETURN false;
    END IF;

    INSERT INTO claimgrind.attachment_repair_gate VALUES(pg_current_xact_id());
    INSERT INTO claimgrind.attachment_blobs AS b(case_id,blob_id,operation_sequence,effect_index,length,digest,payload)
    VALUES(p_family,p_blob,p_sequence,p_index,p_length,p_digest,p_payload)
    ON CONFLICT (case_id,blob_id) DO UPDATE
      SET length=excluded.length,digest=excluded.digest,payload=excluded.payload
      WHERE (b.operation_sequence,b.effect_index)=(p_sequence,p_index) AND b.payload IS NOT NULL;
    GET DIAGNOSTICS affected = ROW_COUNT;
    DELETE FROM claimgrind.attachment_repair_gate WHERE transaction_id=pg_current_xact_id();
    IF affected=1 THEN
        PERFORM claimgrind.complete_attachment_effect(p_sequence);
    END IF;
    RETURN affected=1;
END;
$$;

CREATE FUNCTION claimgrind.complete_operation()
RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE root claimgrind.ledger%ROWTYPE; root_sequence bigint; first_effect claimgrind.ledger_effects%ROWTYPE; n integer; ordinals integer[];
BEGIN
    IF TG_TABLE_NAME='ledger' THEN root_sequence:=NEW.sequence; ELSE root_sequence:=NEW.operation_sequence; END IF;
    SELECT * INTO STRICT root FROM claimgrind.ledger WHERE sequence=root_sequence;
    IF EXISTS(SELECT 1 FROM claimgrind.ledger_head head WHERE head.singleton AND
              (root.sequence>head.sequence OR (root.sequence=head.sequence AND root.entry_hash<>head.entry_hash))) THEN
        RAISE EXCEPTION 'operation must close the committed head extension' USING ERRCODE='CC004';
    END IF;
    SELECT count(*),array_agg(effect_index ORDER BY effect_index) INTO n,ordinals FROM claimgrind.ledger_effects WHERE operation_sequence=root_sequence;
    IF n NOT BETWEEN 1 AND 50 OR ordinals IS DISTINCT FROM ARRAY(SELECT generate_series(0,n-1)) THEN
        RAISE EXCEPTION 'operation effects are not a complete ordered sequence' USING ERRCODE='CC004';
    END IF;
    SELECT * INTO STRICT first_effect FROM claimgrind.ledger_effects WHERE operation_sequence=root_sequence AND effect_index=0;
    IF EXISTS(SELECT 1 FROM claimgrind.ledger_effects e WHERE e.operation_sequence=root_sequence
              AND (e.aggregate_kind<>root.aggregate_kind OR e.aggregate_id<>first_effect.aggregate_id)) THEN
        RAISE EXCEPTION 'operation effects must share their aggregate' USING ERRCODE='CC004';
    END IF;
    SELECT count(*),array_agg(ordinal ORDER BY ordinal) INTO n,ordinals FROM claimgrind.ledger_compartments WHERE operation_sequence=root_sequence;
    IF n>2 OR (n>0 AND ordinals IS DISTINCT FROM ARRAY(SELECT generate_series(0,n-1))) THEN
        RAISE EXCEPTION 'compartment ordinals are not contiguous' USING ERRCODE='CC004';
    END IF;
    IF EXISTS(SELECT 1 FROM claimgrind.ledger_compartments c WHERE c.operation_sequence=root_sequence
              AND (c.owner_id<>first_effect.aggregate_id OR c.owner_kind<>CASE root.aggregate_kind WHEN 'FAMILY' THEN 'FAMILY' ELSE 'PROFILE' END)) THEN
        RAISE EXCEPTION 'compartment owner does not bind to its aggregate' USING ERRCODE='CC004';
    END IF;
    IF EXISTS(SELECT 1 FROM claimgrind.ledger_effects e WHERE e.operation_sequence=root_sequence AND e.erases_kind IS NOT NULL
              AND (e.erases_id<>first_effect.aggregate_id OR e.erases_kind<>CASE root.aggregate_kind WHEN 'FAMILY' THEN 'FAMILY' ELSE 'PROFILE' END)) THEN
        RAISE EXCEPTION 'erasure owner does not bind to its aggregate' USING ERRCODE='CC004';
    END IF;
    PERFORM claimgrind.complete_attachment_effect(root_sequence);
    RETURN NULL;
END;
$$;
CREATE CONSTRAINT TRIGGER complete_operation_root AFTER INSERT ON claimgrind.ledger DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.complete_operation();
CREATE CONSTRAINT TRIGGER complete_operation_effect AFTER INSERT ON claimgrind.ledger_effects DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.complete_operation();
CREATE CONSTRAINT TRIGGER complete_operation_compartment AFTER INSERT ON claimgrind.ledger_compartments DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.complete_operation();
CREATE CONSTRAINT TRIGGER complete_operation_attachment_blob AFTER INSERT ON claimgrind.attachment_blobs DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.complete_operation();
CREATE CONSTRAINT TRIGGER complete_operation_attachment_reference AFTER INSERT ON claimgrind.attachment_references DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.complete_operation();

-- Current list membership and preview eligibility are rebuildable.
CREATE TABLE claimgrind.case_attachments (
    case_id uuid NOT NULL,
    attachment_id uuid NOT NULL,
    preview_candidate boolean NOT NULL,
    PRIMARY KEY(case_id,attachment_id),
    FOREIGN KEY(case_id,attachment_id) REFERENCES claimgrind.attachment_references(case_id,attachment_id)
);

-- HMAC-SHA-256 (RFC 2104) for keys of at most one 64-byte block.
CREATE FUNCTION claimgrind.hmac_sha256(p_key bytea,p_message bytea)
RETURNS bytea LANGUAGE plpgsql IMMUTABLE STRICT SET search_path=pg_catalog,pg_temp AS $$
DECLARE block bytea:=p_key||decode(repeat('00',64-octet_length(p_key)),'hex'); inner_pad bytea:=block; outer_pad bytea:=block; n integer;
BEGIN
    IF octet_length(p_key)>64 THEN RAISE EXCEPTION 'seal key exceeds one block' USING ERRCODE='CC004'; END IF;
    FOR n IN 0..63 LOOP
        inner_pad:=set_byte(inner_pad,n,get_byte(block,n) # 54);
        outer_pad:=set_byte(outer_pad,n,get_byte(block,n) # 92);
    END LOOP;
    RETURN sha256(outer_pad||sha256(inner_pad||p_message));
END $$;

-- Accepts one sealed operation. Callers reach it only through the two appends below, which run
-- as the schema owner; it has no grants of its own.
CREATE FUNCTION claimgrind.accept_operation(p_installation uuid,p_sequence bigint,p_previous_hash bytea,p_hash bytea,p_format smallint,p_operation uuid,p_actor uuid,p_recorded_at timestamptz,p_business_date date,p_aggregate_kind text,p_task text,p_structure jsonb,p_effects jsonb,p_compartments jsonb,p_attachment_payload bytea,p_signature bytea,p_seal bytea)
RETURNS void LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
DECLARE head claimgrind.ledger_head%ROWTYPE; item jsonb; n integer;
        effect claimgrind.ledger_effects%ROWTYPE; attachment_link jsonb; blob_identity uuid; related_case uuid;
        blob_length bigint; blob_digest bytea; consumed_payload boolean:=false;
BEGIN
    -- The seal covers the entry hash and this session's login, which the entry records.
    IF p_seal IS NULL OR p_hash IS NULL OR p_seal IS DISTINCT FROM claimgrind.hmac_sha256((SELECT seal_key FROM claimgrind.ledger_seal WHERE singleton),
           sha256(convert_to('claimgrind ledger entry v2','UTF8')||'\x00'::bytea||p_hash||convert_to(session_user,'UTF8'))) THEN
        RAISE EXCEPTION 'operation is not sealed by the ledger key' USING ERRCODE='CC004';
    END IF;
    SELECT * INTO STRICT head FROM claimgrind.ledger_head WHERE singleton FOR UPDATE;
    IF p_sequence<>head.sequence+1 OR p_previous_hash<>head.entry_hash THEN RAISE EXCEPTION 'operation does not extend the current head' USING ERRCODE='CC001'; END IF;
    IF p_installation IS DISTINCT FROM (SELECT installation_id FROM claimgrind.installation) OR p_format<>5
       OR NOT claimgrind.json_shape(p_structure,ARRAY['binding','retained']) OR jsonb_typeof(p_structure->'binding') IS DISTINCT FROM 'object' OR jsonb_typeof(p_structure->'retained') IS DISTINCT FROM 'object'
       OR jsonb_typeof(p_effects) IS DISTINCT FROM 'array' OR jsonb_typeof(p_compartments) IS DISTINCT FROM 'array'
       OR jsonb_array_length(p_effects) NOT BETWEEN 1 AND 50 OR jsonb_array_length(p_compartments)>2 THEN
        RAISE EXCEPTION 'invalid operation envelope' USING ERRCODE='CC004';
    END IF;
    INSERT INTO claimgrind.ledger(sequence,previous_hash,entry_hash,installation_format,signature,operation_id,actor_id,recorded_at,business_date,aggregate_kind,task,structure,session_role)
        VALUES(p_sequence,p_previous_hash,p_hash,p_format,p_signature,p_operation,p_actor,p_recorded_at,p_business_date,p_aggregate_kind,p_task,p_structure,session_user);
    FOR n IN 0..jsonb_array_length(p_effects)-1 LOOP
        item:=p_effects->n;
        IF jsonb_typeof(item) IS DISTINCT FROM 'object' OR NOT item ?& ARRAY['aggregate','part','revision']
           OR item-ARRAY['aggregate','part','revision','naturalKey','retained','erases','compartment','attachmentLink','relatedCase']<>'{}'::jsonb
           OR (item ? 'attachmentLink' AND
               (item#>>'{part,kind}' IS DISTINCT FROM 'ATTACHMENT' OR item#>'{retained,withdrawn}'='true'::jsonb))
           OR ((item ? 'relatedCase') IS DISTINCT FROM
               (item#>>'{part,kind}'='LINK' AND (item->>'revision')='1'))
           OR NOT claimgrind.json_shape(item->'aggregate',ARRAY['kind','id']) OR NOT claimgrind.json_shape(item->'part',ARRAY['kind','id'])
           OR jsonb_typeof(item->'revision') IS DISTINCT FROM 'number' OR item->>'revision' !~ $integer$\A[0-9]+\Z$integer$
           OR (item ? 'erases' AND NOT claimgrind.json_shape(item->'erases',ARRAY['kind','id'])) THEN
            RAISE EXCEPTION 'invalid part structure' USING ERRCODE='CC004';
        END IF;
        INSERT INTO claimgrind.ledger_effects(operation_sequence,effect_index,aggregate_kind,aggregate_id,part_kind,part_id,revision,natural_key,retained,erases_kind,erases_id,compartment)
        VALUES(p_sequence,n,item->'aggregate'->>'kind',(item->'aggregate'->>'id')::uuid,item->'part'->>'kind',(item->'part'->>'id')::uuid,(item->>'revision')::bigint,item->>'naturalKey',item->'retained',item->'erases'->>'kind',(item->'erases'->>'id')::uuid,(item->>'compartment')::integer);
    END LOOP;
    FOR item IN SELECT value FROM jsonb_array_elements(p_compartments) LOOP
        IF NOT claimgrind.json_shape(item,ARRAY['ordinal','owner','commitment','nonce','nonceFingerprint','payload']) OR NOT claimgrind.json_shape(item->'owner',ARRAY['kind','id'])
           OR jsonb_typeof(item->'ordinal') IS DISTINCT FROM 'number' OR item->>'ordinal' !~ $integer$\A[0-9]+\Z$integer$
           OR jsonb_typeof(item->'commitment') IS DISTINCT FROM 'string' OR item->>'commitment' !~ $hash$\A[0-9a-f]{64}\Z$hash$
           OR jsonb_typeof(item->'nonce') IS DISTINCT FROM 'string' OR item->>'nonce' !~ $salt$\A[0-9a-f]{152}\Z$salt$
           OR jsonb_typeof(item->'nonceFingerprint') IS DISTINCT FROM 'string' OR item->>'nonceFingerprint' !~ $hash$\A[0-9a-f]{64}\Z$hash$
           OR jsonb_typeof(item->'payload') IS DISTINCT FROM 'string' OR length(item->>'payload') NOT BETWEEN 90 AND 65624 OR length(item->>'payload')%2<>0 OR item->>'payload' ~ '[^0-9a-f]' THEN
            RAISE EXCEPTION 'invalid owner compartment' USING ERRCODE='CC004';
        END IF;
        IF item->'owner'->>'kind'='FAMILY' AND EXISTS(SELECT 1 FROM claimgrind.ledger_effects e WHERE e.erases_kind=item->'owner'->>'kind' AND e.erases_id=(item->'owner'->>'id')::uuid AND e.operation_sequence<p_sequence) THEN
            RAISE EXCEPTION 'a cleared permanent owner cannot acquire private values' USING ERRCODE='CC004';
        END IF;
        INSERT INTO claimgrind.ledger_compartments(operation_sequence,ordinal,owner_kind,owner_id,commitment,nonce,nonce_fingerprint,payload)
        VALUES(p_sequence,(item->>'ordinal')::integer,item->'owner'->>'kind',(item->'owner'->>'id')::uuid,
               decode(item->>'commitment','hex'),decode(item->>'nonce','hex'),decode(item->>'nonceFingerprint','hex'),decode(item->>'payload','hex'));
    END LOOP;
    FOR effect IN SELECT * FROM claimgrind.ledger_effects
        WHERE operation_sequence=p_sequence AND part_kind='LINK' AND revision=1
    LOOP
        related_case:=(p_effects->effect.effect_index->>'relatedCase')::uuid;
        IF jsonb_array_length(p_effects)<>1 OR jsonb_array_length(p_compartments)<>1
           OR effect.aggregate_kind<>'FAMILY' OR effect.compartment IS NULL
           OR NOT EXISTS(SELECT 1 FROM claimgrind.cases c WHERE c.case_id=related_case AND c.snapshot IS NOT NULL)
           OR EXISTS(SELECT 1 FROM claimgrind.ledger_effects e WHERE e.erases_kind='FAMILY' AND e.erases_id=related_case)
           THEN RAISE EXCEPTION 'relationship requires a live target and a dedicated private compartment' USING ERRCODE='CC004';
        END IF;
        INSERT INTO claimgrind.ledger_link_dependencies VALUES
          (p_sequence,effect.compartment,effect.effect_index,effect.aggregate_id,related_case);
    END LOOP;
    FOR effect IN SELECT * FROM claimgrind.ledger_effects
        WHERE operation_sequence=p_sequence AND part_kind='ATTACHMENT' ORDER BY effect_index
    LOOP
        IF effect.retained->'withdrawn'='true'::jsonb THEN
            DELETE FROM claimgrind.case_attachments WHERE (case_id,attachment_id)=(effect.aggregate_id,effect.part_id);
        ELSE
            -- These fields bind to the stored evidence at append time and are never
            -- copied into the permanent effect. Native verification authenticates the contents.
            attachment_link:=p_effects->effect.effect_index->'attachmentLink';
            IF (CASE WHEN jsonb_typeof(attachment_link)='object'
                     THEN claimgrind.json_shape(attachment_link,ARRAY['blobId','length','keyedDigest','previewCandidate'])
                     ELSE false END) IS NOT TRUE
               OR jsonb_typeof(attachment_link->'previewCandidate') IS DISTINCT FROM 'boolean'
               OR jsonb_typeof(attachment_link->'blobId') IS DISTINCT FROM 'string'
               OR attachment_link->>'blobId' !~ $uuid$\A[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\Z$uuid$
               OR jsonb_typeof(attachment_link->'length') IS DISTINCT FROM 'number'
               OR attachment_link->>'length' !~ $length$\A[0-9]{1,16}\Z$length$
               OR jsonb_typeof(attachment_link->'keyedDigest') IS DISTINCT FROM 'string'
               OR attachment_link->>'keyedDigest' !~ $hash$\A[0-9a-f]{64}\Z$hash$ THEN
                RAISE EXCEPTION 'attachment addition requires a structural blob link' USING ERRCODE='CC004';
            END IF;
            blob_identity:=(attachment_link->>'blobId')::uuid;
            blob_length:=(attachment_link->>'length')::bigint;
            blob_digest:=decode(attachment_link->>'keyedDigest','hex');

            IF effect.retained->'introducesBlob'='true'::jsonb THEN
                IF consumed_payload OR p_attachment_payload IS NULL OR blob_identity<>effect.part_id THEN
                    RAISE EXCEPTION 'attachment addition requires its own declared blob' USING ERRCODE='CC004';
                END IF;
                INSERT INTO claimgrind.attachment_blobs(case_id,blob_id,operation_sequence,effect_index,length,digest,payload)
                  VALUES(effect.aggregate_id,blob_identity,p_sequence,effect.effect_index,blob_length,blob_digest,p_attachment_payload);
                consumed_payload:=true;
            ELSIF NOT EXISTS(
                SELECT 1 FROM claimgrind.attachment_blobs b
                  WHERE (b.case_id,b.blob_id)=(effect.aggregate_id,blob_identity)
                    AND (b.operation_sequence,b.effect_index)<(effect.operation_sequence,effect.effect_index)
                    AND b.length=blob_length AND b.digest=blob_digest AND b.payload IS NOT NULL
            ) THEN
                RAISE EXCEPTION 'attachment link does not match the earlier blob in its family' USING ERRCODE='CC004';
            END IF;
            INSERT INTO claimgrind.attachment_references(case_id,attachment_id,operation_sequence,effect_index,blob_id)
              VALUES(effect.aggregate_id,effect.part_id,p_sequence,effect.effect_index,blob_identity);
            INSERT INTO claimgrind.case_attachments(case_id,attachment_id,preview_candidate)
              VALUES(effect.aggregate_id,effect.part_id,(attachment_link->>'previewCandidate')::boolean);
        END IF;
    END LOOP;
    IF p_attachment_payload IS NOT NULL AND NOT consumed_payload THEN
        RAISE EXCEPTION 'attachment payload requires an accepting effect' USING ERRCODE='CC004';
    END IF;
    -- An accepted erasure clears what it covers in the same transaction; no caller can clear
    -- private contents on its own.
    FOR effect IN SELECT * FROM claimgrind.ledger_effects
                    WHERE operation_sequence=p_sequence AND erases_kind IS NOT NULL ORDER BY effect_index LOOP
        PERFORM claimgrind.clear_owner(effect.erases_kind,effect.erases_id);
    END LOOP;
    UPDATE claimgrind.ledger_head SET sequence=p_sequence,entry_hash=p_hash WHERE singleton;
END;
$$;

-- Application appends always name the acting person; operator authority has no actor.
CREATE FUNCTION claimgrind.append_operation(p_installation uuid,p_sequence bigint,p_previous_hash bytea,p_hash bytea,p_format smallint,p_operation uuid,p_actor uuid,p_recorded_at timestamptz,p_business_date date,p_aggregate_kind text,p_task text,p_structure jsonb,p_effects jsonb,p_compartments jsonb,p_attachment_payload bytea,p_signature bytea,p_seal bytea)
RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF p_actor IS NULL THEN
        RAISE EXCEPTION 'application operations require an acting person' USING ERRCODE='CC004';
    END IF;
    IF session_user <> 'claimgrind_runtime' THEN
        RAISE EXCEPTION 'application operations append through the runtime login' USING ERRCODE='CC004';
    END IF;
    PERFORM claimgrind.accept_operation(p_installation,p_sequence,p_previous_hash,p_hash,p_format,p_operation,p_actor,p_recorded_at,p_business_date,p_aggregate_kind,p_task,p_structure,p_effects,p_compartments,p_attachment_payload,p_signature,p_seal);
END;
$$;

-- Operator authority appends only through administration.
CREATE FUNCTION claimgrind.append_operator_operation(p_installation uuid,p_sequence bigint,p_previous_hash bytea,p_hash bytea,p_format smallint,p_operation uuid,p_recorded_at timestamptz,p_aggregate_kind text,p_task text,p_structure jsonb,p_effects jsonb,p_compartments jsonb,p_signature bytea,p_seal bytea)
RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF session_user <> 'claimgrind_admin' THEN
        RAISE EXCEPTION 'operator operations append through the administration login' USING ERRCODE='CC004';
    END IF;
    PERFORM claimgrind.accept_operation(p_installation,p_sequence,p_previous_hash,p_hash,p_format,p_operation,NULL,p_recorded_at,NULL,p_aggregate_kind,p_task,p_structure,p_effects,p_compartments,NULL,p_signature,p_seal);
END;
$$;

-- One selection owns the relationship dependencies covered by either endpoint.
CREATE FUNCTION claimgrind.erasure_relationships(case_identity uuid)
RETURNS SETOF claimgrind.ledger_link_dependencies
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT d.* FROM claimgrind.ledger_link_dependencies d
      WHERE case_identity IN (d.source_case_id,d.target_case_id);
$$;

-- An old eraser cannot clear private data accepted after its frontier.
CREATE FUNCTION claimgrind.clear_owner(target_kind text,target_id uuid)
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE frontier bigint; erase_index integer; erased bigint; covered bigint; removed_dependencies bigint;
BEGIN
    SELECT operation_sequence,effect_index INTO frontier,erase_index FROM claimgrind.ledger_effects
      WHERE erases_kind=target_kind AND erases_id=target_id ORDER BY operation_sequence DESC,effect_index DESC LIMIT 1;
    IF frontier IS NULL THEN RAISE EXCEPTION 'owner has no accepted erasure' USING ERRCODE='CC002'; END IF;
    IF target_kind='FAMILY' THEN
        UPDATE claimgrind.ledger_compartments c SET payload=NULL,nonce=NULL,nonce_fingerprint=NULL,relationship_cleared=true
          FROM claimgrind.erasure_relationships(target_id) d
          WHERE (c.operation_sequence,c.ordinal)=(d.operation_sequence,d.ordinal)
            AND (d.operation_sequence,d.effect_index)<(frontier,erase_index)
            AND c.payload IS NOT NULL;
        GET DIAGNOSTICS covered=ROW_COUNT;
        INSERT INTO claimgrind.ledger_link_coverage VALUES(frontier,erase_index,covered)
          ON CONFLICT (operation_sequence,effect_index) DO NOTHING;
        DELETE FROM claimgrind.ledger_link_dependencies d
          USING claimgrind.erasure_relationships(target_id) covered_dependency
          WHERE (d.operation_sequence,d.ordinal)=(covered_dependency.operation_sequence,covered_dependency.ordinal)
            AND (d.operation_sequence,d.effect_index)<(frontier,erase_index);
        GET DIAGNOSTICS removed_dependencies=ROW_COUNT;
        IF removed_dependencies<>covered THEN
            RAISE EXCEPTION 'relationship clearance does not cover its dependencies' USING ERRCODE='CC002';
        END IF;
        UPDATE claimgrind.case_links SET target_case_id=NULL,note=NULL
          WHERE (source_case_id=target_id OR target_case_id=target_id)
            AND target_case_id IS NOT NULL;
    ELSE
        covered:=0;
    END IF;
    UPDATE claimgrind.ledger_compartments c SET payload=NULL,nonce=NULL,nonce_fingerprint=NULL
      WHERE c.owner_kind=target_kind AND c.owner_id=target_id AND c.payload IS NOT NULL
        AND (c.operation_sequence,COALESCE((SELECT max(e.effect_index) FROM claimgrind.ledger_effects e WHERE e.operation_sequence=c.operation_sequence AND e.compartment=c.ordinal),-1))<(frontier,erase_index);
    GET DIAGNOSTICS erased=ROW_COUNT;
    IF target_kind='FAMILY' THEN
        DELETE FROM claimgrind.case_attachments WHERE case_id=target_id;
        UPDATE claimgrind.attachment_references r SET blob_id=NULL WHERE r.case_id=target_id
          AND r.blob_id IS NOT NULL AND (r.operation_sequence,r.effect_index)<(frontier,erase_index);
        UPDATE claimgrind.attachment_blobs b SET length=NULL,digest=NULL,payload=NULL WHERE b.case_id=target_id
          AND b.payload IS NOT NULL AND (b.operation_sequence,b.effect_index)<(frontier,erase_index);
    END IF;
    RETURN erased+covered;
END;
$$;

-- ---------------------------------------------------------------------------------------------
-- Projections. Derived from the ledger in the same transaction that appends to it; `verify`
-- recomputes them from the ledger and reports any divergence. The ledger remains authoritative.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE claimgrind.cases (
    -- The UUID of the operation which created the case.
    case_id uuid PRIMARY KEY CHECK (case_id <> '00000000-0000-0000-0000-000000000000'),
    -- Permanent reference from the opening effect.
    case_reference text COLLATE "C" NOT NULL,
    revision bigint NOT NULL CHECK (revision BETWEEN 1 AND 9007199254740991),
    state text NOT NULL CHECK (state ~ '^[A-Z][A-Z_]{0,39}$'),

    snapshot bytea,
    status text CHECK (status ~ '^[A-Z][A-Z_]{0,39}$'),
    progress text CHECK (progress ~ '^[A-Z][A-Z_]{0,39}$'),
    changed_at timestamptz NOT NULL CHECK (
        changed_at BETWEEN TIMESTAMPTZ '0001-01-01T00:00:00Z'
                       AND TIMESTAMPTZ '9999-12-31T23:59:59.999999Z'
    ),
    search_text text CHECK (search_text IS NULL OR octet_length(search_text) BETWEEN 1 AND 1048576),
    received_on date CHECK (received_on BETWEEN DATE '0001-01-01' AND DATE '9999-12-31'),
    registered_on date NOT NULL CHECK (registered_on BETWEEN DATE '0001-01-01' AND DATE '9999-12-31'),
    closed_on date CHECK (closed_on BETWEEN DATE '0001-01-01' AND DATE '9999-12-31'),
    last_activity_on date NOT NULL CHECK (last_activity_on BETWEEN DATE '0001-01-01' AND DATE '9999-12-31'),
    claimed_amount numeric(21,3),
    claimed_currency text CHECK (claimed_currency ~ '^[A-Z]{3}$'),
    payable_amount numeric(21,3),
    payment_review boolean,
    outcome text CHECK (outcome ~ '^[A-Z][A-Z_]{0,39}$'),
    work_search_text text,
    responsible_actor uuid,
    follow_up date CHECK (follow_up BETWEEN DATE '0001-01-01' AND DATE '9999-12-31'),
    deadline_due date CHECK (deadline_due BETWEEN DATE '0001-01-01' AND DATE '9999-12-31'),
    payable_currency text CHECK (payable_currency ~ '^[A-Z]{3}$'),

    -- Printable ASCII without space: PRECIS IdentifierClass's ASCII subset (RFC 8264 4.2).
    -- The format bounds encoded storage; Domain owns reference and financial admission.
    CONSTRAINT reference_shape CHECK (case_reference ~ '^[!-~]+$' AND octet_length(case_reference)<=32768),
    CONSTRAINT private_shape CHECK ((snapshot IS NULL)=(status IS NULL) AND (snapshot IS NULL)=(progress IS NULL)
        AND (snapshot IS NULL)=(search_text IS NULL)
        AND (snapshot IS NOT NULL OR (received_on IS NULL AND claimed_amount IS NULL AND payment_review IS NULL AND outcome IS NULL AND payable_amount IS NULL AND responsible_actor IS NULL AND follow_up IS NULL AND deadline_due IS NULL AND work_search_text IS NULL))),
    CONSTRAINT claimed_shape CHECK ((claimed_amount IS NULL) = (claimed_currency IS NULL)),
    CONSTRAINT payable_shape CHECK ((payable_amount IS NULL) = (payable_currency IS NULL)),
    CONSTRAINT snapshot_size CHECK (snapshot IS NULL OR octet_length(snapshot) BETWEEN 1 AND 32768)
);

-- One case per reference regardless of ASCII letter case; also the list order and keyset.
CREATE UNIQUE INDEX cases_reference_key ON claimgrind.cases (upper(case_reference COLLATE "C"));

CREATE INDEX cases_search ON claimgrind.cases USING gin (search_text public.gin_trgm_ops);
CREATE INDEX cases_work_search ON claimgrind.cases USING gin (work_search_text public.gin_trgm_ops);

CREATE INDEX cases_facets ON claimgrind.cases (state, status, progress);
CREATE INDEX cases_recent ON claimgrind.cases (changed_at DESC, upper(case_reference COLLATE "C"));
CREATE INDEX cases_received ON claimgrind.cases (received_on ASC NULLS LAST, upper(case_reference COLLATE "C"));

-- Payment IDs and removal markers remain reserved. Parent erasure clears private amounts and dates.
CREATE TABLE claimgrind.case_payments (
    payment_id uuid PRIMARY KEY CHECK (payment_id <> '00000000-0000-0000-0000-000000000000'),
    case_id uuid NOT NULL REFERENCES claimgrind.cases(case_id),
    accepting_sequence bigint NOT NULL REFERENCES claimgrind.ledger(sequence),
    effect_index integer NOT NULL CHECK (effect_index BETWEEN 0 AND 49),
    FOREIGN KEY(accepting_sequence,effect_index) REFERENCES claimgrind.ledger_effects(operation_sequence,effect_index),
    payment_date date CHECK (payment_date BETWEEN DATE '0001-01-01' AND DATE '9999-12-31'),
    paid_amount numeric(21,3),
    currency text CHECK (currency ~ '^[A-Z]{3}$'),
    direction text CHECK (direction ~ '^[A-Z][A-Z_]{0,39}$'),
    reference text,
    payee_id uuid,
    removed boolean NOT NULL,
    CONSTRAINT payment_private_shape CHECK ((payment_date IS NULL) = (paid_amount IS NULL)
        AND (payment_date IS NULL) = (currency IS NULL) AND (payment_date IS NULL) = (direction IS NULL)
        AND (payment_date IS NOT NULL OR (reference IS NULL AND payee_id IS NULL))),
    UNIQUE (accepting_sequence, effect_index)
);
CREATE INDEX case_payments_current_order ON claimgrind.case_payments(case_id,accepting_sequence DESC,effect_index DESC) WHERE NOT removed AND payment_date IS NOT NULL;
-- Erasure checks and payee references find a family's payments by index condition.
CREATE INDEX case_payments_family_payee ON claimgrind.case_payments(case_id,payee_id);
CREATE TABLE claimgrind.case_payment_totals (
    case_id uuid NOT NULL REFERENCES claimgrind.cases(case_id),
    currency text NOT NULL CHECK (currency ~ '^[A-Z]{3}$'),
    paid numeric(43,3) NOT NULL,
    returned numeric(43,3) NOT NULL,
    PRIMARY KEY (case_id,currency)
);

CREATE TABLE claimgrind.actors (
    revision bigint NOT NULL CHECK (revision BETWEEN 1 AND 9007199254740991),
    -- The operation ID of the people entry that registered the actor.
    actor_id uuid PRIMARY KEY CHECK (actor_id <> '00000000-0000-0000-0000-000000000000'),
    principal_key text COLLATE "C" NOT NULL UNIQUE CHECK (principal_key ~ $key$\A[0-9a-f]{64}\Z$key$),
    principal_kind text NOT NULL CHECK (principal_kind ~ '^[A-Z][A-Z_]{0,39}$'),
    issuer text NOT NULL CHECK (octet_length(issuer) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(issuer)),
    subject text NOT NULL CHECK (octet_length(subject) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(subject)),
    enabled boolean NOT NULL,
    credential_generation bigint NOT NULL CHECK (credential_generation BETWEEN 1 AND 9007199254740991),
    credential_cutoff timestamptz NOT NULL CHECK (isfinite(credential_cutoff)),
    display_name text CHECK (display_name IS NULL OR (octet_length(display_name) BETWEEN 1 AND 1024 AND claimgrind.is_interchange_text(display_name))),
    contact text CHECK (contact IS NULL OR (octet_length(contact) BETWEEN 1 AND 1024 AND claimgrind.is_interchange_text(contact))),
    display_name_search text CHECK (display_name_search IS NULL OR (octet_length(display_name_search) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(display_name_search))),
    contact_search text CHECK (contact_search IS NULL OR (octet_length(contact_search) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(contact_search))),
    digest_email text CHECK (digest_email IS NULL OR (octet_length(digest_email) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(digest_email))),
    CONSTRAINT actor_profile_shape CHECK ((display_name IS NOT NULL OR (contact IS NULL AND digest_email IS NULL)) AND ((display_name IS NULL)=(display_name_search IS NULL)) AND ((contact IS NULL)=(contact_search IS NULL)))
);

-- A post-commit publication bounds provider freshness, even when a person write
-- waited for locks or its acknowledgement was lost. This evidence survives projection rebuilds.
CREATE TABLE claimgrind.credential_publications (
    actor_id uuid PRIMARY KEY REFERENCES claimgrind.ledger(operation_id),
    generation bigint NOT NULL REFERENCES claimgrind.ledger(sequence),
    confirmed_at timestamptz NOT NULL CHECK (isfinite(confirmed_at))
);

-- Publishes each committed credential generation at this server's clock, never earlier than its
-- cutoff or a newer publication. Writers reach the table only through this function, so no
-- caller chooses the confirmation instant. The caller supplies its own clock and the largest
-- lead the core tolerates; a writer whose clock disagrees publishes nothing.
CREATE FUNCTION claimgrind.settle_credential_publications(p_observed timestamptz,p_lead double precision)
RETURNS bigint LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    WITH observed AS MATERIALIZED(SELECT clock_timestamp() AS instant),
    settled AS (
        INSERT INTO claimgrind.credential_publications(actor_id,generation,confirmed_at)
        SELECT a.actor_id,a.credential_generation,o.instant
        FROM claimgrind.actors a CROSS JOIN observed o
        LEFT JOIN claimgrind.credential_publications p ON p.actor_id=a.actor_id
        WHERE a.credential_generation > coalesce(p.generation,0)
        AND o.instant >= greatest(a.credential_cutoff,p.confirmed_at)
        AND abs(extract(epoch FROM (o.instant-p_observed))) <= p_lead
        ON CONFLICT(actor_id) DO UPDATE SET generation=EXCLUDED.generation,confirmed_at=EXCLUDED.confirmed_at
        WHERE credential_publications.generation < EXCLUDED.generation
        RETURNING 1
    )
    SELECT count(*) FROM settled;
$$;

CREATE INDEX actors_display_name ON claimgrind.actors USING gin (display_name_search public.gin_trgm_ops);
CREATE INDEX actors_contact ON claimgrind.actors USING gin (contact_search public.gin_trgm_ops);

CREATE FUNCTION claimgrind.digest_observed_at()
RETURNS timestamptz LANGUAGE sql VOLATILE SET search_path=pg_catalog,pg_temp AS $$
    SELECT clock_timestamp()
$$;

CREATE TABLE claimgrind.digest_retention (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    latest_authorized_day date CHECK (isfinite(latest_authorized_day)),
    pruned_through date CHECK (isfinite(pruned_through)),
    CHECK (pruned_through IS NULL OR (latest_authorized_day IS NOT NULL AND pruned_through<latest_authorized_day))
);
INSERT INTO claimgrind.digest_retention DEFAULT VALUES;

CREATE TABLE claimgrind.digest_runs (
    -- An actor's creation operation survives projection rebuilds.
    actor_id uuid NOT NULL REFERENCES claimgrind.ledger(operation_id),
    scheduled_date date NOT NULL CHECK (isfinite(scheduled_date)),
    authorized_date date NOT NULL CHECK (isfinite(authorized_date) AND scheduled_date<=authorized_date),
    attempt_id uuid NOT NULL UNIQUE CHECK (attempt_id<>'00000000-0000-0000-0000-000000000000'),
    authorized_at timestamptz NOT NULL CHECK (isfinite(authorized_at)),
    deadline timestamptz NOT NULL CHECK (isfinite(deadline) AND deadline>authorized_at),
    outcome text CHECK (outcome IS NULL OR outcome ~ '^[A-Z][A-Z_]{0,39}$'),
    completed_at timestamptz,
    PRIMARY KEY (actor_id,authorized_date),
    UNIQUE (actor_id,scheduled_date),
    CHECK ((outcome IS NULL)=(completed_at IS NULL)),
    CHECK (completed_at IS NULL OR (isfinite(completed_at) AND completed_at>=authorized_at))
);

CREATE INDEX digest_runs_pending ON claimgrind.digest_runs(deadline) WHERE outcome IS NULL;
CREATE INDEX digest_runs_retention ON claimgrind.digest_runs(authorized_date);

CREATE FUNCTION claimgrind.digest_attempt_guard()
RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_OP='INSERT' THEN
        UPDATE claimgrind.digest_retention
        SET latest_authorized_day=greatest(latest_authorized_day,NEW.authorized_date)
        WHERE singleton AND (pruned_through IS NULL OR NEW.scheduled_date>pruned_through);
        IF NOT FOUND THEN
            RAISE EXCEPTION 'digest occurrence is covered by retained evidence' USING ERRCODE='CC003';
        END IF;
    ELSIF OLD.outcome IS NOT NULL OR NEW.outcome IS NULL
       OR (NEW.actor_id,NEW.scheduled_date,NEW.authorized_date,NEW.attempt_id,NEW.authorized_at,NEW.deadline)
          IS DISTINCT FROM (OLD.actor_id,OLD.scheduled_date,OLD.authorized_date,OLD.attempt_id,OLD.authorized_at,OLD.deadline) THEN
        RAISE EXCEPTION 'digest attempt identity and terminal outcome are immutable' USING ERRCODE='CC003';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER digest_attempt_guard BEFORE INSERT OR UPDATE ON claimgrind.digest_runs
    FOR EACH ROW EXECUTE FUNCTION claimgrind.digest_attempt_guard();

-- The caller has the ledger gate. Retain rows at the latest authorization
-- date and retain a monotone cutoff for any older attempts this removes.
CREATE FUNCTION claimgrind.prune_digest_attempts(p_before date,p_limit integer)
RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    WITH candidates AS MATERIALIZED (
        SELECT attempt_id,authorized_date FROM claimgrind.digest_runs,claimgrind.digest_retention
        WHERE authorized_date<p_before AND authorized_date<latest_authorized_day AND outcome IS NOT NULL
        ORDER BY authorized_date,attempt_id LIMIT p_limit FOR UPDATE OF digest_runs SKIP LOCKED
    ), deleted AS (
        DELETE FROM claimgrind.digest_runs d USING candidates c WHERE d.attempt_id=c.attempt_id
        RETURNING c.authorized_date
    )
    UPDATE claimgrind.digest_retention
    SET pruned_through=greatest(pruned_through,(SELECT max(authorized_date) FROM deleted))
    WHERE singleton AND EXISTS(SELECT FROM deleted);
END;
$$;

-- Bounded authentication hints, never ledger evidence. Identity includes principal kind.
CREATE TABLE claimgrind.access_request (
    principal_key text COLLATE "C" PRIMARY KEY CHECK (principal_key ~ $key$\A[0-9a-f]{64}\Z$key$),
    principal_kind text NOT NULL CHECK (principal_kind ~ '^[A-Z][A-Z_]{0,39}$'),
    issuer text COLLATE "C" NOT NULL CHECK (octet_length(issuer) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(issuer)),
    subject text COLLATE "C" NOT NULL CHECK (octet_length(subject) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(subject)),
    first_seen timestamptz NOT NULL,
    last_seen timestamptz NOT NULL CHECK (last_seen>=first_seen),
    name text CHECK (name IS NULL OR (octet_length(name) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(name))),
    preferred_username text CHECK (preferred_username IS NULL OR (octet_length(preferred_username) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(preferred_username))),
    email text CHECK (email IS NULL OR (octet_length(email) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(email))),
    email_verified boolean NOT NULL DEFAULT false CHECK (email IS NOT NULL OR NOT email_verified),
    -- HMAC-SHA-256 of every other column under a key derived from the installation data key; the
    -- writer omits a row that does not verify.
    mac bytea NOT NULL CHECK (octet_length(mac)=32)
);
CREATE INDEX access_request_seen ON claimgrind.access_request(last_seen DESC,principal_key);

-- A transactionally changed observation of independently written inbox rows.
CREATE TABLE claimgrind.access_request_generation (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    generation bigint NOT NULL DEFAULT 0 CHECK (generation >= 0)
);
INSERT INTO claimgrind.access_request_generation DEFAULT VALUES;

CREATE FUNCTION claimgrind.advance_access_request_generation()
RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    UPDATE claimgrind.access_request_generation SET generation=generation+1 WHERE singleton;
    RETURN NULL;
END;
$$;
CREATE TRIGGER access_request_generation AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE
ON claimgrind.access_request FOR EACH STATEMENT EXECUTE FUNCTION claimgrind.advance_access_request_generation();

-- The owner installation transaction supplies the Core retention period. A pruning caller cannot
-- shorten it; the runtime has read-only access to this installation value.
CREATE TABLE claimgrind.disclosure_retention (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    months integer NOT NULL CHECK (months > 0)
);

-- Operational disclosure evidence is independent of ledger order and case erasure. Each row is
-- signed and sealed by the writer and hash-chained in id order; ids are gap-free chain positions
-- assigned under the head lock, so id order is commit order.
CREATE TABLE claimgrind.disclosure_trail (
    id bigint PRIMARY KEY CHECK (id BETWEEN 1 AND 9007199254740991),
    recorded_at timestamptz NOT NULL CHECK (isfinite(recorded_at)),
    actor_id uuid NOT NULL CHECK (actor_id <> '00000000-0000-0000-0000-000000000000'),
    kind text COLLATE "C" NOT NULL CHECK (kind ~ '^[A-Z][A-Z_]*$'),
    case_id uuid CHECK (case_id <> '00000000-0000-0000-0000-000000000000'),
    attachment_id uuid CHECK (attachment_id <> '00000000-0000-0000-0000-000000000000'),
    outcome text COLLATE "C" NOT NULL CHECK (outcome ~ '^[A-Z][A-Z_]*$'),
    export_query text COLLATE "C",
    export_filtered boolean,
    export_paged boolean,
    export_order text COLLATE "C",
    export_grouping text COLLATE "C",
    export_row_count integer,
    disclosed_count integer CHECK (disclosed_count >= 0),
    disclosed_cases uuid[],
    disclosed_people uuid[],
    CHECK ((disclosed_count IS NULL AND disclosed_cases IS NULL AND disclosed_people IS NULL)
        OR (disclosed_count IS NOT NULL AND disclosed_cases IS NOT NULL AND disclosed_people IS NOT NULL
            AND array_position(disclosed_cases,NULL) IS NULL AND array_position(disclosed_people,NULL) IS NULL)),

    CHECK (
        (export_query IS NULL AND export_filtered IS NULL AND export_paged IS NULL
            AND export_order IS NULL AND export_grouping IS NULL AND export_row_count IS NULL)
        OR (export_query IS NOT NULL AND export_filtered IS NOT NULL
            AND export_paged IS NOT NULL AND export_row_count IS NOT NULL AND export_row_count >= 0)
    ),
    event_id uuid NOT NULL UNIQUE CHECK (event_id <> '00000000-0000-0000-0000-000000000000'),
    content_digest bytea NOT NULL CHECK (octet_length(content_digest)=32),
    signature bytea NOT NULL CHECK (octet_length(signature)=64),
    previous_hash bytea NOT NULL CHECK (octet_length(previous_hash)=32),
    entry_hash bytea NOT NULL CHECK (octet_length(entry_hash)=32)
);

-- The chain head: the last appended position and its hash. Genesis is position 0 with zero bytes.
CREATE TABLE claimgrind.disclosure_head (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    id bigint NOT NULL CHECK (id BETWEEN 0 AND 9007199254740991),
    entry_hash bytea NOT NULL CHECK (octet_length(entry_hash)=32)
);
INSERT INTO claimgrind.disclosure_head(id,entry_hash) VALUES(0,decode(repeat('00',32),'hex'));

CREATE INDEX disclosure_trail_recorded ON claimgrind.disclosure_trail(recorded_at,id);
CREATE INDEX disclosure_trail_actor ON claimgrind.disclosure_trail(actor_id,recorded_at,id);
CREATE INDEX disclosure_trail_case ON claimgrind.disclosure_trail(case_id,recorded_at,id);
CREATE INDEX disclosure_trail_kind ON claimgrind.disclosure_trail(kind,recorded_at,id);

CREATE FUNCTION claimgrind.disclosure_guard()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_RELID='claimgrind.disclosure_trail'::regclass AND TG_OP='DELETE'
       AND current_setting('claimgrind.disclosure_pruning',true)='on'
       AND current_user=pg_get_userbyid((SELECT relowner FROM pg_catalog.pg_class WHERE oid=TG_RELID)) THEN
        RETURN OLD;
    END IF;
    RAISE EXCEPTION 'disclosure evidence can only be deleted by retention pruning' USING ERRCODE='CC003';
END;
$$;
CREATE TRIGGER disclosure_trail_guard BEFORE UPDATE OR DELETE ON claimgrind.disclosure_trail
FOR EACH ROW EXECUTE FUNCTION claimgrind.disclosure_guard();
CREATE TRIGGER disclosure_trail_no_truncate BEFORE TRUNCATE ON claimgrind.disclosure_trail
FOR EACH STATEMENT EXECUTE FUNCTION claimgrind.disclosure_guard();
CREATE TRIGGER disclosure_retention_guard BEFORE UPDATE OR DELETE OR TRUNCATE ON claimgrind.disclosure_retention
FOR EACH STATEMENT EXECUTE FUNCTION claimgrind.disclosure_guard();

-- The application authorizes the actor in the snapshot that calls this reader. Give the
-- runtime only this keyset read rather than direct SELECT on the trail's storage columns.
CREATE FUNCTION claimgrind.read_disclosure_trail(
    p_actor uuid, p_case uuid, p_kind text, p_from timestamptz, p_until timestamptz,
    p_before_time timestamptz, p_before_id bigint, p_through_id bigint, p_limit integer
)
RETURNS SETOF claimgrind.disclosure_trail LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT t.* FROM claimgrind.disclosure_trail t
    WHERE (p_actor IS NULL OR t.actor_id=p_actor)
      AND (p_case IS NULL OR t.case_id=p_case OR p_case=ANY(t.disclosed_cases))
      AND (p_kind IS NULL OR t.kind=p_kind)
      AND (p_from IS NULL OR t.recorded_at>=p_from)
      AND (p_until IS NULL OR t.recorded_at<p_until)
      AND t.id <= p_through_id
      AND (p_before_time IS NULL OR (t.recorded_at,t.id)<(p_before_time,p_before_id))
    ORDER BY t.recorded_at DESC,t.id DESC
    LIMIT p_limit
$$;

CREATE FUNCTION claimgrind.disclosure_trail_upper_bound()
RETURNS bigint LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT id FROM claimgrind.disclosure_head WHERE singleton
$$;

-- Locks the chain head in the caller's transaction and returns it, so the writer can sign the link
-- of the row it appends next.
CREATE FUNCTION claimgrind.lock_disclosure_head(OUT head_id bigint, OUT head_hash bytea)
LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT id,entry_hash FROM claimgrind.disclosure_head WHERE singleton FOR UPDATE
$$;

-- Appends one disclosure the writer signed and sealed at the chain position it locked. The
-- writer's signature and seal cover the link: SHA-256 over a domain prefix, the installation, the
-- row id, the previous hash and the content digest. The seal is HMAC-SHA-256 under the ledger seal
-- key over that link, so the runtime credential alone cannot record evidence; verify checks the
-- signature over the link it rebuilds from the stored row, so rows cannot be deleted and re-linked
-- without the writer's key. recorded_at is the database clock the writer read in this transaction;
-- the bound refuses replayed seals.
CREATE FUNCTION claimgrind.append_disclosure(
    p_event uuid, p_recorded_at timestamptz, p_actor uuid, p_kind text, p_case uuid, p_attachment uuid,
    p_outcome text, p_export_query text, p_export_filtered boolean, p_export_paged boolean,
    p_export_order text, p_export_grouping text, p_export_row_count integer, p_disclosed_count integer,
    p_disclosed_cases uuid[], p_disclosed_people uuid[], p_id bigint, p_previous bytea,
    p_digest bytea, p_signature bytea, p_seal bytea,
    OUT appended_id bigint, OUT appended_hash bytea)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE head_id bigint; head_hash bytea; link bytea;
BEGIN
    IF p_digest IS NULL OR octet_length(p_digest)<>32 OR p_id IS NULL OR p_previous IS NULL
       OR octet_length(p_previous)<>32 THEN
        RAISE EXCEPTION 'disclosure is not sealed by the ledger key' USING ERRCODE='CC004';
    END IF;
    link:=sha256(convert_to('claimgrind disclosure link v2','UTF8')
        ||uuid_send((SELECT installation_id FROM claimgrind.installation WHERE singleton))
        ||int8send(p_id)||p_previous||p_digest);
    IF p_seal IS DISTINCT FROM claimgrind.hmac_sha256(
           (SELECT seal_key FROM claimgrind.ledger_seal WHERE singleton),
           convert_to('claimgrind disclosure seal v2','UTF8')||link) THEN
        RAISE EXCEPTION 'disclosure is not sealed by the ledger key' USING ERRCODE='CC004';
    END IF;
    IF p_recorded_at IS NULL OR p_recorded_at<clock_timestamp()-interval '5 minutes'
       OR p_recorded_at>clock_timestamp()+interval '5 seconds' THEN
        RAISE EXCEPTION 'disclosure time is outside the append window' USING ERRCODE='CC005';
    END IF;
    SELECT h.id,h.entry_hash INTO STRICT head_id,head_hash FROM claimgrind.disclosure_head h WHERE singleton FOR UPDATE;
    IF p_id<>head_id+1 OR p_previous<>head_hash THEN
        RAISE EXCEPTION 'disclosure does not extend the current head' USING ERRCODE='CC001';
    END IF;
    appended_id:=head_id+1;
    appended_hash:=sha256(convert_to('claimgrind disclosure chain v1','UTF8')||head_hash||p_digest);
    INSERT INTO claimgrind.disclosure_trail(id,recorded_at,actor_id,kind,case_id,attachment_id,outcome,
        export_query,export_filtered,export_paged,export_order,export_grouping,export_row_count,
        disclosed_count,disclosed_cases,disclosed_people,event_id,content_digest,signature,previous_hash,entry_hash)
    VALUES(appended_id,p_recorded_at,p_actor,p_kind,p_case,p_attachment,p_outcome,
        p_export_query,p_export_filtered,p_export_paged,p_export_order,p_export_grouping,p_export_row_count,
        p_disclosed_count,p_disclosed_cases,p_disclosed_people,p_event,p_digest,p_signature,head_hash,appended_hash);
    UPDATE claimgrind.disclosure_head SET id=appended_id,entry_hash=appended_hash WHERE singleton;
END;
$$;

CREATE FUNCTION claimgrind.prune_disclosure_trail(p_cutoff timestamptz, p_months integer)
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE retention integer; removed bigint; prior_marker text;
BEGIN
    SELECT months INTO STRICT retention FROM claimgrind.disclosure_retention WHERE singleton;
    IF p_months IS DISTINCT FROM retention OR p_cutoff IS NULL OR NOT isfinite(p_cutoff)
       OR p_cutoff>date_subtract(clock_timestamp(),make_interval(months => retention),'UTC') THEN
        RAISE EXCEPTION 'invalid disclosure retention cutoff' USING ERRCODE='CC005';
    END IF;

    -- Pruning removes only a prefix of the chain and keeps its newest expired row as the boundary,
    -- so verify can tell pruning from deletion. One pruner at a time.
    PERFORM pg_advisory_xact_lock(hashtext('claimgrind.disclosure_trail.prune'));
    -- Scope the marker to this deletion. Rollback restores it if deletion fails.
    prior_marker:=current_setting('claimgrind.disclosure_pruning',true);
    PERFORM set_config('claimgrind.disclosure_pruning','on',true);
    WITH window_rows AS MATERIALIZED (
        SELECT id,recorded_at FROM claimgrind.disclosure_trail ORDER BY id LIMIT 129
    ), expired AS MATERIALIZED (
        SELECT w.id FROM window_rows w
        WHERE w.id < coalesce((SELECT min(f.id) FROM window_rows f WHERE f.recorded_at>=p_cutoff),9007199254740992)
    ), candidates AS MATERIALIZED (
        SELECT id FROM expired WHERE id < (SELECT max(id) FROM expired)
    )
    DELETE FROM claimgrind.disclosure_trail t USING candidates c WHERE t.id=c.id;
    GET DIAGNOSTICS removed=ROW_COUNT;
    PERFORM set_config('claimgrind.disclosure_pruning',prior_marker,true);
    RETURN removed;
END;
$$;


ALTER TABLE claimgrind.cases ADD CONSTRAINT cases_responsible_actor
    FOREIGN KEY (responsible_actor) REFERENCES claimgrind.actors (actor_id);
CREATE INDEX cases_responsible ON claimgrind.cases (responsible_actor, upper(case_reference COLLATE "C")) WHERE responsible_actor IS NOT NULL;
CREATE INDEX cases_follow_up ON claimgrind.cases (follow_up ASC NULLS LAST, upper(case_reference COLLATE "C"));
CREATE INDEX cases_due ON claimgrind.cases (follow_up, upper(case_reference COLLATE "C")) WHERE state='ACTIVE' AND status='OPENED' AND follow_up IS NOT NULL;

-- Bounded independently revisioned work; OPEN establishes an empty revision-zero root.
CREATE TABLE claimgrind.case_work (
    case_id uuid PRIMARY KEY REFERENCES claimgrind.cases(case_id),
    revision bigint NOT NULL CHECK (revision BETWEEN 0 AND 9007199254740991),
    snapshot bytea CHECK (snapshot IS NULL OR octet_length(snapshot) BETWEEN 1 AND 32768),
    responsible_actor uuid REFERENCES claimgrind.actors(actor_id),
    handling_summary text CHECK (handling_summary IS NULL OR (octet_length(handling_summary) BETWEEN 1 AND 4096 AND claimgrind.is_interchange_text(handling_summary))),
    search_text text,
    changed_at timestamptz,
    recorded_by uuid REFERENCES claimgrind.actors(actor_id),
    summary_changed_at timestamptz,
    summary_recorded_by uuid REFERENCES claimgrind.actors(actor_id),
    CHECK ((handling_summary IS NULL AND summary_changed_at IS NULL AND summary_recorded_by IS NULL) OR (handling_summary IS NOT NULL AND summary_changed_at IS NOT NULL AND summary_recorded_by IS NOT NULL)),
    CHECK ((revision=0 AND changed_at IS NULL AND recorded_by IS NULL AND responsible_actor IS NULL AND handling_summary IS NULL) OR (revision>0 AND changed_at IS NOT NULL AND recorded_by IS NOT NULL)),
    CHECK (snapshot IS NOT NULL OR (responsible_actor IS NULL AND handling_summary IS NULL AND search_text IS NULL))
);
-- Deleting a person row finds the work that names it by index condition.
CREATE INDEX case_work_recorded_by ON claimgrind.case_work(recorded_by);
CREATE INDEX case_work_responsible ON claimgrind.case_work(responsible_actor);
CREATE INDEX case_work_summary_recorded_by ON claimgrind.case_work(summary_recorded_by);

-- Identity and parent survive erasure; all action/date/state/search bytes are erasable.
CREATE TABLE claimgrind.reminders (
    reminder_id uuid PRIMARY KEY CHECK (reminder_id <> '00000000-0000-0000-0000-000000000000'),
    case_id uuid NOT NULL REFERENCES claimgrind.cases(case_id),
    revision bigint NOT NULL CHECK (revision BETWEEN 1 AND 9007199254740991),
    snapshot bytea CHECK (snapshot IS NULL OR octet_length(snapshot) BETWEEN 1 AND 32768),
    state text CHECK (state ~ '^[A-Z][A-Z_]{0,39}$'),
    action text CHECK (action IS NULL OR (octet_length(action) BETWEEN 1 AND 1024 AND claimgrind.is_interchange_text(action))),
    due date CHECK (due BETWEEN DATE '0001-01-01' AND DATE '9999-12-31'),
    kind text CHECK (kind ~ '^[A-Z][A-Z_]{0,39}$'),
    done_on date CHECK (done_on BETWEEN DATE '0001-01-01' AND DATE '9999-12-31'),
    search_text text,
    changed_at timestamptz NOT NULL,
    recorded_by uuid NOT NULL REFERENCES claimgrind.actors(actor_id),
    CHECK (((snapshot IS NULL) AND state IS NULL AND action IS NULL AND due IS NULL AND kind IS NULL AND done_on IS NULL AND search_text IS NULL) OR (snapshot IS NOT NULL AND state IS NOT NULL AND action IS NOT NULL AND due IS NOT NULL AND kind IS NOT NULL AND search_text IS NOT NULL))
);
CREATE INDEX reminders_parent ON claimgrind.reminders(case_id,state,due,reminder_id);
CREATE INDEX reminders_state_due ON claimgrind.reminders(state,due,reminder_id) WHERE snapshot IS NOT NULL;
CREATE INDEX reminders_recorded_by ON claimgrind.reminders(recorded_by);

CREATE TABLE claimgrind.notes (
    note_id uuid PRIMARY KEY CHECK (note_id <> '00000000-0000-0000-0000-000000000000'),
    case_id uuid NOT NULL REFERENCES claimgrind.cases(case_id),
    created_sequence bigint NOT NULL REFERENCES claimgrind.ledger(sequence),
    created_effect_index integer NOT NULL CHECK (created_effect_index BETWEEN 0 AND 49),
    UNIQUE(created_sequence,created_effect_index),
    FOREIGN KEY(created_sequence,created_effect_index) REFERENCES claimgrind.ledger_effects(operation_sequence,effect_index),
    text text CHECK (text IS NULL OR (octet_length(text) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(text)))
);
CREATE INDEX notes_current ON claimgrind.notes(case_id,created_sequence DESC) WHERE text IS NOT NULL;
CREATE INDEX notes_family ON claimgrind.notes(case_id);

CREATE TABLE claimgrind.case_parties (
    party_id uuid PRIMARY KEY CHECK (party_id <> '00000000-0000-0000-0000-000000000000'),
    case_id uuid NOT NULL REFERENCES claimgrind.cases(case_id),
    revision bigint NOT NULL CHECK (revision BETWEEN 1 AND 9007199254740991),
    created_sequence bigint NOT NULL,
    created_effect_index integer NOT NULL CHECK (created_effect_index BETWEEN 0 AND 49),
    UNIQUE(case_id,party_id),
    UNIQUE(created_sequence,created_effect_index),
    FOREIGN KEY(created_sequence,created_effect_index) REFERENCES claimgrind.ledger_effects(operation_sequence,effect_index),
    removed boolean NOT NULL,
    role text CHECK (role IS NULL OR role ~ '^[A-Z][A-Z_]{0,39}$'),
    name text CHECK (name IS NULL OR (octet_length(name) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(name))),
    details text CHECK (details IS NULL OR (octet_length(details) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(details))),
    CHECK ((role IS NULL AND name IS NULL AND details IS NULL) OR role IS NOT NULL)
);
CREATE INDEX case_parties_current ON claimgrind.case_parties(case_id,created_sequence,created_effect_index) WHERE NOT removed;
ALTER TABLE claimgrind.case_payments ADD CONSTRAINT payment_payee_ownership
    FOREIGN KEY (case_id,payee_id) REFERENCES claimgrind.case_parties(case_id,party_id)
    DEFERRABLE INITIALLY DEFERRED;


CREATE TABLE claimgrind.case_links (
    link_id uuid PRIMARY KEY CHECK (link_id <> '00000000-0000-0000-0000-000000000000'),
    source_case_id uuid NOT NULL REFERENCES claimgrind.cases(case_id),
    target_case_id uuid REFERENCES claimgrind.cases(case_id) DEFERRABLE INITIALLY DEFERRED,
    revision bigint NOT NULL CHECK (revision BETWEEN 1 AND 9007199254740991),
    removed boolean NOT NULL,
    note text CHECK (note IS NULL OR (octet_length(note) BETWEEN 1 AND 32768 AND claimgrind.is_interchange_text(note))),
    CHECK (target_case_id IS NOT NULL OR note IS NULL),
    CHECK (NOT removed OR target_case_id IS NULL)
);
CREATE INDEX case_links_source ON claimgrind.case_links(source_case_id);
CREATE INDEX case_links_target ON claimgrind.case_links(target_case_id);

CREATE TABLE claimgrind.grants (
    granted_sequence bigint NOT NULL REFERENCES claimgrind.ledger (sequence),
    granted_effect_index integer NOT NULL CHECK (granted_effect_index BETWEEN 0 AND 49),
    FOREIGN KEY(granted_sequence,granted_effect_index) REFERENCES claimgrind.ledger_effects(operation_sequence,effect_index),
    actor_id uuid NOT NULL REFERENCES claimgrind.actors (actor_id),
    -- Role tokens only; the role-to-capability matrix lives in one F# table and never in SQL.
    role text NOT NULL CHECK (role ~ '^[A-Z][A-Z_]{0,39}$'),
    -- NULL grants the role across the installation; otherwise only on this case.
    case_id uuid REFERENCES claimgrind.cases (case_id),
    CONSTRAINT grants_unique UNIQUE NULLS NOT DISTINCT (actor_id, role, case_id)
);

CREATE INDEX grants_case ON claimgrind.grants (case_id) WHERE case_id IS NOT NULL;

-- A grant row equals a grant that the accepted change of its own person it cites records as given.
-- The comparison is of values only: which roles exist and what they allow stay with the core.
CREATE FUNCTION claimgrind.grant_cites_own_person()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM claimgrind.ledger_effects e
          CROSS JOIN LATERAL jsonb_array_elements(
            CASE WHEN jsonb_typeof(e.retained->'grants')='array' THEN e.retained->'grants' ELSE '[]'::jsonb END) g
        WHERE e.operation_sequence=NEW.granted_sequence
          AND e.effect_index=NEW.granted_effect_index
          AND e.part_kind='PERSON'
          AND e.part_id=NEW.actor_id
          AND g->>'role'=NEW.role
          AND g->'active'='true'::jsonb
          AND (g#>>'{scope,caseId}') IS NOT DISTINCT FROM NEW.case_id::text
    ) THEN
        RAISE EXCEPTION 'a grant must cite an accepted change of its own person'
            USING ERRCODE='CC004',CONSTRAINT='grant_cites_own_person';
    END IF;
    RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER grant_cites_own_person AFTER INSERT OR UPDATE ON claimgrind.grants
    FOR EACH ROW EXECUTE FUNCTION claimgrind.grant_cites_own_person();

-- Resource-scoped access reads load an actor's installation grants (case_id IS NULL) and its
-- grants on the one case a request targets, never the actor's whole grant set.
CREATE INDEX grants_actor_case ON claimgrind.grants (actor_id, case_id);

CREATE TABLE claimgrind.browser_flow_order (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    position bigint NOT NULL CHECK (position >= 0),
    termination_floor timestamptz CHECK (termination_floor IS NULL OR isfinite(termination_floor))
);
INSERT INTO claimgrind.browser_flow_order(position) VALUES (0);

CREATE TABLE claimgrind.browser_flows (
    flow_id uuid PRIMARY KEY,
    position bigint NOT NULL UNIQUE CHECK (position > 0),
    expires_at timestamptz NOT NULL CHECK (isfinite(expires_at))
);
CREATE INDEX browser_flows_expiry ON claimgrind.browser_flows(expires_at);

-- Ending sessions also refuses the sign-ins that began before it and have not completed. A cut names a
-- person, a session at the identity provider, or both; it applies to a sign-in that has all it names.
CREATE TABLE claimgrind.browser_session_cuts (
    principal_key text COLLATE "C" CHECK (principal_key ~ '^[0-9a-f]{64}$'),
    provider_session text COLLATE "C" CHECK (provider_session ~ '^[0-9a-f]{64}$'),
    position bigint NOT NULL CHECK (position > 0),
    expires_at timestamptz NOT NULL CHECK (isfinite(expires_at)),
    CHECK (principal_key IS NOT NULL OR provider_session IS NOT NULL),
    CONSTRAINT browser_session_cuts_named UNIQUE NULLS NOT DISTINCT (principal_key,provider_session)
);
CREATE INDEX browser_session_cuts_expiry ON claimgrind.browser_session_cuts(expires_at);

CREATE TABLE claimgrind.session_termination_results (
    request_id uuid PRIMARY KEY,
    requested_at timestamptz NOT NULL CHECK (isfinite(requested_at)),
    requester text COLLATE "C" NOT NULL,
    intent text COLLATE "C" NOT NULL,
    selected text COLLATE "C" NOT NULL,
    removed bigint NOT NULL CHECK (removed >= 0),
    self boolean NOT NULL
);
CREATE INDEX session_termination_expiry ON claimgrind.session_termination_results(requested_at);

-- Rows are keyed by the SHA-256 digest of the cookie key; the key itself is never stored. The writer
-- seals each ticket to its row's digest, principal, credential and deadlines, and writes rows only
-- through the definers below.
CREATE TABLE claimgrind.sessions (
    key_digest text COLLATE "C" PRIMARY KEY CHECK (key_digest ~ '^[0-9a-f]{64}$'),
    principal_key text COLLATE "C" NOT NULL CHECK (principal_key ~ '^[0-9a-f]{64}$'),
    protected_ticket bytea NOT NULL CHECK (octet_length(protected_ticket) BETWEEN 1 AND 1048576),
    payload_version integer NOT NULL CHECK (payload_version = 2),
    recovery_generation uuid NOT NULL,
    credential_actor uuid,
    credential_generation bigint CHECK (credential_generation BETWEEN 1 AND 9007199254740991),
    CHECK ((credential_actor IS NULL)=(credential_generation IS NULL)),
    -- A keyed tag of the identity provider's name for its own session, if it stated one.
    provider_session text COLLATE "C" CHECK (provider_session ~ '^[0-9a-f]{64}$'),
    created_at timestamptz NOT NULL CHECK (isfinite(created_at)),
    absolute_expiry timestamptz NOT NULL CHECK (isfinite(absolute_expiry)),
    last_activity timestamptz NOT NULL CHECK (isfinite(last_activity)),
    idle_seconds double precision NOT NULL CHECK (idle_seconds > 0 AND idle_seconds < 'Infinity'::double precision),
    CHECK (absolute_expiry > created_at AND last_activity >= created_at)
);
CREATE INDEX sessions_expiry ON claimgrind.sessions (absolute_expiry);
CREATE INDEX sessions_principal ON claimgrind.sessions (principal_key,key_digest);
CREATE INDEX sessions_provider ON claimgrind.sessions (provider_session) WHERE provider_session IS NOT NULL;

-- An ended session's digest is kept until its sealed deadline, so its row can never be recreated.
CREATE TABLE claimgrind.ended_sessions (
    key_digest text COLLATE "C" PRIMARY KEY CHECK (key_digest ~ '^[0-9a-f]{64}$'),
    retained_until timestamptz NOT NULL CHECK (isfinite(retained_until))
);
CREATE INDEX ended_sessions_retention ON claimgrind.ended_sessions (retained_until);

CREATE FUNCTION claimgrind.create_session(
    p_digest text, p_principal text, p_ticket bytea, p_recovery uuid, p_actor uuid, p_generation bigint,
    p_provider_session text, p_created timestamptz, p_expiry timestamptz, p_idle double precision)
RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF p_created IS NULL OR p_created < clock_timestamp() - interval '5 minutes'
           OR p_created > clock_timestamp() + interval '5 seconds' THEN
        RAISE EXCEPTION 'a session starts at the database present' USING ERRCODE='CC005';
    END IF;
    IF EXISTS (SELECT FROM claimgrind.ended_sessions WHERE key_digest=p_digest) THEN
        RAISE EXCEPTION 'an ended session cannot be recreated' USING ERRCODE='CC004';
    END IF;
    INSERT INTO claimgrind.sessions(key_digest,protected_ticket,payload_version,created_at,absolute_expiry,
        last_activity,idle_seconds,principal_key,recovery_generation,credential_actor,credential_generation,
        provider_session)
    VALUES (p_digest,p_ticket,2,p_created,p_expiry,p_created,p_idle,p_principal,p_recovery,p_actor,p_generation,
        p_provider_session);
END $$;

-- Locks the row for the caller's transaction; definer rights do not widen what the caller may write.
CREATE FUNCTION claimgrind.claim_session(p_digest text)
RETURNS TABLE(protected_ticket bytea, payload_version integer, absolute_expiry timestamptz,
    last_activity timestamptz, idle_seconds double precision, principal_key text, recovery_generation uuid,
    credential_actor uuid, credential_generation bigint, provider_session text)
LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT s.protected_ticket,s.payload_version,s.absolute_expiry,s.last_activity,s.idle_seconds,
           s.principal_key,s.recovery_generation,s.credential_actor,s.credential_generation,s.provider_session
    FROM claimgrind.sessions s WHERE s.key_digest=p_digest FOR UPDATE
$$;

-- Activity only moves forward and never past the database present.
CREATE FUNCTION claimgrind.touch_session(p_digest text, p_at timestamptz)
RETURNS void LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    UPDATE claimgrind.sessions SET last_activity=least(p_at,clock_timestamp())
    WHERE key_digest=p_digest AND least(p_at,clock_timestamp()) > last_activity
$$;

CREATE FUNCTION claimgrind.renew_session(p_digest text, p_ticket bytea)
RETURNS void LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    UPDATE claimgrind.sessions SET protected_ticket=p_ticket WHERE key_digest=p_digest
$$;

CREATE FUNCTION claimgrind.end_sessions(p_digests text[])
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE ended bigint;
BEGIN
    INSERT INTO claimgrind.ended_sessions(key_digest,retained_until)
        SELECT key_digest,absolute_expiry FROM claimgrind.sessions WHERE key_digest=ANY(p_digests)
        ON CONFLICT (key_digest) DO NOTHING;
    DELETE FROM claimgrind.sessions WHERE key_digest=ANY(p_digests);
    GET DIAGNOSTICS ended = ROW_COUNT;
    RETURN ended;
END $$;

CREATE FUNCTION claimgrind.end_principal_sessions(p_principals text[])
RETURNS bigint LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT claimgrind.end_sessions(coalesce(array_agg(key_digest),'{}'))
    FROM claimgrind.sessions WHERE principal_key=ANY(p_principals)
$$;

-- Ends at most p_limit expired sessions, skipping rows other transactions hold, and drops spent tombstones.
CREATE FUNCTION claimgrind.end_expired_sessions(p_at timestamptz, p_limit integer)
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE at timestamptz := least(p_at,clock_timestamp()); expired text[];
BEGIN
    DELETE FROM claimgrind.ended_sessions WHERE retained_until <= at;
    SELECT coalesce(array_agg(key_digest),'{}') INTO expired FROM (
        SELECT key_digest FROM claimgrind.sessions
        WHERE absolute_expiry <= at OR last_activity + idle_seconds * interval '1 second' <= at
        ORDER BY absolute_expiry,key_digest LIMIT greatest(p_limit,0) FOR UPDATE SKIP LOCKED) c;
    RETURN claimgrind.end_sessions(expired);
END $$;

-- Deferred structural erasure safeguards check the final transaction, including every owned projection.
-- Ordinary note removal is covered by its accepted note effect; rebuilding projections is allowed.
CREATE FUNCTION claimgrind.projection_erasure_integrity()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
DECLARE family_id uuid; root claimgrind.cases%ROWTYPE; erased boolean;
BEGIN
    IF TG_TABLE_NAME='ledger_effects' THEN
        family_id:=NEW.erases_id;
    ELSIF TG_TABLE_NAME='case_links' THEN
        family_id:=NEW.source_case_id;
    ELSE
        family_id:=NEW.case_id;
    END IF;
    IF TG_TABLE_NAME='ledger_effects' THEN
        IF NOT EXISTS(SELECT 1 FROM claimgrind.ledger_link_coverage coverage
                       WHERE (coverage.operation_sequence,coverage.effect_index)=(NEW.operation_sequence,NEW.effect_index))
           OR EXISTS(SELECT 1 FROM claimgrind.ledger_link_dependencies d
                      WHERE family_id IN (d.source_case_id,d.target_case_id))
           OR EXISTS(SELECT 1 FROM claimgrind.case_links l WHERE l.target_case_id=family_id) THEN
            RAISE EXCEPTION 'accepted family erasure must clear relationship dependencies and projections atomically' USING ERRCODE='CC003';
        END IF;
    END IF;
    IF TG_TABLE_NAME='case_links' AND EXISTS(
        SELECT 1 FROM claimgrind.case_links l
          WHERE l.source_case_id=family_id AND l.target_case_id IS NOT NULL
            AND NOT EXISTS(SELECT 1 FROM claimgrind.ledger_effects e JOIN claimgrind.ledger_link_dependencies d
                            USING(operation_sequence,effect_index)
                           WHERE e.part_id=l.link_id AND e.part_kind='LINK' AND e.revision=1
                             AND (d.source_case_id,d.target_case_id)=(l.source_case_id,l.target_case_id))) THEN
        RAISE EXCEPTION 'a live relationship requires matching accepted private dependencies' USING ERRCODE='CC003';
    END IF;
    IF TG_TABLE_NAME='ledger_effects' AND EXISTS(SELECT 1 FROM claimgrind.ledger_compartments c WHERE c.owner_kind='FAMILY' AND c.owner_id=family_id AND c.payload IS NOT NULL) THEN
        RAISE EXCEPTION 'accepted family erasure must clear retained private values atomically' USING ERRCODE='CC003';
    END IF;
    IF TG_TABLE_NAME IN ('ledger_effects','case_attachments')
       AND EXISTS(SELECT 1 FROM claimgrind.ledger_effects e WHERE e.erases_kind='FAMILY' AND e.erases_id=family_id)
       AND (EXISTS(SELECT 1 FROM claimgrind.attachment_blobs b WHERE b.case_id=family_id AND b.payload IS NOT NULL)
            OR EXISTS(SELECT 1 FROM claimgrind.attachment_references r WHERE r.case_id=family_id AND r.blob_id IS NOT NULL)
            OR EXISTS(SELECT 1 FROM claimgrind.case_attachments a WHERE a.case_id=family_id)) THEN
        RAISE EXCEPTION 'accepted family erasure must clear all attachment contents atomically' USING ERRCODE='CC003';
    END IF;
    SELECT * INTO root FROM claimgrind.cases WHERE case_id=family_id;
    IF NOT FOUND THEN RETURN NULL; END IF;
    SELECT EXISTS(SELECT 1 FROM claimgrind.ledger_effects e WHERE e.erases_kind='FAMILY' AND e.erases_id=family_id) INTO erased;
    IF erased THEN
        IF root.snapshot IS NOT NULL OR NOT EXISTS(SELECT 1 FROM claimgrind.ledger_effects e
            WHERE e.part_kind='CASE' AND e.part_id=family_id AND e.revision=root.revision AND e.erases_kind='FAMILY' AND e.erases_id=family_id)
            OR EXISTS(SELECT 1 FROM claimgrind.case_payments WHERE case_id=family_id AND payment_date IS NOT NULL)
            OR EXISTS(SELECT 1 FROM claimgrind.case_payment_totals WHERE case_id=family_id)
            OR EXISTS(SELECT 1 FROM claimgrind.case_work WHERE case_id=family_id AND (snapshot IS NOT NULL OR responsible_actor IS NOT NULL OR handling_summary IS NOT NULL OR search_text IS NOT NULL))
            OR EXISTS(SELECT 1 FROM claimgrind.reminders WHERE case_id=family_id AND (snapshot IS NOT NULL OR state IS NOT NULL OR action IS NOT NULL OR due IS NOT NULL OR kind IS NOT NULL OR done_on IS NOT NULL OR search_text IS NOT NULL))
            OR EXISTS(SELECT 1 FROM claimgrind.notes WHERE case_id=family_id AND text IS NOT NULL)
            OR EXISTS(SELECT 1 FROM claimgrind.case_parties WHERE case_id=family_id AND role IS NOT NULL)
            OR EXISTS(SELECT 1 FROM claimgrind.case_links WHERE source_case_id=family_id AND (target_case_id IS NOT NULL OR note IS NOT NULL))
            OR EXISTS(SELECT 1 FROM claimgrind.ledger_compartments WHERE owner_kind='FAMILY' AND ledger_compartments.owner_id=family_id AND payload IS NOT NULL) THEN
            RAISE EXCEPTION 'accepted family erasure must clear every owned private value' USING ERRCODE='CC003';
        END IF;
    ELSE
        IF root.snapshot IS NULL
            OR EXISTS(SELECT 1 FROM claimgrind.case_payments WHERE case_id=family_id AND payment_date IS NULL)
            OR EXISTS(SELECT 1 FROM claimgrind.reminders WHERE case_id=family_id AND snapshot IS NULL)
            OR EXISTS(SELECT 1 FROM claimgrind.case_parties WHERE case_id=family_id AND role IS NULL)
            OR EXISTS(SELECT 1 FROM claimgrind.case_work WHERE case_id=family_id AND revision>0 AND snapshot IS NULL)
            OR EXISTS(SELECT 1 FROM claimgrind.case_links l WHERE l.source_case_id=family_id AND NOT l.removed AND l.target_case_id IS NULL
                AND NOT EXISTS(SELECT 1 FROM claimgrind.ledger_effects e JOIN claimgrind.ledger_compartments c
                               ON (c.operation_sequence,c.ordinal)=(e.operation_sequence,e.compartment)
                               WHERE e.part_kind='LINK' AND e.part_id=l.link_id AND e.revision=1 AND c.relationship_cleared))
            OR EXISTS(SELECT 1 FROM claimgrind.notes n WHERE n.case_id=family_id AND n.text IS NULL AND NOT EXISTS(
                SELECT 1 FROM claimgrind.ledger_effects e WHERE e.part_kind='NOTE' AND e.part_id=n.note_id
                  AND e.aggregate_kind='FAMILY' AND e.aggregate_id=family_id AND e.retained->>'removed'='true'
                  AND NOT EXISTS(SELECT 1 FROM claimgrind.ledger_effects later WHERE later.part_kind=e.part_kind AND later.part_id=e.part_id AND later.revision>e.revision))) THEN
            RAISE EXCEPTION 'cleared projection requires accepted matching erasure or note-removal evidence' USING ERRCODE='CC003';
        END IF;
    END IF;
    RETURN NULL;
END;
$$;
CREATE CONSTRAINT TRIGGER cases_erasure_integrity AFTER INSERT OR UPDATE ON claimgrind.cases DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.projection_erasure_integrity();
CREATE CONSTRAINT TRIGGER payment_totals_erasure_integrity AFTER INSERT OR UPDATE ON claimgrind.case_payment_totals DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.projection_erasure_integrity();
CREATE CONSTRAINT TRIGGER payments_erasure_integrity AFTER INSERT OR UPDATE ON claimgrind.case_payments DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.projection_erasure_integrity();
CREATE CONSTRAINT TRIGGER work_erasure_integrity AFTER INSERT OR UPDATE ON claimgrind.case_work DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.projection_erasure_integrity();
CREATE CONSTRAINT TRIGGER reminders_erasure_integrity AFTER INSERT OR UPDATE ON claimgrind.reminders DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.projection_erasure_integrity();
CREATE CONSTRAINT TRIGGER parties_erasure_integrity AFTER INSERT OR UPDATE ON claimgrind.case_parties DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.projection_erasure_integrity();
CREATE CONSTRAINT TRIGGER notes_erasure_integrity AFTER INSERT OR UPDATE ON claimgrind.notes DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.projection_erasure_integrity();
CREATE CONSTRAINT TRIGGER case_links_erasure_integrity AFTER INSERT OR UPDATE ON claimgrind.case_links DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.projection_erasure_integrity();
CREATE CONSTRAINT TRIGGER case_attachments_erasure_integrity AFTER INSERT OR UPDATE ON claimgrind.case_attachments DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.projection_erasure_integrity();

CREATE CONSTRAINT TRIGGER accepted_family_erasure_integrity AFTER INSERT ON claimgrind.ledger_effects DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.erases_kind='FAMILY') EXECUTE FUNCTION claimgrind.projection_erasure_integrity();

CREATE FUNCTION claimgrind.profile_erasure_integrity()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF EXISTS(SELECT 1 FROM claimgrind.ledger_compartments c WHERE c.owner_kind=NEW.erases_kind AND c.owner_id=NEW.erases_id
        AND c.payload IS NOT NULL AND (c.operation_sequence,COALESCE((SELECT max(e.effect_index) FROM claimgrind.ledger_effects e WHERE e.operation_sequence=c.operation_sequence AND e.compartment=c.ordinal),-1))<(NEW.operation_sequence,NEW.effect_index))
        OR EXISTS(SELECT 1 FROM claimgrind.actors a WHERE a.actor_id=NEW.erases_id AND a.revision=NEW.revision
           AND (a.display_name IS NOT NULL OR a.contact IS NOT NULL OR a.digest_email IS NOT NULL OR a.display_name_search IS NOT NULL OR a.contact_search IS NOT NULL)) THEN
        RAISE EXCEPTION 'accepted profile erasure must clear covered private values atomically' USING ERRCODE='CC003';
    END IF;
    RETURN NULL;
END;
$$;
CREATE CONSTRAINT TRIGGER accepted_profile_erasure_integrity AFTER INSERT ON claimgrind.ledger_effects DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.erases_kind='PROFILE') EXECUTE FUNCTION claimgrind.profile_erasure_integrity();

-- Derived person rows must retain the private-presence shape proved by the latest immutable part.
-- Profile presence is the compartment association, never a policy flag copied into retained JSON.
CREATE FUNCTION claimgrind.actor_profile_integrity()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
DECLARE identity uuid; actor claimgrind.actors%ROWTYPE; latest claimgrind.ledger_effects%ROWTYPE;
        last_private claimgrind.ledger_effects%ROWTYPE;
BEGIN
    IF TG_TABLE_NAME='actors' THEN identity:=NEW.actor_id; ELSE identity:=NEW.part_id; END IF;
    SELECT * INTO actor FROM claimgrind.actors WHERE actor_id=identity;
    -- Projections can be deleted and reconstructed by maintenance.
    IF NOT FOUND THEN RETURN NULL; END IF;
    SELECT * INTO latest FROM claimgrind.ledger_effects WHERE part_kind='PERSON' AND part_id=identity ORDER BY revision DESC LIMIT 1;
    IF NOT FOUND OR latest.aggregate_kind<>'PERSON' OR latest.aggregate_id<>identity OR latest.revision<>actor.revision THEN
        RAISE EXCEPTION 'actor revision must match its latest accepted person part' USING ERRCODE='CC003';
    END IF;
    IF actor.display_name IS NOT NULL THEN
        IF latest.compartment IS NULL OR NOT EXISTS(SELECT 1 FROM claimgrind.ledger_compartments c
            WHERE c.operation_sequence=latest.operation_sequence AND c.ordinal=latest.compartment
              AND c.owner_kind='PROFILE' AND c.owner_id=identity AND c.payload IS NOT NULL) THEN
            RAISE EXCEPTION 'actor private values require their current owner compartment' USING ERRCODE='CC003';
        END IF;
    ELSE
        IF latest.compartment IS NOT NULL THEN
            RAISE EXCEPTION 'actor private values cannot be cleared while its current part retains a profile' USING ERRCODE='CC003';
        END IF;
        SELECT * INTO last_private FROM claimgrind.ledger_effects WHERE part_kind='PERSON' AND part_id=identity AND compartment IS NOT NULL
            ORDER BY operation_sequence DESC,effect_index DESC LIMIT 1;
        IF FOUND AND NOT EXISTS(SELECT 1 FROM claimgrind.ledger_effects erased
            WHERE erased.erases_kind='PROFILE' AND erased.erases_id=identity
              AND (erased.operation_sequence,erased.effect_index)>(last_private.operation_sequence,last_private.effect_index)
              AND (erased.operation_sequence,erased.effect_index)<=(latest.operation_sequence,latest.effect_index)) THEN
            RAISE EXCEPTION 'actor private clearing requires an accepted erasure covering its latest private part' USING ERRCODE='CC003';
        END IF;
    END IF;
    RETURN NULL;
END;
$$;
CREATE CONSTRAINT TRIGGER actor_profile_integrity AFTER INSERT OR UPDATE ON claimgrind.actors DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION claimgrind.actor_profile_integrity();
CREATE CONSTRAINT TRIGGER accepted_person_profile_integrity AFTER INSERT ON claimgrind.ledger_effects DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.part_kind='PERSON') EXECUTE FUNCTION claimgrind.actor_profile_integrity();

-- The administration login writes people projections only for the people an operator operation it
-- appended in the same transaction names, or while it holds a register pause, whose resume checks
-- every person against accepted history. Any other direct change of a person's authority would hold
-- no ledger record. An administration transaction appends at most a few operations, so its own
-- entries lie among the newest 64; the bound keeps a wrapped transaction ID from matching an old row.
-- An entry appended inside a subtransaction carries that subtransaction's ID and admits nothing, which
-- fails safe; no operator path appends inside a savepoint.
CREATE FUNCTION claimgrind.administration_people_write()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
DECLARE subject uuid;
BEGIN
    IF session_user<>'claimgrind_admin' THEN RETURN NULL; END IF;
    IF TG_OP='DELETE' THEN subject:=OLD.actor_id; ELSE subject:=NEW.actor_id; END IF;
    IF EXISTS(SELECT 1 FROM claimgrind.register_maintenance WHERE pause_id IS NOT NULL) THEN RETURN NULL; END IF;
    IF TG_OP='UPDATE' AND OLD.actor_id<>NEW.actor_id THEN
        RAISE EXCEPTION 'a person projection cannot change its person' USING ERRCODE='CC003';
    END IF;
    IF NOT EXISTS(SELECT 1 FROM claimgrind.ledger l JOIN claimgrind.ledger_effects e ON e.operation_sequence=l.sequence
        WHERE l.sequence>(SELECT h.sequence FROM claimgrind.ledger_head h)-64
          AND l.xmin=pg_current_xact_id()::xid AND l.actor_id IS NULL AND l.session_role='claimgrind_admin'
          AND e.aggregate_kind='PERSON' AND e.aggregate_id=subject) THEN
        RAISE EXCEPTION 'administration changes a person only with an operator operation for that person or under a pause' USING ERRCODE='CC003';
    END IF;
    RETURN NULL;
END;
$$;
CREATE TRIGGER actors_administration_write AFTER INSERT OR UPDATE OR DELETE ON claimgrind.actors FOR EACH ROW EXECUTE FUNCTION claimgrind.administration_people_write();
CREATE TRIGGER grants_administration_write AFTER INSERT OR UPDATE OR DELETE ON claimgrind.grants FOR EACH ROW EXECUTE FUNCTION claimgrind.administration_people_write();

-- ---------------------------------------------------------------------------------------------
-- Runtime privileges: the service can append only a complete operation through append_operation.
-- It cannot directly append or alter accepted structure; owner erasure clears private contents. It can
-- maintain projections; it cannot run DDL.
-- ---------------------------------------------------------------------------------------------
REVOKE ALL ON ALL TABLES IN SCHEMA claimgrind FROM PUBLIC;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA claimgrind FROM PUBLIC;

GRANT USAGE ON SCHEMA claimgrind TO claimgrind_runtime;
GRANT SELECT ON claimgrind.encryption_generations, claimgrind.recovery_generation, claimgrind.baseline_identity, claimgrind.installation, claimgrind.ledger_head, claimgrind.register_maintenance
    TO claimgrind_runtime;
GRANT SELECT ON claimgrind.ledger,claimgrind.ledger_effects,claimgrind.ledger_compartments,claimgrind.ledger_link_dependencies,claimgrind.ledger_link_coverage,claimgrind.attachment_blobs,claimgrind.attachment_references,claimgrind.case_attachments TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.append_operation(uuid,bigint,bytea,bytea,smallint,uuid,uuid,timestamptz,date,text,text,jsonb,jsonb,jsonb,bytea,bytea,bytea) TO claimgrind_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON claimgrind.case_payment_totals TO claimgrind_runtime;
GRANT SELECT, INSERT, UPDATE ON claimgrind.case_payments, claimgrind.cases, claimgrind.case_work, claimgrind.reminders, claimgrind.notes, claimgrind.case_parties, claimgrind.case_links, claimgrind.actors TO claimgrind_runtime;
GRANT SELECT, INSERT, DELETE ON claimgrind.grants TO claimgrind_runtime;
GRANT SELECT,INSERT,UPDATE,DELETE ON claimgrind.access_request TO claimgrind_runtime;
GRANT SELECT,INSERT,UPDATE ON claimgrind.digest_runs TO claimgrind_runtime;
GRANT SELECT ON claimgrind.digest_retention TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.digest_observed_at() TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.prune_digest_attempts(date,integer) TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.reserve_encryptions(uuid,bigint) TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.lock_ledger_head() TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.register_mode() TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.advance_expiry_frontier(bigint) TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.erasure_relationships(uuid) TO claimgrind_runtime;

GRANT EXECUTE ON FUNCTION claimgrind.is_interchange_text(text) TO claimgrind_runtime;


GRANT SELECT ON claimgrind.access_request_generation, claimgrind.disclosure_retention TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.lock_disclosure_head() TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.append_disclosure(uuid,timestamptz,uuid,text,uuid,uuid,text,text,boolean,boolean,text,text,integer,integer,uuid[],uuid[],bigint,bytea,bytea,bytea,bytea) TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.read_disclosure_trail(uuid,uuid,text,timestamptz,timestamptz,timestamptz,bigint,bigint,integer) TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.disclosure_trail_upper_bound() TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.prune_disclosure_trail(timestamptz,integer) TO claimgrind_runtime;

GRANT SELECT ON claimgrind.credential_publications TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.settle_credential_publications(timestamptz,double precision) TO claimgrind_runtime;
GRANT SELECT, UPDATE(position,termination_floor) ON claimgrind.browser_flow_order TO claimgrind_runtime;
GRANT SELECT, INSERT, DELETE ON claimgrind.browser_flows TO claimgrind_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON claimgrind.browser_session_cuts TO claimgrind_runtime;
GRANT SELECT, INSERT, DELETE ON claimgrind.session_termination_results TO claimgrind_runtime;
-- Runtime writers reach session rows only through the session definers.
GRANT SELECT ON claimgrind.sessions TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION claimgrind.create_session(text,text,bytea,uuid,uuid,bigint,text,timestamptz,timestamptz,double precision),
    claimgrind.claim_session(text), claimgrind.touch_session(text,timestamptz), claimgrind.renew_session(text,bytea),
    claimgrind.end_sessions(text[]), claimgrind.end_principal_sessions(text[]),
    claimgrind.end_expired_sessions(timestamptz,integer) TO claimgrind_runtime;

-- ---------------------------------------------------------------------------------------------
-- Administration privileges. The admin login owns nothing: it cannot run DDL, disable or alter
-- triggers, truncate, read the seal key or change the pinned ledger key. It appends only operator
-- authority, through the sealed operator append, and rewrites rebuildable projections and the
-- operational rows its commands own. Privileges are listed one by one; never ALL, which would
-- include TRIGGER and TRUNCATE.
-- ---------------------------------------------------------------------------------------------
GRANT USAGE ON SCHEMA claimgrind TO claimgrind_admin;
GRANT SELECT ON claimgrind.baseline_identity, claimgrind.installation, claimgrind.encryption_generations,
    claimgrind.recovery_generation, claimgrind.restore_targets, claimgrind.restore_preparations,
    claimgrind.register_maintenance, claimgrind.ledger, claimgrind.ledger_effects, claimgrind.ledger_compartments,
    claimgrind.ledger_link_dependencies, claimgrind.ledger_link_coverage, claimgrind.ledger_head,
    claimgrind.attachment_blobs, claimgrind.attachment_references, claimgrind.disclosure_retention,
    claimgrind.disclosure_trail, claimgrind.disclosure_head, claimgrind.credential_publications, claimgrind.digest_retention,
    claimgrind.digest_runs, claimgrind.access_request_generation, claimgrind.session_termination_results
    TO claimgrind_admin;
GRANT INSERT ON claimgrind.installation, claimgrind.ledger_seal, claimgrind.disclosure_retention,
    claimgrind.restore_targets, claimgrind.restore_preparations TO claimgrind_admin;
GRANT UPDATE(wrapped_data_key) ON claimgrind.installation TO claimgrind_admin;
GRANT INSERT, UPDATE(active) ON claimgrind.encryption_generations TO claimgrind_admin;
GRANT UPDATE(generation,primary_id,reopen_pending,credential_floor) ON claimgrind.recovery_generation TO claimgrind_admin;
GRANT UPDATE(generation,pause_id,publication_generation) ON claimgrind.register_maintenance TO claimgrind_admin;
GRANT EXECUTE ON FUNCTION claimgrind.settle_credential_publications(timestamptz,double precision) TO claimgrind_admin;
GRANT SELECT, INSERT, UPDATE, DELETE ON claimgrind.actors, claimgrind.cases, claimgrind.case_parties,
    claimgrind.case_payments, claimgrind.case_payment_totals, claimgrind.case_work, claimgrind.reminders,
    claimgrind.notes, claimgrind.case_links TO claimgrind_admin;
GRANT SELECT, INSERT, DELETE ON claimgrind.grants, claimgrind.case_attachments TO claimgrind_admin;
GRANT SELECT, DELETE ON claimgrind.access_request, claimgrind.sessions, claimgrind.browser_flows,
    claimgrind.browser_session_cuts TO claimgrind_admin;
GRANT SELECT, UPDATE(position) ON claimgrind.browser_flow_order TO claimgrind_admin;
GRANT EXECUTE ON FUNCTION claimgrind.lock_ledger_head(), claimgrind.reserve_encryptions(uuid,bigint),
    claimgrind.advance_expiry_frontier(bigint), claimgrind.is_interchange_text(text),
    claimgrind.append_operator_operation(uuid,bigint,bytea,bytea,smallint,uuid,timestamptz,text,text,jsonb,jsonb,jsonb,bytea,bytea),
    claimgrind.repair_attachment_payload(uuid,uuid,bigint,integer,bigint,bytea,bytea)
    TO claimgrind_admin;

-- ---------------------------------------------------------------------------------------------
-- Auditor privileges. Continuous verification reads accepted history and its projections and can
-- only record a divergence, which pauses the register. It cannot write, lock the ledger head or
-- read the seal key, sessions or browser flows.
-- ---------------------------------------------------------------------------------------------
GRANT USAGE ON SCHEMA claimgrind TO claimgrind_auditor;
GRANT SELECT ON claimgrind.baseline_identity, claimgrind.installation, claimgrind.encryption_generations,
    claimgrind.recovery_generation, claimgrind.register_maintenance, claimgrind.divergences,
    claimgrind.ledger, claimgrind.ledger_effects, claimgrind.ledger_compartments,
    claimgrind.ledger_link_dependencies, claimgrind.ledger_link_coverage, claimgrind.ledger_head,
    claimgrind.attachment_blobs, claimgrind.attachment_references, claimgrind.case_attachments,
    claimgrind.disclosure_retention, claimgrind.disclosure_trail, claimgrind.disclosure_head,
    claimgrind.actors, claimgrind.grants, claimgrind.cases, claimgrind.case_parties, claimgrind.case_payments,
    claimgrind.case_payment_totals, claimgrind.case_work, claimgrind.reminders, claimgrind.notes,
    claimgrind.case_links, claimgrind.access_request
    TO claimgrind_auditor;
GRANT EXECUTE ON FUNCTION claimgrind.record_divergence(text,text,bigint) TO claimgrind_auditor;
GRANT SELECT ON claimgrind.full_audits TO claimgrind_auditor;
GRANT EXECUTE ON FUNCTION claimgrind.record_full_audit(smallint,bytea,timestamptz,bigint,bytea,text,bytea) TO claimgrind_auditor;
GRANT SELECT ON claimgrind.divergences TO claimgrind_admin;
