namespace ClaimGrind.Application.Storage

open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

/// Administration connects as a role that holds the operator append yet owns nothing: it is not
/// the database owner, not a member of it, has no elevated attributes and has not switched role.
/// Such a role cannot change the schema, disable its triggers or read the ledger seal. A schema
/// without the format identity or the operator append is not a ClaimGrind schema.
module internal AdministrationAdmission =
    [<Literal>]
    let private OperatorAppend =
        "claimgrind.append_operator_operation(uuid,bigint,bytea,bytea,smallint,uuid,timestamptz,text,text,jsonb,jsonb,jsonb,bytea,bytea)"

    let private admit operator connection token =
        task {
            do! DatabaseProfile.require connection token

            // A schema without the format identity is not ClaimGrind's. The comment is catalog data
            // any login reads; resolving a function in a schema the login cannot use would raise.
            let! schema =
                DatabaseSession.rows
                    connection
                    """
                    SELECT pg_catalog.obj_description(oid, 'pg_namespace') = $1,
                           pg_catalog.has_schema_privilege(oid, 'USAGE')
                    FROM pg_catalog.pg_namespace WHERE nspname = 'claimgrind'
                    """
                    [| box InstallationFormat.Identity |]
                    token

            match schema with
            | [ row ] when DatabaseSession.optional<bool> 0 row = Some true ->
                if not (DatabaseSession.value<bool> 1 row) then
                    raise (OperatorFaultException OperatorFault.PermissionDenied)
            | _ -> raise (OperatorFaultException OperatorFault.SchemaMismatch)

            if operator then
                let! operatorAppend =
                    DatabaseSession.rows
                        connection
                        $"SELECT pg_catalog.to_regprocedure('{OperatorAppend}') IS NOT NULL"
                        [||]
                        token

                if not (DatabaseSession.value<bool> 0 operatorAppend.Head) then
                    raise (OperatorFaultException OperatorFault.SchemaMismatch)

            let! rows =
                DatabaseSession.rows
                    connection
                    $"""
                    SELECT r.rolname = current_user
                           AND r.oid <> d.datdba
                           AND NOT (r.rolsuper OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication OR r.rolbypassrls)
                           AND NOT pg_catalog.pg_has_role(r.oid, d.datdba, 'MEMBER')
                           AND (NOT $1 OR pg_catalog.has_function_privilege(
                                   r.oid, pg_catalog.to_regprocedure('{OperatorAppend}'), 'EXECUTE'))
                    FROM pg_catalog.pg_roles r CROSS JOIN pg_catalog.pg_database d
                    WHERE r.rolname = session_user AND d.datname = pg_catalog.current_database()
                    """
                    [| box operator |]
                    token

            match rows with
            | [ row ] when DatabaseSession.value<bool> 0 row -> ()
            | _ -> raise (OperatorFaultException OperatorFault.PermissionDenied)
        }

    /// Administration: role hygiene and the operator append.
    let require connection token = admit true connection token

    /// Verification reads only: role hygiene, without operator authority.
    let verifier connection token = admit false connection token
