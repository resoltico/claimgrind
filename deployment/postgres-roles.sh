#!/usr/bin/env bash
# Run against the final listener so a successful initdb is recoverable independently of provisioning.
set -euo pipefail

refuse() {
  printf '%s\n' "$1" >&2
  exit 1
}

validate_tls() {
  local configuration=/etc/claimgrind-postgres cert key trust file key_stat key_owner key_mode server_user server_name cert_public key_public
  # The container runs as the image's postgres user with no capabilities; the server never starts as root.
  server_user="$(id -u)"
  server_name="$(id -un)"
  [[ "${server_user}" != 0 && "${server_name}" == postgres ]] ||
    refuse 'Run the PostgreSQL container as the image postgres user (user: 999:999).'
  cert="${configuration}/server.pem"
  key="${configuration}/server.key"
  trust=/etc/claimgrind-postgres-ca.pem

  for file in "${cert}" "${key}"; do
    if [[ ! -f "${file}" || ! -r "${file}" || ! -s "${file}" ]]; then
      refuse 'PostgreSQL TLS certificate and key must be readable nonempty regular files.'
    fi
  done

  key_stat="$(stat -Lc '%u %a' "${key}")" ||
    refuse 'Cannot inspect PostgreSQL TLS key ownership and permissions.'
  read -r key_owner key_mode <<<"${key_stat}"
  # PostgreSQL permits a root-owned private key readable by the server group. A
  # server-owned key must have no group or other permissions.
  if [[ "${key_owner}" == "${server_user}" ]]; then
    (( (8#${key_mode} & 077) == 0 )) || refuse 'PostgreSQL server-owned TLS key must have owner-only permissions.'
  elif [[ "${key_owner}" == 0 ]]; then
    (( (8#${key_mode} & 037) == 0 )) || refuse 'PostgreSQL root-owned TLS key must have mode 0640 or stricter.'
  else
    refuse 'PostgreSQL TLS key must be owned by postgres or root.'
  fi

  cert_public="$(openssl x509 -in "${cert}" -noout -pubkey 2>/dev/null)" ||
    refuse 'PostgreSQL TLS server certificate is not a valid PEM certificate.'
  if grep -Eq '^(-----BEGIN ENCRYPTED PRIVATE KEY-----|Proc-Type:[[:space:]]*4,ENCRYPTED)' "${key}"; then
    refuse 'PostgreSQL TLS private key must be a valid unencrypted PEM key.'
  fi
  key_public="$(openssl pkey -in "${key}" -passin pass: -pubout 2>/dev/null)" ||
    refuse 'PostgreSQL TLS private key must be a valid unencrypted PEM key.'
  [[ "${cert_public}" == "${key_public}" ]] ||
    refuse 'PostgreSQL TLS private key does not match the server certificate.'
  [[ -f "${trust}" && -r "${trust}" && -s "${trust}" ]] ||
    refuse 'PostgreSQL probe CA must be a readable nonempty regular file.'
  openssl x509 -in "${configuration}/client-ca.pem" -noout >/dev/null 2>&1 ||
    refuse 'PostgreSQL administration client CA must be a readable PEM certificate.'
  [[ -f "${baseline}" && -r "${baseline}" && -s "${baseline}" ]] ||
    refuse 'The ClaimGrind baseline schema must be a readable nonempty regular file.'
  if ! openssl verify -CAfile "${trust}" -no-CApath -no-CAstore \
      -untrusted "${cert}" -purpose sslserver -verify_hostname postgres "${cert}" >/dev/null 2>&1; then
    refuse 'PostgreSQL TLS certificate does not validate for postgres against the configured CA.'
  fi
}

preflight() {
  [[ "${POSTGRES_DB:-}" == claimgrind && "${POSTGRES_USER:-}" == postgres ]] ||
    refuse 'Expected database claimgrind and local bootstrap user postgres.'

  local configuration=/etc/claimgrind-postgres superuser_password
  admin_password="$(cat "${configuration}/admin.password")"
  runtime_password="$(cat "${configuration}/runtime.password")"
  auditor_password="$(cat "${configuration}/auditor.password")"
  superuser_password="$(cat "${POSTGRES_PASSWORD_FILE:?}")"
  [[ "${admin_password}" =~ ^[0-9a-f]{64}$ && "${runtime_password}" =~ ^[0-9a-f]{64}$ &&
     "${auditor_password}" =~ ^[0-9a-f]{64}$ &&
     "${superuser_password}" =~ ^[0-9a-f]{64}$ ]] ||
    refuse 'The PostgreSQL password files must contain 64 lowercase hexadecimal characters.'

}

socket_psql=(psql -XwqAt -v ON_ERROR_STOP=1 -h /var/run/postgresql -U postgres -d claimgrind)
baseline=/etc/claimgrind-baseline.sql

control_psql=(psql -XwqAt -v ON_ERROR_STOP=1 -h /var/run/postgresql -U postgres -d postgres)
listener_query="SELECT current_setting('listen_addresses') <> ''"
database_query="SELECT EXISTS (SELECT FROM pg_database WHERE datname='claimgrind')"

inspect_control() {
  local result
  if result="$("${control_psql[@]}" -c "$1" 2>/dev/null)"; then
    printf '%s\n' "${result}"
  fi
}

provision() {
local baseline_sha256
baseline_sha256="$(sha256sum "${baseline}")" || refuse 'Cannot read the ClaimGrind baseline schema.'
baseline_sha256="${baseline_sha256%% *}"
[[ "${baseline_sha256}" =~ ^[0-9a-f]{64}$ ]] || refuse 'Cannot digest the ClaimGrind baseline schema.'
# Local bootstrap socket only. Passwords are validated before interpolation and never passed on argv.
# The schema owner cannot log in: this superuser session installs the exact baseline in its role,
# with the baseline's digest, in the same transaction as the roles.
if ! "${socket_psql[@]}" >/dev/null 2>&1 <<SQL
BEGIN;
SET LOCAL log_min_error_statement = 'panic';
SET LOCAL log_error_verbosity = 'terse';
DO \$provision\$
DECLARE db pg_database%ROWTYPE;
BEGIN
    PERFORM pg_advisory_xact_lock(1936341228);
    SELECT * INTO STRICT db FROM pg_database WHERE datname=current_database();
    IF db.encoding <> pg_char_to_encoding('UTF8') OR db.datlocprovider <> 'b'
       OR db.datlocale IS DISTINCT FROM 'C.UTF-8'
       OR current_setting('data_checksums') <> 'on' OR current_setting('ssl') <> 'on' THEN
        RAISE EXCEPTION 'Unexpected PostgreSQL profile. Check the database locale, checksums and TLS.';
    END IF;

    IF db.datdba='postgres'::regrole AND db.datacl IS NULL
       AND NOT EXISTS(SELECT FROM pg_roles WHERE rolname IN ('claimgrind_owner','claimgrind_admin','claimgrind_runtime','claimgrind_auditor'))
       AND NOT EXISTS(SELECT FROM pg_namespace
                      WHERE nspname NOT IN ('pg_catalog','pg_toast','public','information_schema')
                        AND nspname NOT LIKE 'pg_temp_%' AND nspname NOT LIKE 'pg_toast_temp_%')
       AND NOT EXISTS(SELECT FROM pg_class WHERE relnamespace='public'::regnamespace)
       AND NOT EXISTS(SELECT FROM pg_proc WHERE pronamespace='public'::regnamespace)
       AND NOT EXISTS(SELECT FROM pg_type WHERE typnamespace='public'::regnamespace)
       AND NOT EXISTS(SELECT FROM pg_extension WHERE extname<>'plpgsql') THEN
        CREATE ROLE claimgrind_owner NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
        CREATE ROLE claimgrind_admin LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD '${admin_password}';
        CREATE ROLE claimgrind_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD '${runtime_password}';
        CREATE ROLE claimgrind_auditor LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD '${auditor_password}';
        ALTER DATABASE claimgrind OWNER TO claimgrind_owner;
        REVOKE ALL ON DATABASE claimgrind FROM PUBLIC;
        GRANT CONNECT ON DATABASE claimgrind TO claimgrind_runtime, claimgrind_auditor;
        -- Rebuild stages computed projections in temporary tables.
        GRANT CONNECT, TEMPORARY ON DATABASE claimgrind TO claimgrind_admin;
        GRANT EXECUTE ON FUNCTION pg_catalog.pg_control_system() TO claimgrind_runtime, claimgrind_admin;
        REVOKE CREATE ON SCHEMA public FROM PUBLIC;

    END IF;
END;
\$provision\$;
SELECT pg_catalog.pg_get_userbyid(datdba)='claimgrind_owner'
   AND pg_catalog.to_regprocedure('claimgrind_restore_provider.current_timeline_history()') IS NULL AS provision_history,
       pg_catalog.pg_get_userbyid(datdba)='claimgrind_owner'
   AND NOT EXISTS(SELECT FROM pg_catalog.pg_namespace WHERE nspname='claimgrind') AS provision_schema
FROM pg_catalog.pg_database WHERE datname=current_database() \gset
\if :provision_history
\i /etc/claimgrind-restore-provider.sql
\endif
\if :provision_schema
SET LOCAL ROLE claimgrind_owner;
\i ${baseline}
INSERT INTO claimgrind.baseline_identity(identifier,script_sha256)
SELECT pg_catalog.obj_description('claimgrind'::regnamespace,'pg_namespace'),
       pg_catalog.decode('${baseline_sha256}','hex');
RESET ROLE;
\endif
COMMIT;
SQL
then
  printf '%s\n' 'PostgreSQL role provisioning failed. Correct the configuration or inspect the existing volume, then restart.' >&2
fi
}

probe() {
  local role="$1" password="$2" result
  if result="$(PGPASSWORD="${password}" psql -XwqAt \
    "host=postgres hostaddr=127.0.0.1 dbname=claimgrind user=${role} sslmode=verify-full sslrootcert=/etc/claimgrind-postgres-ca.pem channel_binding=require gssencmode=disable connect_timeout=2" \
    -c 'SELECT 1 FROM pg_stat_ssl WHERE pid=pg_backend_pid() AND ssl')"; then
    printf '%s\n' "${result}"
  fi
}

ready() {
  local structure identity runtime_tls auditor_tls listen database
  listen="$(set -e; inspect_control "${listener_query}")"
  [[ "${listen}" == t ]] || refuse 'Waiting for the final PostgreSQL TCP listener.'
  database="$(set -e; inspect_control "${database_query}")"
  [[ "${database}" == t ]] || refuse 'Cannot admit the claimgrind database. Preserve the volume and have the database operator inspect it.'
  structure="$("${socket_psql[@]}" <<'SQL'
WITH claimgrind_roles AS (
    SELECT oid, rolname FROM pg_roles WHERE rolname IN ('claimgrind_owner','claimgrind_admin','claimgrind_runtime','claimgrind_auditor')
)
SELECT d.datdba=to_regrole('claimgrind_owner')
   AND d.encoding=pg_char_to_encoding('UTF8') AND d.datlocprovider='b' AND d.datlocale='C.UTF-8'
   AND current_setting('data_checksums')='on' AND current_setting('ssl')='on'
   -- The owner cannot log in and holds no password; the logins inherit nothing.
   AND (SELECT count(*) FROM pg_authid
        WHERE rolname IN ('claimgrind_owner','claimgrind_admin','claimgrind_runtime','claimgrind_auditor')
          AND NOT (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)
          AND rolcanlogin=(rolname<>'claimgrind_owner')
          AND (rolname<>'claimgrind_owner' OR rolpassword IS NULL)
          AND (rolname='claimgrind_owner' OR NOT rolinherit))=4
   -- No membership in either direction, including a third role granted the owner.
   AND NOT EXISTS(SELECT FROM pg_auth_members m
                  WHERE m.member IN (SELECT oid FROM claimgrind_roles)
                     OR m.roleid IN (SELECT oid FROM claimgrind_roles))
   AND NOT EXISTS(SELECT FROM pg_parameter_acl p CROSS JOIN LATERAL aclexplode(p.paracl) a
                  WHERE a.grantee IN (SELECT oid FROM claimgrind_roles))
   -- Only the owner owns objects; the logins own nothing in any database.
   AND NOT EXISTS(SELECT FROM pg_shdepend
                  WHERE deptype='o' AND refobjid IN (SELECT oid FROM claimgrind_roles WHERE rolname<>'claimgrind_owner'))
   AND NOT EXISTS(SELECT FROM aclexplode(d.datacl)
                  WHERE grantee<>d.datdba
                    AND NOT ((grantee IN (to_regrole('claimgrind_runtime'),to_regrole('claimgrind_auditor')) AND privilege_type='CONNECT')
                          OR (grantee=to_regrole('claimgrind_admin') AND privilege_type IN ('CONNECT','TEMPORARY'))))
   AND NOT EXISTS(SELECT FROM aclexplode(d.datacl) WHERE grantee<>d.datdba AND is_grantable)
   AND (SELECT count(*) FROM aclexplode(d.datacl)
        WHERE (grantee IN (to_regrole('claimgrind_runtime'),to_regrole('claimgrind_auditor')) AND privilege_type='CONNECT')
           OR (grantee=to_regrole('claimgrind_admin') AND privilege_type='CONNECT'))=3
   AND NOT coalesce(has_schema_privilege(to_regrole('claimgrind_runtime'),'public','CREATE'),true)
   AND NOT coalesce(has_schema_privilege(to_regrole('claimgrind_admin'),'public','CREATE'),true)
   AND NOT coalesce(has_schema_privilege(to_regrole('claimgrind_auditor'),'public','CREATE'),true)
   AND NOT EXISTS(SELECT FROM pg_namespace n CROSS JOIN LATERAL aclexplode(n.nspacl) a
                  WHERE n.nspname='public' AND a.grantee=0 AND a.privilege_type='CREATE')
   -- The provisioned schema belongs to the owner and records the baseline it was built from.
   AND EXISTS(SELECT FROM pg_namespace WHERE nspname='claimgrind' AND nspowner=d.datdba)
   AND to_regclass('claimgrind.baseline_identity') IS NOT NULL
FROM pg_database d WHERE d.datname=current_database();
SQL
)" || refuse 'Cannot inspect PostgreSQL provisioning.'
  [[ "${structure}" == t ]] || refuse 'PostgreSQL provisioning is incomplete or has drifted. Have the database operator inspect the existing volume.'
  identity="$("${socket_psql[@]}" -c 'SELECT count(*) FROM claimgrind.baseline_identity')" ||
    refuse 'Cannot inspect the provisioned ClaimGrind schema.'
  [[ "${identity}" == 1 ]] || refuse 'The ClaimGrind schema has no recorded baseline. Have the database operator inspect the existing volume.'
  runtime_tls="$(set -e; probe claimgrind_runtime "${runtime_password}")"
  [[ "${runtime_tls}" == 1 ]] ||
    refuse 'The provisioned runtime TLS credentials do not match. Check the password file and PostgreSQL certificate.'
  auditor_tls="$(set -e; probe claimgrind_auditor "${auditor_password}")"
  [[ "${auditor_tls}" == 1 ]] ||
    refuse 'The provisioned auditor TLS credentials do not match. Check the password file and PostgreSQL certificate.'
}

start() {
  validate_tls
  /usr/local/bin/docker-entrypoint.sh "$@" &
  local postgres_pid=$!
  trap 'stop_postgres; exit 0' TERM INT

  local listen database
  listen="$(set -e; inspect_control "${listener_query}")"
  while [[ "${listen}" != t ]]; do
    if [[ ! -d "/proc/${postgres_pid}" ]]; then
      wait "${postgres_pid}"
      return 1
    fi
    sleep 1
    listen="$(set -e; inspect_control "${listener_query}")"
  done

  database="$(set -e; inspect_control "${database_query}")"
  if [[ "${database}" != t ]]; then
    stop_postgres
    if [[ "${database}" == f ]]; then
      refuse 'PostgreSQL cluster has no claimgrind database. Startup stopped. Preserve the volume and have the database operator inspect or restore it.'
    fi
    refuse 'Cannot inspect the PostgreSQL database inventory. Startup stopped. Preserve the volume and have the database operator inspect it.'
  fi

  printf '%s\n' 'PostgreSQL final listener is available. Checking role provisioning.'
  provision
  wait "${postgres_pid}"
}

stop_postgres() {
  # The server runs as this script's own user, so no capability is needed to signal it.
  kill -TERM "${postgres_pid}" 2>/dev/null || true
  wait "${postgres_pid}" || true
}

preflight
mode="${1:-}"
shift
case "${mode}" in
  start) start "$@" ;;
  ready) ready ;;
  *) refuse 'Expected PostgreSQL start or ready mode.' ;;
esac
