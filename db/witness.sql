-- Run in a dedicated database as its owner after provisioning claimgrind_witness_runtime.
-- This database and its backups are independent of the ClaimGrind register.
BEGIN;
CREATE SCHEMA claimgrind_witness;
COMMENT ON SCHEMA claimgrind_witness IS 'claimgrind-format-11-bounded-corrections';
REVOKE ALL ON SCHEMA claimgrind_witness FROM PUBLIC;
-- Functions created by the witness owner grant PUBLIC nothing.
ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

CREATE TABLE claimgrind_witness.installations (
    installation uuid PRIMARY KEY,
    generation uuid NOT NULL UNIQUE,
    primary_id uuid NOT NULL UNIQUE,
    system_id bigint NOT NULL,
    timeline text NOT NULL CHECK (timeline ~ '^[0-9A-F]{8}$'),
    disclosure_lsn pg_lsn,
    admitted_sequence bigint NOT NULL CHECK (admitted_sequence>0),
    admitted_hash bytea NOT NULL CHECK (octet_length(admitted_hash)=32),
    expiry_floor_ticks bigint CHECK (expiry_floor_ticks BETWEEN 0 AND 3155378975999999999),
    credential_floor timestamptz CHECK (credential_floor IS NULL OR isfinite(credential_floor)),
    transition uuid UNIQUE,
    latest_occurrence date,
    latest_dispatch date,
    suppress_through date,
    -- The disclosure trail the witness records positions for. A restore that records a disclosure
    -- gap starts a new trail generation; positions of earlier generations stay as evidence.
    trail_generation integer NOT NULL DEFAULT 1 CHECK (trail_generation>0),
    -- The Core retention the installation was enrolled with; the witness keeps positions as long.
    trail_months smallint NOT NULL CHECK (trail_months BETWEEN 1 AND 1200),
    -- The register's ledger public key (DER SubjectPublicKeyInfo) when it enrolled. verify reports a
    -- register that pins another key as not the one the witness anchored.
    ledger_public_key bytea NOT NULL CHECK (octet_length(ledger_public_key)=91),
    -- Derived from the ledger signing key. Every acknowledgement carries an HMAC under it, so a
    -- witness login alone cannot acknowledge.
    acknowledgement_key bytea NOT NULL CHECK (octet_length(acknowledgement_key)=32),
    -- The newest ledger head the primary acknowledged. It only moves forward; until the first
    -- acknowledgement after enrollment or activation the admitted position is the anchor.
    ledger_sequence bigint CHECK (ledger_sequence BETWEEN 1 AND 9007199254740991),
    ledger_hash bytea CHECK (octet_length(ledger_hash)=32),
    CHECK ((ledger_sequence IS NULL)=(ledger_hash IS NULL)),
    CHECK (suppress_through IS NULL OR isfinite(suppress_through)),
    CHECK ((latest_occurrence IS NULL)=(latest_dispatch IS NULL)),
    CHECK (latest_occurrence IS NULL OR (isfinite(latest_occurrence) AND isfinite(latest_dispatch) AND latest_occurrence<=latest_dispatch))
);

-- Every disclosure-trail position the primary acknowledged, with the chain hash it committed to.
-- Positions are immutable: verify requires the primary trail to hold each retained one.
CREATE TABLE claimgrind_witness.disclosures (
    installation uuid NOT NULL REFERENCES claimgrind_witness.installations(installation),
    trail_generation integer NOT NULL,
    id bigint NOT NULL CHECK (id BETWEEN 1 AND 9007199254740991),
    entry_hash bytea NOT NULL CHECK (octet_length(entry_hash)=32),
    acknowledged_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (installation,trail_generation,id)
);
CREATE INDEX disclosures_age ON claimgrind_witness.disclosures(installation,acknowledged_at);

-- Fencing reserves a transition permanently and records the old branch. The
-- coverage decision is open until its digest is durably sealed.
CREATE TABLE claimgrind_witness.transitions (
    transition uuid PRIMARY KEY CHECK (transition <> '00000000-0000-0000-0000-000000000000'),
    installation uuid NOT NULL REFERENCES claimgrind_witness.installations,
    prior_generation uuid UNIQUE,
    prior_primary_id uuid,
    system_id bigint,
    timeline text CHECK (timeline ~ '^[0-9A-F]{8}$'),
    required_lsn pg_lsn,
    required_sequence bigint CHECK (required_sequence>0),
    required_hash bytea CHECK (octet_length(required_hash)=32),
    required_expiry_ticks bigint CHECK (required_expiry_ticks BETWEEN 0 AND 3155378975999999999),
    gap_reason text CHECK (gap_reason IN ('WAL_UNAVAILABLE', 'DISCONTINUOUS_HISTORY')),
    gap_recorded_at timestamptz,
    sealed_digest bytea CHECK (octet_length(sealed_digest)=32),
    sealed_at timestamptz,
    sealed_target uuid UNIQUE,
    sealed_approval bytea CHECK (octet_length(sealed_approval)=32),
    checkpoint_digest bytea CHECK (octet_length(checkpoint_digest)=32),
    supersedes uuid,
    fence_origin uuid,
    superseded_at timestamptz,
    UNIQUE (installation,transition),
    UNIQUE (installation,supersedes),
    FOREIGN KEY (installation,supersedes) REFERENCES claimgrind_witness.transitions(installation,transition),
    FOREIGN KEY (installation,fence_origin) REFERENCES claimgrind_witness.transitions(installation,transition),
    CHECK ((supersedes IS NULL)=(fence_origin IS NULL)),
    CHECK ((supersedes IS NULL)=(superseded_at IS NULL)),
    CHECK (supersedes IS DISTINCT FROM transition AND fence_origin IS DISTINCT FROM transition),
    CHECK (num_nonnulls(prior_generation,prior_primary_id,system_id,timeline,required_sequence,required_hash)
        = CASE WHEN fence_origin IS NULL THEN 6 ELSE 0 END),
    CHECK (required_lsn IS NULL OR fence_origin IS NULL),
    CHECK (required_expiry_ticks IS NULL OR fence_origin IS NULL),
    CHECK ((gap_reason IS NULL)=(gap_recorded_at IS NULL)),
    CHECK (gap_reason IS NULL OR required_lsn IS NOT NULL),
    CHECK (gap_reason IS NULL OR fence_origin IS NULL),
    CHECK ((sealed_digest IS NULL)=(sealed_at IS NULL)),
    CHECK ((sealed_digest IS NULL)=(sealed_target IS NULL)),
    CHECK ((sealed_digest IS NULL)=(sealed_approval IS NULL)),
    CHECK ((checkpoint_digest IS NOT NULL)=(fence_origin IS NULL AND sealed_digest IS NOT NULL))
);

