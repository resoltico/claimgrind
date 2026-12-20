module ClaimGrind.IntegrationTests.LedgerStructureTests

open System
open System.Threading
open Expecto
open Npgsql
open ClaimGrind.Application.Storage
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport

let private token = CancellationToken.None

// Deliberately unregistered task/part tokens and opaque payload bytes exercise SQL structure only.
let private appendFunction =
    """
CREATE FUNCTION public.test_append_part(i uuid,a text,aggregate_id uuid,k text,part_id uuid,r bigint,ref_key text,erase text,erase_id uuid,private_content boolean,p_format smallint)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE h claimgrind.ledger_head%ROWTYPE; n bigint; effect jsonb; compartments jsonb; hash bytea;
BEGIN
 SELECT * INTO STRICT h FROM claimgrind.ledger_head WHERE singleton;
 n:=h.sequence+1;
 effect:=jsonb_build_object('aggregate',jsonb_build_object('kind',a,'id',aggregate_id),'part',jsonb_build_object('kind',k,'id',part_id),'revision',r);
 IF ref_key IS NOT NULL THEN effect:=effect||jsonb_build_object('naturalKey',ref_key); END IF;
 IF erase IS NOT NULL THEN effect:=effect||jsonb_build_object('erases',jsonb_build_object('kind',erase,'id',erase_id)); END IF;
 compartments:='[]'::jsonb;
 IF private_content THEN
  effect:=effect||jsonb_build_object('compartment',0);
  compartments:=jsonb_build_array(jsonb_build_object('ordinal',0,'owner',jsonb_build_object('kind',CASE a WHEN 'FAMILY' THEN 'FAMILY' ELSE 'PROFILE' END,'id',aggregate_id),'commitment',repeat('11',32),'nonce',lpad(to_hex(n),152,'0'),'nonceFingerprint',lpad(to_hex(n),64,'0'),'payload',repeat('a5',46)));
 END IF;
 hash:=decode(lpad(to_hex(n),64,'0'),'hex');
 PERFORM claimgrind.append_operation(i,n,h.entry_hash,hash,p_format,gen_random_uuid(),'00000000-0000-4000-8000-000000000001',clock_timestamp(),CASE a WHEN 'PERSON' THEN NULL ELSE DATE '2026-11-16' END,a,'sample.change',jsonb_build_object('binding','{}'::jsonb,'retained','{}'::jsonb),jsonb_build_array(effect),compartments,NULL,decode(repeat('00',64),'hex'),claimgrind.hmac_sha256(decode('SEAL_KEY_HEX','hex'),sha256(convert_to('claimgrind ledger entry v2','UTF8')||'\x00'::bytea||hash||convert_to('claimgrind_runtime','UTF8'))));
END;
$$;
-- Test-only: the synthetic seal lets storage reach the structural check each case targets.
GRANT EXECUTE ON FUNCTION claimgrind.hmac_sha256(bytea,bytea) TO claimgrind_runtime;
GRANT EXECUTE ON FUNCTION public.test_append_part(uuid,text,uuid,text,uuid,bigint,text,text,uuid,boolean,smallint) TO claimgrind_runtime;
"""

let private id number =
    Guid.Parse(sprintf "00000000-0000-4000-8000-%012d" number)

let private nullable value =
    value |> Option.map box |> Option.defaultValue (box DBNull.Value)

let private expectSql state constraintName action =
    task {
        let mutable rejection = None

        try
            do! action ()
        with :? PostgresException as error ->
            rejection <- Some(error.SqlState, Option.ofObj error.ConstraintName)

        Expect.equal
            rejection
            (Some(state, constraintName))
            "The intended structural protection rejected the mutation"
    }

let private controls (database: PostgresFixture.Database) =
    task {
        use! owner = database.OwnerSource.OpenConnectionAsync()

        let! _ =
            DatabaseSession.execute
                owner
                (appendFunction.Replace(
                    "SEAL_KEY_HEX",
                    Convert.ToHexStringLower PostgresFixture.ledgerKey.SealKey
                ))
                [||]
                token

        use! runtime = database.RuntimeSource.OpenConnectionAsync()

        let appendWithFormat
            format
            aggregate
            aggregateId
            kind
            partId
            revision
            key
            erase
            erasedId
            privateContent
            =
            task {
                let! _ =
                    DatabaseSession.execute
                        runtime
                        "SELECT public.test_append_part($1::uuid,$2::text,$3::uuid,$4::text,$5::uuid,$6::bigint,$7::text,$8::text,$9::uuid,$10::boolean,$11::smallint)"
                        [|
                            box database.Fixture.InstallationId
                            box aggregate
                            box aggregateId
                            box kind
                            box partId
                            box revision
                            nullable key
                            nullable erase
                            nullable erasedId
                            box privateContent
                            box (format: int16)
                        |]
                        token

                return ()
            }

        let currentFormat = int16 InstallationFormat.Current
        let incompatibleFormat = currentFormat - 1s
        let append = appendWithFormat currentFormat

        // Only the erasing append clears; the owner keeps the function for repair.
        let clear (connection: NpgsqlConnection) kind (identity: Guid) =
            task {
                let! rows =
                    DatabaseSession.rows
                        connection
                        "SELECT claimgrind.clear_owner($1,$2)"
                        [| box kind; box identity |]
                        token

                return DatabaseSession.value<int64> 0 (List.exactlyOne rows)
            }

        let cleared (identity: Guid) =
            task {
                let! rows =
                    DatabaseSession.rows
                        runtime
                        "SELECT count(*) FROM claimgrind.ledger_compartments WHERE owner_id=$1 AND payload IS NULL"
                        [| box identity |]
                        token

                return DatabaseSession.value<int64> 0 (List.exactlyOne rows)
            }

        do!
            expectSql
                PostgresErrorCodes.CheckViolation
                (Some "installation_installation_format_check")
                (fun () ->
                    task {
                        let! _ =
                            DatabaseSession.execute
                                owner
                                "UPDATE claimgrind.installation SET installation_format = $1"
                                [| box incompatibleFormat |]
                                token

                        return ()
                    })

        do!
            expectSql "CC004" None (fun () ->
                appendWithFormat
                    incompatibleFormat
                    "FAMILY"
                    (id 10)
                    "THING"
                    (id 11)
                    1L
                    None
                    None
                    None
                    true)

        do! append "FAMILY" (id 10) "THING" (id 11) 1L None None None true

        do!
            expectSql
                PostgresErrorCodes.CheckViolation
                (Some "ledger_installation_format_check")
                (fun () ->
                    task {
                        let! _ =
                            DatabaseSession.execute
                                owner
                                """
INSERT INTO claimgrind.ledger(sequence,previous_hash,entry_hash,installation_format,signature,operation_id,actor_id,recorded_at,business_date,aggregate_kind,task,structure,session_role)
SELECT sequence+1,entry_hash,decode(repeat('ff',32),'hex'),$1,signature,gen_random_uuid(),actor_id,recorded_at,business_date,aggregate_kind,task,structure,session_role
FROM claimgrind.ledger
"""
                                [| box incompatibleFormat |]
                                token

                        return ()
                    })

        do!
            expectSql "CC004" (Some "part_revision_chain") (fun () ->
                append "FAMILY" (id 10) "THING" (id 11) 3L None None None false)

        do!
            expectSql "CC004" (Some "part_aggregate_owner") (fun () ->
                append "FAMILY" (id 20) "THING" (id 11) 2L None None None false)

        do!
            expectSql "42501" None (fun () ->
                task {
                    let! _ = clear runtime "FAMILY" (id 10)
                    return ()
                })

        do!
            expectSql "CC002" None (fun () ->
                task {
                    let! _ = clear owner "FAMILY" (id 10)
                    return ()
                })

        let! untouched =
            DatabaseSession.rows
                runtime
                "SELECT count(*) FROM claimgrind.ledger_compartments WHERE owner_id=$1 AND nonce IS NOT NULL AND nonce_fingerprint IS NOT NULL AND payload IS NOT NULL"
                [| box (id 10) |]
                token

        Expect.equal
            (DatabaseSession.value<int64> 0 untouched.Head)
            1L
            "Rejected clearing preserves the private payload"

        do! append "FAMILY" (id 30) "THING" (id 30) 1L (Some "Mixed-Reference") None None false

        do!
            expectSql "23505" (Some "ledger_natural_key") (fun () ->
                append "FAMILY" (id 40) "THING" (id 40) 1L (Some "mixed-reference") None None false)

        use! familyErasure = runtime.BeginTransactionAsync()
        do! append "FAMILY" (id 10) "THING" (id 11) 2L None (Some "FAMILY") (Some(id 10)) false
        let! removed = cleared (id 10)
        Expect.equal removed 1L "The erasing append clears exactly its owner"
        do! familyErasure.CommitAsync()

        let! retained =
            DatabaseSession.rows
                runtime
                "SELECT octet_length(commitment),nonce IS NULL AND nonce_fingerprint IS NULL AND payload IS NULL FROM claimgrind.ledger_compartments WHERE owner_id=$1"
                [| box (id 10) |]
                token

        Expect.equal
            (DatabaseSession.value<int> 0 retained.Head, DatabaseSession.value<bool> 1 retained.Head)
            (32, true)
            "Commitment survives clearing"

        do! append "PERSON" (id 50) "THING" (id 50) 1L None None None true
        use! profileErasure = runtime.BeginTransactionAsync()
        do! append "PERSON" (id 50) "THING" (id 50) 2L None (Some "PROFILE") (Some(id 50)) false
        let! removed = cleared (id 50)
        Expect.equal removed 1L "The erasing append clears the earlier profile"
        do! profileErasure.CommitAsync()
        do! append "PERSON" (id 50) "THING" (id 50) 3L None None None true
        let! removed = clear owner "PROFILE" (id 50)
        Expect.equal removed 0L "An old erasure does not authorize clearing its replacement"

        let directClear source () =
            task {
                let! _ =
                    DatabaseSession.execute
                        source
                        "UPDATE claimgrind.ledger_compartments SET nonce=NULL,nonce_fingerprint=NULL,payload=NULL WHERE owner_id=$1 AND payload IS NOT NULL"
                        [| box (id 50) |]
                        token

                return ()
            }

        do! expectSql "42501" None (directClear runtime)
        do! expectSql "CC003" None (directClear owner)

    }

[<Tests>]
let tests =
    testCaseAsync
        "ledger SQL enforces revision chains, aggregate ownership, erasure authority and case-folded natural keys"
        (async {
            let! database = PostgresFixture.create () |> Async.AwaitTask

            try
                do! controls database |> Async.AwaitTask
            finally
                database.Fixture.Dispose()
        })