ALTER TABLE claimgrind_witness.installations
    ADD FOREIGN KEY (installation,transition)
    REFERENCES claimgrind_witness.transitions(installation,transition);

-- Each successor has its own preparation seal and refers to the original
-- coverage decision and checkpoint, including any gap recorded before sealing.
CREATE VIEW claimgrind_witness.fence_decisions AS
    SELECT t.installation,t.transition,origin AS decision
    FROM claimgrind_witness.transitions t
    JOIN claimgrind_witness.transitions origin
        ON origin.installation=t.installation AND origin.transition=coalesce(t.fence_origin,t.transition);

CREATE FUNCTION claimgrind_witness.is_active(uuid,uuid,bigint,text,uuid,timestamptz)
RETURNS boolean LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT EXISTS (
        SELECT FROM claimgrind_witness.installations
        WHERE installation=$1 AND generation=$2 AND system_id=$3 AND timeline=$4 AND primary_id=$5
            AND credential_floor IS NOT DISTINCT FROM $6 AND transition IS NULL
    )
$$;

-- The witness's own date bounds a date the primary reports: within a day of the witness's UTC
-- date, which covers every business time zone.
CREATE FUNCTION claimgrind_witness.near_today(date)
RETURNS boolean LANGUAGE sql STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT isfinite($1) AND $1 BETWEEN (clock_timestamp() AT TIME ZONE 'UTC')::date-1
                                  AND (clock_timestamp() AT TIME ZONE 'UTC')::date+1
$$;

-- Records one acknowledged trail position. The same position with another hash is refused. Each
-- call also drops a few positions older than the enrolled retention, by the witness's own clock.
CREATE FUNCTION claimgrind_witness.witness_position(p_installation uuid,p_generation integer,p_months smallint,p_id bigint,p_hash bytea)
RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog, pg_temp AS $$
DECLARE stored bytea; cutoff timestamptz;
BEGIN
    IF p_id IS NULL OR p_id NOT BETWEEN 1 AND 9007199254740991 OR octet_length(p_hash) IS DISTINCT FROM 32 THEN
        RETURN false;
    END IF;
    INSERT INTO claimgrind_witness.disclosures(installation,trail_generation,id,entry_hash)
    VALUES (p_installation,p_generation,p_id,p_hash) ON CONFLICT DO NOTHING;
    SELECT entry_hash INTO stored FROM claimgrind_witness.disclosures
    WHERE installation=p_installation AND trail_generation=p_generation AND id=p_id;
    IF stored IS DISTINCT FROM p_hash THEN
        RETURN false;
    END IF;
    -- Read once, the cutoff bounds the age index, so the scan ends at the first retained position;
    -- a volatile expression in the condition would read every retained position instead.
    cutoff:=date_subtract(clock_timestamp(),make_interval(months => p_months),'UTC');
    DELETE FROM claimgrind_witness.disclosures d USING (
        SELECT trail_generation,id FROM claimgrind_witness.disclosures
        WHERE installation=p_installation AND acknowledged_at<cutoff
        ORDER BY acknowledged_at LIMIT 4
    ) expired
    WHERE d.installation=p_installation AND d.trail_generation=expired.trail_generation AND d.id=expired.id;
    RETURN true;
END;
$$;

-- Advances the ledger anchor to the head the primary committed. A lower sequence, or another
-- hash at the anchored sequence, is refused; a higher one is checked against the register's own
-- entry at the anchored sequence whenever the register is verified. Every acknowledgement carries
-- the head, so a write that only a disclosure acknowledged is anchored too.
CREATE FUNCTION claimgrind_witness.hmac_sha256(p_key bytea,p_message bytea)
RETURNS bytea LANGUAGE plpgsql IMMUTABLE STRICT SET search_path=pg_catalog, pg_temp AS $$
DECLARE block bytea:=p_key||decode(repeat('00',64-octet_length(p_key)),'hex'); inner_pad bytea:=block; outer_pad bytea:=block; n integer;
BEGIN
    IF octet_length(p_key)>64 THEN RAISE EXCEPTION 'acknowledgement key exceeds one block'; END IF;
    FOR n IN 0..63 LOOP
        inner_pad:=set_byte(inner_pad,n,get_byte(block,n) # 54);
        outer_pad:=set_byte(outer_pad,n,get_byte(block,n) # 92);
    END LOOP;
    RETURN sha256(outer_pad||sha256(inner_pad||p_message));
END $$;

-- A length-prefixed field of an acknowledgement message.
CREATE FUNCTION claimgrind_witness.field(bytea)
RETURNS bytea LANGUAGE sql IMMUTABLE STRICT SET search_path=pg_catalog, pg_temp AS $$
    SELECT int4send(octet_length($1))||$1
$$;

-- Whether p_mac is the HMAC, under the installation's acknowledgement key, of the acknowledgement:
-- its kind, the primary it names, the flushed position and the kind's own fields.
CREATE FUNCTION claimgrind_witness.acknowledged(
    p_kind text,p_installation uuid,p_generation uuid,p_system bigint,p_timeline text,p_primary uuid,
    p_flushed pg_lsn,p_fields bytea,p_mac bytea)
RETURNS boolean LANGUAGE sql STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT coalesce((
        SELECT p_mac=claimgrind_witness.hmac_sha256(i.acknowledgement_key,
            convert_to('claimgrind witness '||p_kind||' v1','UTF8')||uuid_send(p_installation)
            ||uuid_send(p_generation)||int8send(p_system)||claimgrind_witness.field(convert_to(p_timeline,'UTF8'))
            ||uuid_send(p_primary)||claimgrind_witness.field(convert_to(p_flushed::text,'UTF8'))||p_fields)
        FROM claimgrind_witness.installations i WHERE i.installation=p_installation),false)
$$;

CREATE FUNCTION claimgrind_witness.advance_ledger(p_installation uuid,p_sequence bigint,p_hash bytea)
RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog, pg_temp AS $$
DECLARE anchored_sequence bigint; anchored_hash bytea;
BEGIN
    SELECT coalesce(ledger_sequence,admitted_sequence),coalesce(ledger_hash,admitted_hash)
    INTO anchored_sequence,anchored_hash
    FROM claimgrind_witness.installations WHERE installation=p_installation;
    IF NOT FOUND OR p_sequence IS NULL OR p_sequence NOT BETWEEN 1 AND 9007199254740991
       OR octet_length(p_hash) IS DISTINCT FROM 32
       OR p_sequence<anchored_sequence
       OR (p_sequence=anchored_sequence AND p_hash<>anchored_hash) THEN
        RETURN false;
    END IF;
    UPDATE claimgrind_witness.installations SET ledger_sequence=p_sequence,ledger_hash=p_hash
    WHERE installation=p_installation;
    RETURN true;
END;
$$;

-- Records a trail position the primary committed at or before the flushed position, and the
-- ledger head it had committed then.
CREATE FUNCTION claimgrind_witness.acknowledge_disclosure(uuid,uuid,bigint,text,uuid,pg_lsn,bigint,bytea,bigint,bytea,bytea)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
DECLARE v_generation integer; v_months smallint;
BEGIN
    IF NOT claimgrind_witness.acknowledged('acknowledge_disclosure',$1,$2,$3,$4,$5,$6,
        int8send($7)||claimgrind_witness.field($8)||int8send($9)||claimgrind_witness.field($10),$11) THEN
        RETURN false;
    END IF;
    SELECT trail_generation,trail_months INTO v_generation,v_months FROM claimgrind_witness.installations
    WHERE installation=$1 AND generation=$2 AND system_id=$3 AND timeline=$4 AND primary_id=$5
        AND transition IS NULL AND $6 > '0/0'::pg_lsn AND (disclosure_lsn IS NULL OR $6>=disclosure_lsn)
    FOR UPDATE;
    IF NOT FOUND OR NOT claimgrind_witness.witness_position($1,v_generation,v_months,$7,$8)
       OR NOT claimgrind_witness.advance_ledger($1,$9,$10) THEN
        RETURN false;
    END IF;
    UPDATE claimgrind_witness.installations SET disclosure_lsn=greatest(disclosure_lsn,$6) WHERE installation=$1;
    RETURN true;
END;
$$;

CREATE FUNCTION claimgrind_witness.dispatch_slot_open(suppressed date,latest date,scheduled date)
RETURNS boolean LANGUAGE sql IMMUTABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT isfinite(scheduled)
        AND (suppressed IS NULL OR scheduled>suppressed)
        AND (latest IS NULL OR scheduled>=latest)
$$;

CREATE FUNCTION claimgrind_witness.dispatch_open(uuid,uuid,bigint,text,uuid,date)
RETURNS boolean LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT EXISTS (
        SELECT FROM claimgrind_witness.installations
        WHERE installation=$1 AND generation=$2 AND system_id=$3 AND timeline=$4 AND primary_id=$5
            AND transition IS NULL
            AND claimgrind_witness.dispatch_slot_open(suppress_through,latest_occurrence,$6)
    )
$$;

-- Also records the digest's disclosure position and ledger head, as acknowledge_disclosure does.
CREATE FUNCTION claimgrind_witness.acknowledge_dispatch(uuid,uuid,bigint,text,uuid,pg_lsn,date,date,bigint,bytea,bigint,bytea,bytea)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
DECLARE v_generation integer; v_months smallint;
BEGIN
    IF NOT isfinite($7) OR NOT isfinite($8) OR NOT claimgrind_witness.acknowledged('acknowledge_dispatch',$1,$2,$3,$4,$5,$6,
        int4send($7-DATE '2000-01-01')||int4send($8-DATE '2000-01-01')||int8send($9)||claimgrind_witness.field($10)
        ||int8send($11)||claimgrind_witness.field($12),$13) THEN
        RETURN false;
    END IF;
    SELECT trail_generation,trail_months INTO v_generation,v_months FROM claimgrind_witness.installations
    WHERE installation=$1 AND generation=$2 AND system_id=$3 AND timeline=$4 AND primary_id=$5
        AND transition IS NULL AND $6>'0/0'::pg_lsn AND (disclosure_lsn IS NULL OR $6>=disclosure_lsn)
        AND claimgrind_witness.near_today($8) AND $7<=$8
        AND claimgrind_witness.dispatch_slot_open(suppress_through,latest_occurrence,$7)
    FOR UPDATE;
    IF NOT FOUND OR NOT claimgrind_witness.witness_position($1,v_generation,v_months,$9,$10)
       OR NOT claimgrind_witness.advance_ledger($1,$11,$12) THEN
        RETURN false;
    END IF;
    UPDATE claimgrind_witness.installations
    SET disclosure_lsn=greatest(disclosure_lsn,$6),
        latest_occurrence=greatest(latest_occurrence,$7),
        latest_dispatch=greatest(latest_dispatch,$8)
    WHERE installation=$1;
    RETURN true;
END;
$$;

CREATE FUNCTION claimgrind_witness.fence(p_installation uuid,p_generation uuid,p_transition uuid)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
DECLARE
    current_primary claimgrind_witness.installations%ROWTYPE;
BEGIN
    SELECT * INTO current_primary
    FROM claimgrind_witness.installations
    WHERE installation=p_installation FOR UPDATE;

    IF NOT FOUND OR current_primary.generation IS DISTINCT FROM p_generation THEN
        RETURN false;
    END IF;

    IF current_primary.transition IS NOT NULL THEN
        RETURN current_primary.transition IS NOT DISTINCT FROM p_transition;
    END IF;

    IF p_transition IS NULL OR p_transition='00000000-0000-0000-0000-000000000000'
        OR EXISTS (SELECT FROM claimgrind_witness.installations WHERE generation=p_transition)
        OR EXISTS (SELECT FROM claimgrind_witness.transitions WHERE prior_generation=p_transition) THEN
        RETURN false;
    END IF;

    INSERT INTO claimgrind_witness.transitions(
        transition,installation,prior_generation,prior_primary_id,system_id,timeline,required_lsn,
        required_sequence,required_hash,required_expiry_ticks)
    VALUES (
        p_transition,p_installation,p_generation,current_primary.primary_id,
        current_primary.system_id,current_primary.timeline,current_primary.disclosure_lsn,
        coalesce(current_primary.ledger_sequence,current_primary.admitted_sequence),
        coalesce(current_primary.ledger_hash,current_primary.admitted_hash),
        current_primary.expiry_floor_ticks)
    ON CONFLICT DO NOTHING;

    IF NOT FOUND THEN
        RETURN false;
    END IF;

    UPDATE claimgrind_witness.installations SET transition=p_transition
    WHERE installation=p_installation;
    RETURN true;
END
$$;

CREATE FUNCTION claimgrind_witness.supersede_lost_target(
    p_installation uuid,p_expected uuid,p_replacement uuid)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
DECLARE
    pending uuid;
BEGIN
    IF current_setting('fsync')<>'on' THEN
        RETURN false;
    END IF;

    SELECT transition INTO pending FROM claimgrind_witness.installations
    WHERE installation=p_installation FOR UPDATE;

    IF pending IS NULL OR p_expected IS NULL OR p_replacement IS NULL
        OR p_replacement='00000000-0000-0000-0000-000000000000'
        OR p_expected=p_replacement THEN
        RETURN false;
    END IF;

    IF pending=p_replacement THEN
        RETURN EXISTS (
            SELECT FROM claimgrind_witness.transitions
            WHERE installation=p_installation AND transition=pending AND supersedes=p_expected);
    END IF;

    IF pending<>p_expected
        OR EXISTS (SELECT FROM claimgrind_witness.transitions WHERE transition=p_replacement)
        OR EXISTS (SELECT FROM claimgrind_witness.installations WHERE generation=p_replacement)
        OR EXISTS (SELECT FROM claimgrind_witness.transitions WHERE prior_generation=p_replacement) THEN
        RETURN false;
    END IF;

    INSERT INTO claimgrind_witness.transitions(transition,installation,supersedes,fence_origin,superseded_at)
    SELECT p_replacement,installation,transition,coalesce(fence_origin,transition),clock_timestamp()
    FROM claimgrind_witness.transitions
    WHERE installation=p_installation AND transition=p_expected AND sealed_digest IS NOT NULL
    ON CONFLICT DO NOTHING;

    IF NOT FOUND THEN
        RETURN false;
    END IF;

    UPDATE claimgrind_witness.installations SET transition=p_replacement
    WHERE installation=p_installation;
    RETURN true;
END
$$;

CREATE FUNCTION claimgrind_witness.record_gap(p_installation uuid,p_transition uuid,p_reason text)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
BEGIN
    -- Lock the pending installation first. Both decision commands then update the
    -- same transition row, which also protects against a stale transaction snapshot.
    PERFORM 1 FROM claimgrind_witness.installations
    WHERE installation=p_installation AND transition=p_transition FOR UPDATE;
    IF NOT FOUND THEN
        RETURN false;
    END IF;

    IF p_reason IS NULL THEN
        RETURN false;
    END IF;

    -- A gap accepts that acknowledged history past the admitted position is lost, so the restore
    -- must hold the admitted position rather than the newest anchored head. The waived head stays
    -- on the installation until activation records it.
    UPDATE claimgrind_witness.transitions t
    SET gap_reason=p_reason,gap_recorded_at=clock_timestamp(),
        required_sequence=i.admitted_sequence,required_hash=i.admitted_hash
    FROM claimgrind_witness.installations i
    WHERE t.installation=p_installation AND t.transition=p_transition AND i.installation=t.installation
        AND t.required_lsn IS NOT NULL AND t.fence_origin IS NULL AND t.sealed_digest IS NULL AND t.gap_reason IS NULL;
    IF FOUND THEN
        RETURN true;
    END IF;

    -- An exact repeat of a recorded decision is an observation, even after sealing.
    RETURN EXISTS (
        SELECT FROM claimgrind_witness.fence_decisions
        WHERE installation=p_installation AND transition=p_transition AND (decision).gap_reason=p_reason);
END
$$;

-- Seal the branch, proposed gap and admitted checkpoint together.
-- The dispatch floor has its own monotonic checks at activation.
CREATE FUNCTION claimgrind_witness.fence_digest(p_installation uuid,p_transition uuid)
RETURNS bytea LANGUAGE sql STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT sha256(convert_to(jsonb_build_array(
        (decision).prior_generation,(decision).prior_primary_id,(decision).system_id,
        (decision).timeline,(decision).required_lsn::text,(decision).gap_reason,
        (decision).required_sequence,encode((decision).required_hash,'hex'),(decision).required_expiry_ticks
    )::text,'UTF8'))
    FROM claimgrind_witness.fence_decisions t
    WHERE t.installation=p_installation AND t.transition=p_transition
$$;

-- The application authenticates the target and its history. The witness checks
-- that the supplied fork covers the retained position or a recorded gap applies.
CREATE FUNCTION claimgrind_witness.covers_disclosures(
    claimgrind_witness.transitions,bigint,text,pg_lsn,pg_lsn)
RETURNS boolean LANGUAGE sql IMMUTABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT ($1).required_lsn IS NULL OR ($1).gap_reason IS NOT NULL
        OR (($1).system_id=$2 AND ($1).timeline<>$3
            AND ($1).required_lsn<=$5 AND $5<=$4)
$$;

CREATE FUNCTION claimgrind_witness.seal_fence(
    p_installation uuid,p_transition uuid,p_expected bytea,
    p_system_id bigint,p_timeline text,p_flushed pg_lsn,p_fork pg_lsn,
    p_target uuid,p_approval bytea,p_checkpoint bytea)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
BEGIN
    PERFORM 1 FROM claimgrind_witness.installations
    WHERE installation=p_installation AND transition=p_transition FOR UPDATE;
    IF NOT FOUND OR p_expected IS NULL OR p_target IS NULL OR p_approval IS NULL OR p_checkpoint IS NULL
        OR p_target='00000000-0000-0000-0000-000000000000' THEN
        RETURN false;
    END IF;

    UPDATE claimgrind_witness.transitions t
    SET sealed_digest=p_expected,sealed_at=clock_timestamp(),sealed_target=p_target,sealed_approval=p_approval,
        checkpoint_digest=CASE WHEN t.fence_origin IS NULL THEN p_checkpoint END
    FROM claimgrind_witness.fence_decisions d
    WHERE t.installation=p_installation AND t.transition=p_transition
        AND d.installation=t.installation AND d.transition=t.transition
        AND t.sealed_digest IS NULL
        AND (t.fence_origin IS NULL OR (d.decision).checkpoint_digest=p_checkpoint)
        AND claimgrind_witness.fence_digest(p_installation,p_transition)=p_expected
        AND claimgrind_witness.covers_disclosures(d.decision,p_system_id,p_timeline,p_flushed,p_fork);
    IF FOUND THEN
        RETURN true;
    END IF;

    RETURN EXISTS (
        SELECT FROM claimgrind_witness.transitions t
        JOIN claimgrind_witness.fence_decisions d USING (installation,transition)
        WHERE t.installation=p_installation AND t.transition=p_transition
            AND t.sealed_digest=p_expected
            AND (d.decision).checkpoint_digest=p_checkpoint
            AND t.sealed_target=p_target AND t.sealed_approval=p_approval
            AND claimgrind_witness.covers_disclosures(d.decision,p_system_id,p_timeline,p_flushed,p_fork));
END
$$;

CREATE TABLE claimgrind_witness.preparations (
    installation uuid NOT NULL,
    transition uuid NOT NULL,
    primary_id uuid NOT NULL UNIQUE,
    system_id bigint NOT NULL,
    timeline text NOT NULL CHECK (timeline ~ '^[0-9A-F]{8}$'),
    fence_digest bytea NOT NULL CHECK (octet_length(fence_digest)=32),
    preparation_digest bytea NOT NULL CHECK (octet_length(preparation_digest)=32),
    admitted_sequence bigint NOT NULL CHECK (admitted_sequence>0),
    admitted_hash bytea NOT NULL CHECK (octet_length(admitted_hash)=32),
    expiry_floor_ticks bigint CHECK (expiry_floor_ticks BETWEEN 0 AND 3155378975999999999),
    credential_floor timestamptz NOT NULL CHECK (isfinite(credential_floor)),
    prepared_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (installation,transition),
    FOREIGN KEY (installation,transition)
        REFERENCES claimgrind_witness.transitions(installation,transition)
);

-- A restore checkpoint must hold the decision's required head: the newest head the witness
-- anchored when it fenced, not only the position the installation was admitted at, since a
-- checkpoint behind it would roll acknowledged writes back. Only a recorded gap lowers it.
-- Prefix membership at a higher head is verified by replay on the target.
-- The witness independently rejects a lower position or cutoff and a different hash at equality.
CREATE FUNCTION claimgrind_witness.retains_checkpoint(bigint,bytea,bigint,bigint,bytea,bigint)
RETURNS boolean LANGUAGE sql IMMUTABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT ($1>$4 OR ($1=$4 AND $2=$5)) AND ($6 IS NULL OR $3 >= $6)
$$;

CREATE FUNCTION claimgrind_witness.prepare_target(uuid,uuid,uuid,bigint,text,bytea,bytea,bigint,bytea,bigint,timestamptz)
RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
    WITH fenced AS MATERIALIZED (
        SELECT installation FROM claimgrind_witness.installations
        WHERE installation=$1 AND transition=$2
            AND isfinite($11) AND (credential_floor IS NULL OR $11 >= credential_floor)
            AND EXISTS(SELECT FROM claimgrind_witness.fence_decisions d
                       WHERE d.installation=$1 AND d.transition=$2
                           AND claimgrind_witness.retains_checkpoint(
                               $8,$9,$10,(d.decision).required_sequence,(d.decision).required_hash,
                               (d.decision).required_expiry_ticks))
            AND EXISTS(SELECT FROM claimgrind_witness.transitions t
                       WHERE t.installation=$1 AND t.transition=$2 AND t.sealed_target=$3 AND t.sealed_digest=$6)
        FOR UPDATE
    ), prepared AS (
        INSERT INTO claimgrind_witness.preparations(
            installation,transition,primary_id,system_id,timeline,fence_digest,preparation_digest,
            admitted_sequence,admitted_hash,expiry_floor_ticks,credential_floor)
        SELECT installation,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11 FROM fenced
        ON CONFLICT (installation,transition) DO NOTHING
        RETURNING 1
    )
    SELECT EXISTS(SELECT FROM prepared) OR EXISTS (
        SELECT FROM fenced f JOIN claimgrind_witness.preparations p USING (installation)
        WHERE p.transition=$2 AND p.primary_id=$3 AND p.system_id=$4 AND p.timeline=$5
            AND p.fence_digest=$6 AND p.preparation_digest=$7
            AND p.admitted_sequence=$8 AND p.admitted_hash=$9 AND p.expiry_floor_ticks IS NOT DISTINCT FROM $10
            AND p.credential_floor=$11
    )
$$;

CREATE TABLE claimgrind_witness.activations (
    installation uuid NOT NULL,
    generation uuid NOT NULL,
    system_id bigint NOT NULL,
    timeline text NOT NULL,
    old_required_lsn pg_lsn,
    admitted_lsn pg_lsn NOT NULL,
    suppress_through date NOT NULL CHECK (isfinite(suppress_through)),
    -- The trail generation before activation. A gap restore starts the next one.
    prior_trail_generation integer NOT NULL,
    -- The restored trail's newest position. A gap restore keeps checking the earlier generation's
    -- positions up to it and reports the rest as waived.
    kept_through bigint NOT NULL CHECK (kept_through BETWEEN 0 AND 9007199254740991),
    -- The ledger anchor this activation replaced.
    prior_ledger_sequence bigint,
    prior_ledger_hash bytea,
    activated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (installation,generation),
    FOREIGN KEY (installation,generation)
        REFERENCES claimgrind_witness.preparations(installation,transition)
);
CREATE FUNCTION claimgrind_witness.permanent_activation()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog, pg_temp AS $$
BEGIN RAISE EXCEPTION 'witness activations are permanent'; END;
$$;
CREATE TRIGGER activations_guard_rows BEFORE UPDATE OR DELETE ON claimgrind_witness.activations FOR EACH ROW EXECUTE FUNCTION claimgrind_witness.permanent_activation();
CREATE TRIGGER activations_guard_truncate BEFORE TRUNCATE ON claimgrind_witness.activations FOR EACH STATEMENT EXECUTE FUNCTION claimgrind_witness.permanent_activation();

CREATE FUNCTION claimgrind_witness.activate(uuid,uuid,bigint,text,pg_lsn,pg_lsn,date,uuid,bytea,bigint)
RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
    WITH previous AS MATERIALIZED (
        SELECT * FROM claimgrind_witness.installations
        WHERE installation=$1 AND transition=$2
            AND EXISTS(
                SELECT FROM claimgrind_witness.preparations p
                JOIN claimgrind_witness.transitions t USING (installation,transition)
                JOIN claimgrind_witness.fence_decisions d USING (installation,transition)
                WHERE p.installation=$1 AND p.transition=$2
                    AND p.primary_id=$8 AND p.system_id=$3 AND p.timeline=$4
                    AND p.preparation_digest=$9 AND p.fence_digest=t.sealed_digest AND t.sealed_target=$8
                    AND claimgrind_witness.retains_checkpoint(
                        p.admitted_sequence,p.admitted_hash,p.expiry_floor_ticks,
                        (d.decision).required_sequence,(d.decision).required_hash,
                        (d.decision).required_expiry_ticks)
                    AND claimgrind_witness.covers_disclosures(d.decision,$3,$4,$5,$6))
            AND $5>'0/0'::pg_lsn
            AND (latest_dispatch IS NULL OR $7 >= latest_dispatch)
            AND (suppress_through IS NULL OR $7 >= suppress_through)
        FOR UPDATE
    ), activation AS (
        INSERT INTO claimgrind_witness.activations(installation,generation,system_id,timeline,old_required_lsn,admitted_lsn,suppress_through,prior_trail_generation,prior_ledger_sequence,prior_ledger_hash,kept_through)
        SELECT installation,$2,$3,$4,disclosure_lsn,$5,$7,trail_generation,ledger_sequence,ledger_hash,$10 FROM previous
        RETURNING installation,generation
    ), published AS (
        UPDATE claimgrind_witness.installations i
        SET generation=$2,primary_id=$8,system_id=$3,timeline=$4,disclosure_lsn=$5,transition=NULL,suppress_through=$7,
            admitted_sequence=p.admitted_sequence,admitted_hash=p.admitted_hash,expiry_floor_ticks=p.expiry_floor_ticks,
            credential_floor=p.credential_floor,ledger_sequence=NULL,ledger_hash=NULL,
            -- A covering restore keeps every acknowledged trail position, so the trail continues. A
            -- recorded disclosure gap waives that coverage and starts the next trail generation.
            trail_generation=i.trail_generation+CASE WHEN (d.decision).gap_reason IS NULL THEN 0 ELSE 1 END
        FROM activation a
        JOIN claimgrind_witness.preparations p ON p.installation=a.installation AND p.transition=a.generation
        JOIN claimgrind_witness.fence_decisions d ON d.installation=a.installation AND d.transition=a.generation
        WHERE i.installation=a.installation
        RETURNING i.installation
    )
    SELECT EXISTS(SELECT FROM published)
        OR EXISTS (
            SELECT FROM claimgrind_witness.installations
            WHERE installation=$1 AND generation=$2 AND system_id=$3 AND timeline=$4 AND primary_id=$8 AND transition IS NULL
                AND EXISTS(SELECT FROM claimgrind_witness.preparations p WHERE p.installation=$1 AND p.transition=$2
                           AND p.primary_id=$8 AND p.preparation_digest=$9)
        )
$$;

CREATE FUNCTION claimgrind_witness.widen_reopen_floor(uuid,uuid,uuid,bigint,text,date)
RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
    WITH admitted AS (
        UPDATE claimgrind_witness.installations
        SET suppress_through=greatest(suppress_through,latest_dispatch,$6)
        WHERE installation=$1 AND generation=$2 AND primary_id=$3 AND system_id=$4 AND timeline=$5
            AND transition IS NULL AND isfinite($6)
        RETURNING 1
    )
    SELECT EXISTS(SELECT FROM admitted)
$$;

-- Records the primary's committed ledger head, by advance_ledger's rule. A flushed position behind
-- an acknowledged one is refused too.
CREATE FUNCTION claimgrind_witness.acknowledge_ledger(uuid,uuid,bigint,text,uuid,pg_lsn,bigint,bytea,bytea)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
BEGIN
    IF NOT claimgrind_witness.acknowledged('acknowledge_ledger',$1,$2,$3,$4,$5,$6,
        int8send($7)||claimgrind_witness.field($8),$9) THEN
        RETURN false;
    END IF;
    PERFORM FROM claimgrind_witness.installations
    WHERE installation=$1 AND generation=$2 AND system_id=$3 AND timeline=$4 AND primary_id=$5
        AND transition IS NULL AND $6>'0/0'::pg_lsn AND (disclosure_lsn IS NULL OR $6>=disclosure_lsn)
    FOR UPDATE;
    RETURN FOUND AND claimgrind_witness.advance_ledger($1,$7,$8);
END;
$$;

-- What verify compares against: the current trail generation, its newest position and the
-- anchored ledger head.
-- It also states the newest flushed position the primary acknowledged. A caller compares it with a
-- position it reads from the primary afterwards: an earlier one can be behind without a rollback.
CREATE FUNCTION claimgrind_witness.anchor(p_installation uuid)
RETURNS TABLE(trail_generation integer,through bigint,ledger_sequence bigint,ledger_hash bytea,flushed pg_lsn,
    ledger_public_key bytea)
LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT i.trail_generation,
           coalesce((SELECT max(d.id) FROM claimgrind_witness.disclosures d
                     WHERE d.installation=i.installation AND d.trail_generation=i.trail_generation),0),
           coalesce(i.ledger_sequence,i.admitted_sequence),coalesce(i.ledger_hash,i.admitted_hash),
           i.disclosure_lsn,i.ledger_public_key
    FROM claimgrind_witness.installations i WHERE i.installation=p_installation
$$;

CREATE FUNCTION claimgrind_witness.positions(p_installation uuid,p_generation integer,p_lower bigint,p_upper bigint)
RETURNS TABLE(id bigint,entry_hash bytea)
LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT id,entry_hash FROM claimgrind_witness.disclosures
    WHERE installation=p_installation AND trail_generation=p_generation AND id>p_lower AND id<=p_upper
    ORDER BY id
$$;

-- An owner's correction after investigating an anchor divergence. It moves the ledger anchor to
-- the position the owner states and starts a new trail generation; earlier positions stay as
-- evidence. Every correction is recorded and permanent.
-- Every activation that a recorded gap allowed, with the ledger anchor it waived. verify reports
-- each as a notice on every run, so an accepted loss of history stays visible.
CREATE FUNCTION claimgrind_witness.accepted_gaps(p_installation uuid)
RETURNS TABLE(activation uuid,activated_at timestamptz,reason text,waived_sequence bigint,waived_hash bytea,
    waived_disclosures bigint)
LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT a.generation,a.activated_at,(d.decision).gap_reason,a.prior_ledger_sequence,a.prior_ledger_hash,
           (SELECT count(*) FROM claimgrind_witness.disclosures w WHERE w.installation=a.installation
                AND w.trail_generation=a.prior_trail_generation AND w.id>a.kept_through)
    FROM claimgrind_witness.activations a
    JOIN claimgrind_witness.fence_decisions d ON d.installation=a.installation AND d.transition=a.generation
    WHERE a.installation=p_installation AND (d.decision).gap_reason IS NOT NULL
    ORDER BY a.activated_at,a.generation
$$;

CREATE TABLE claimgrind_witness.corrections (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    installation uuid NOT NULL REFERENCES claimgrind_witness.installations(installation),
    corrected_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    corrected_by name NOT NULL DEFAULT session_user,
    -- The row is permanent and every verify reply states its reason, so the reason must fit that reply:
    -- its length counts every character, and it holds no Unicode noncharacter.
    reason text NOT NULL CHECK (btrim(reason)<>'' AND length(reason)<=500
        AND reason !~ '[\uFDD0-\uFDEF\uFFFE\uFFFF\U0001FFFE\U0001FFFF\U0002FFFE\U0002FFFF\U0003FFFE\U0003FFFF\U0004FFFE\U0004FFFF\U0005FFFE\U0005FFFF\U0006FFFE\U0006FFFF\U0007FFFE\U0007FFFF\U0008FFFE\U0008FFFF\U0009FFFE\U0009FFFF\U000AFFFE\U000AFFFF\U000BFFFE\U000BFFFF\U000CFFFE\U000CFFFF\U000DFFFE\U000DFFFF\U000EFFFE\U000EFFFF\U000FFFFE\U000FFFFF\U0010FFFE\U0010FFFF]'),
    prior_ledger_sequence bigint NOT NULL,
    prior_ledger_hash bytea NOT NULL,
    prior_trail_generation integer NOT NULL,
    -- The register's newest trail position the owner states it still holds. verify keeps checking
    -- the earlier generation's positions up to it and reports the rest as waived.
    kept_through bigint NOT NULL CHECK (kept_through BETWEEN 0 AND 9007199254740991),
    ledger_sequence bigint NOT NULL CHECK (ledger_sequence BETWEEN 1 AND 9007199254740991),
    ledger_hash bytea NOT NULL CHECK (octet_length(ledger_hash)=32)
);
CREATE FUNCTION claimgrind_witness.permanent_correction()
RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog, pg_temp AS $$
BEGIN RAISE EXCEPTION 'witness corrections are permanent'; END;
$$;
CREATE TRIGGER corrections_guard_rows BEFORE UPDATE OR DELETE ON claimgrind_witness.corrections FOR EACH ROW EXECUTE FUNCTION claimgrind_witness.permanent_correction();
CREATE TRIGGER corrections_guard_truncate BEFORE TRUNCATE ON claimgrind_witness.corrections FOR EACH STATEMENT EXECUTE FUNCTION claimgrind_witness.permanent_correction();

CREATE FUNCTION claimgrind_witness.correct_anchor(p_installation uuid,p_reason text,p_sequence bigint,p_hash bytea,p_kept_through bigint)
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
DECLARE current claimgrind_witness.installations; recorded bigint;
BEGIN
    SELECT * INTO STRICT current FROM claimgrind_witness.installations WHERE installation=p_installation FOR UPDATE;
    INSERT INTO claimgrind_witness.corrections(installation,reason,prior_ledger_sequence,prior_ledger_hash,
        prior_trail_generation,kept_through,ledger_sequence,ledger_hash)
    VALUES (p_installation,p_reason,coalesce(current.ledger_sequence,current.admitted_sequence),
        coalesce(current.ledger_hash,current.admitted_hash),current.trail_generation,p_kept_through,p_sequence,p_hash)
    RETURNING id INTO recorded;
    UPDATE claimgrind_witness.installations
    SET ledger_sequence=p_sequence,ledger_hash=p_hash,trail_generation=trail_generation+1,disclosure_lsn=NULL
    WHERE installation=p_installation;
    RETURN recorded;
END;
$$;

-- Every correction, with the anchor it replaced and how many acknowledged trail positions past the
-- kept one it waived. verify reports each as a notice on every run.
CREATE FUNCTION claimgrind_witness.anchor_corrections(p_installation uuid)
RETURNS TABLE(correction bigint,corrected_at timestamptz,reason text,waived_sequence bigint,waived_hash bytea,
    waived_disclosures bigint)
LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT c.id,c.corrected_at,c.reason,c.prior_ledger_sequence,c.prior_ledger_hash,
           (SELECT count(*) FROM claimgrind_witness.disclosures w WHERE w.installation=c.installation
                AND w.trail_generation=c.prior_trail_generation AND w.id>c.kept_through)
    FROM claimgrind_witness.corrections c WHERE c.installation=p_installation
    ORDER BY c.id
$$;

-- Every trail generation a correction or gap restore superseded, with its newest retained position
-- at or before the kept one. verify checks those positions as it checks the current generation's.
CREATE FUNCTION claimgrind_witness.superseded_trails(p_installation uuid)
RETURNS TABLE(trail_generation integer,held_through bigint)
LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT b.generation,coalesce((
        SELECT max(w.id) FROM claimgrind_witness.disclosures w
        WHERE w.installation=p_installation AND w.trail_generation=b.generation AND w.id<=b.kept_through),0)
    FROM (
        SELECT prior_trail_generation AS generation,kept_through FROM claimgrind_witness.corrections
        WHERE installation=p_installation
        UNION ALL
        SELECT a.prior_trail_generation,a.kept_through FROM claimgrind_witness.activations a
        JOIN claimgrind_witness.fence_decisions d ON d.installation=a.installation AND d.transition=a.generation
        WHERE a.installation=p_installation AND (d.decision).gap_reason IS NOT NULL
    ) b
    ORDER BY 1
$$;

-- The administration login reaches the witness only through the definers below. None of them
-- returns the acknowledgement key.

-- Enrolls a fresh installation at its admitted position, pinning its ledger public key and
-- acknowledgement key. An exact repeat changes nothing.
CREATE FUNCTION claimgrind_witness.enroll(
    p_installation uuid,p_generation uuid,p_system_id bigint,p_timeline text,p_primary_id uuid,
    p_admitted_sequence bigint,p_admitted_hash bytea,p_expiry_floor_ticks bigint,p_trail_months smallint,
    p_ledger_public_key bytea,p_acknowledgement_key bytea)
RETURNS void LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog, pg_temp AS $$
    INSERT INTO claimgrind_witness.installations(
        installation,generation,system_id,timeline,primary_id,admitted_sequence,admitted_hash,
        expiry_floor_ticks,trail_months,ledger_public_key,acknowledgement_key)
    SELECT p_installation,p_generation,p_system_id,p_timeline,p_primary_id,p_admitted_sequence,p_admitted_hash,
        p_expiry_floor_ticks,p_trail_months,p_ledger_public_key,p_acknowledgement_key
    WHERE current_setting('fsync')='on'
    ON CONFLICT DO NOTHING
$$;

-- The fence a restore of this transition proceeds under, while pending or once active.
CREATE FUNCTION claimgrind_witness.fence_state(p_installation uuid,p_transition uuid)
RETURNS TABLE(system_id bigint,timeline text,disclosure_lsn text,latest_dispatch date,suppress_through date,
    gap boolean,already_active boolean,primary_id uuid,fence_digest bytea,sealed_digest bytea,
    preparation_digest bytea,sealed_approval bytea,checkpoint_digest bytea,required_sequence bigint,
    required_hash bytea,required_expiry_ticks bigint,credential_floor timestamptz,latest_occurrence date)
LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT i.system_id,i.timeline,i.disclosure_lsn::text,i.latest_dispatch,i.suppress_through,
           (d.decision).gap_reason IS NOT NULL,
           i.transition IS NULL,i.primary_id,
           claimgrind_witness.fence_digest(i.installation,p_transition),
           (SELECT t.sealed_digest FROM claimgrind_witness.transitions t
            WHERE t.installation=i.installation AND t.transition=p_transition),
           (SELECT p.preparation_digest FROM claimgrind_witness.preparations p
            WHERE p.installation=i.installation AND p.transition=p_transition),
           (SELECT t.sealed_approval FROM claimgrind_witness.transitions t
            WHERE t.installation=i.installation AND t.transition=p_transition),
           (d.decision).checkpoint_digest,(d.decision).required_sequence,
           (d.decision).required_hash,(d.decision).required_expiry_ticks,i.credential_floor,i.latest_occurrence
    FROM claimgrind_witness.installations i
    JOIN claimgrind_witness.fence_decisions d ON d.installation=i.installation AND d.transition=p_transition
    WHERE i.installation=p_installation AND (i.transition=p_transition OR (i.transition IS NULL AND i.generation=p_transition))
$$;

-- The witness's clock and credential floor while this transition is pending.
CREATE FUNCTION claimgrind_witness.credential_clock(p_installation uuid,p_transition uuid)
RETURNS TABLE(observed_at timestamptz,credential_floor timestamptz)
LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT clock_timestamp(),i.credential_floor FROM claimgrind_witness.installations i
    WHERE i.installation=p_installation AND i.transition=p_transition
$$;

-- What the documented restore procedure reads back: the installation's current state, without
-- its keys.
CREATE FUNCTION claimgrind_witness.installation_state(p_installation uuid)
RETURNS TABLE(generation uuid,primary_id uuid,system_id bigint,timeline text,disclosure_lsn pg_lsn,transition uuid,
    latest_occurrence date,latest_dispatch date,suppress_through date,admitted_sequence bigint,admitted_hash bytea,
    expiry_floor_ticks bigint,trail_generation integer,ledger_sequence bigint,ledger_hash bytea)
LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT generation,primary_id,system_id,timeline,disclosure_lsn,transition,latest_occurrence,latest_dispatch,
           suppress_through,admitted_sequence,admitted_hash,expiry_floor_ticks,trail_generation,
           ledger_sequence,ledger_hash
    FROM claimgrind_witness.installations WHERE installation=p_installation
$$;

-- Every transition of the installation, with its gap, seal and supersession.
CREATE FUNCTION claimgrind_witness.transition_states(p_installation uuid)
RETURNS TABLE(transition uuid,prior_generation uuid,required_lsn pg_lsn,gap_reason text,gap_recorded_at timestamptz,
    sealed_at timestamptz,sealed_target uuid,supersedes uuid,fence_origin uuid,superseded_at timestamptz)
LANGUAGE sql SECURITY DEFINER STABLE SET search_path=pg_catalog, pg_temp AS $$
    SELECT transition,prior_generation,required_lsn,gap_reason,gap_recorded_at,sealed_at,sealed_target,
           supersedes,fence_origin,superseded_at
    FROM claimgrind_witness.transitions WHERE installation=p_installation
    ORDER BY coalesce(sealed_at,gap_recorded_at),transition
$$;

REVOKE ALL ON ALL TABLES IN SCHEMA claimgrind_witness FROM PUBLIC;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA claimgrind_witness FROM PUBLIC;
GRANT USAGE ON SCHEMA claimgrind_witness TO claimgrind_witness_runtime;
GRANT EXECUTE ON FUNCTION claimgrind_witness.is_active(uuid,uuid,bigint,text,uuid,timestamptz) TO claimgrind_witness_runtime;
GRANT EXECUTE ON FUNCTION claimgrind_witness.acknowledge_ledger(uuid,uuid,bigint,text,uuid,pg_lsn,bigint,bytea,bytea) TO claimgrind_witness_runtime;
GRANT EXECUTE ON FUNCTION claimgrind_witness.anchor(uuid) TO claimgrind_witness_runtime;
GRANT EXECUTE ON FUNCTION claimgrind_witness.positions(uuid,integer,bigint,bigint) TO claimgrind_witness_runtime;
GRANT EXECUTE ON FUNCTION claimgrind_witness.accepted_gaps(uuid) TO claimgrind_witness_runtime;
GRANT EXECUTE ON FUNCTION claimgrind_witness.anchor_corrections(uuid) TO claimgrind_witness_runtime;
GRANT EXECUTE ON FUNCTION claimgrind_witness.superseded_trails(uuid) TO claimgrind_witness_runtime;
GRANT EXECUTE ON FUNCTION claimgrind_witness.acknowledge_disclosure(uuid,uuid,bigint,text,uuid,pg_lsn,bigint,bytea,bigint,bytea,bytea) TO claimgrind_witness_runtime;
GRANT EXECUTE ON FUNCTION claimgrind_witness.dispatch_open(uuid,uuid,bigint,text,uuid,date) TO claimgrind_witness_runtime;
GRANT EXECUTE ON FUNCTION claimgrind_witness.acknowledge_dispatch(uuid,uuid,bigint,text,uuid,pg_lsn,date,date,bigint,bytea,bigint,bytea,bytea) TO claimgrind_witness_runtime;
-- The administration login: the restore, enrollment and correction definers, and what verify and
-- the restore procedure read. No table, no CREATE, no membership in the owner.
GRANT USAGE ON SCHEMA claimgrind_witness TO claimgrind_witness_admin;
GRANT EXECUTE ON FUNCTION
    claimgrind_witness.enroll(uuid,uuid,bigint,text,uuid,bigint,bytea,bigint,smallint,bytea,bytea),
    claimgrind_witness.fence(uuid,uuid,uuid),
    claimgrind_witness.supersede_lost_target(uuid,uuid,uuid),
    claimgrind_witness.record_gap(uuid,uuid,text),
    claimgrind_witness.seal_fence(uuid,uuid,bytea,bigint,text,pg_lsn,pg_lsn,uuid,bytea,bytea),
    claimgrind_witness.prepare_target(uuid,uuid,uuid,bigint,text,bytea,bytea,bigint,bytea,bigint,timestamptz),
    claimgrind_witness.activate(uuid,uuid,bigint,text,pg_lsn,pg_lsn,date,uuid,bytea,bigint),
    claimgrind_witness.widen_reopen_floor(uuid,uuid,uuid,bigint,text,date),
    claimgrind_witness.correct_anchor(uuid,text,bigint,bytea,bigint),
    claimgrind_witness.fence_state(uuid,uuid),
    claimgrind_witness.credential_clock(uuid,uuid),
    claimgrind_witness.installation_state(uuid),
    claimgrind_witness.transition_states(uuid),
    claimgrind_witness.is_active(uuid,uuid,bigint,text,uuid,timestamptz),
    claimgrind_witness.anchor(uuid),
    claimgrind_witness.positions(uuid,integer,bigint,bigint),
    claimgrind_witness.accepted_gaps(uuid),
    claimgrind_witness.anchor_corrections(uuid),
    claimgrind_witness.superseded_trails(uuid)
TO claimgrind_witness_admin;
COMMIT;
