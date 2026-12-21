#!/usr/bin/env bash
# PostgreSQL runs this once, before the witness database accepts TCP connections.
set -euo pipefail
: "${POSTGRES_USER:?}" "${POSTGRES_DB:?}"
admin_password="$(< /etc/claimgrind-witness/admin.password)"
runtime_password="$(< /etc/claimgrind-witness/runtime.password)"
for password in "${admin_password}" "${runtime_password}"; do
  [[ "${password}" =~ ^[a-f0-9]{64}$ ]] || exit 1
done
psql -Xwq --set ON_ERROR_STOP=1 --username "${POSTGRES_USER}" --dbname "${POSTGRES_DB}" <<SQL
CREATE ROLE claimgrind_witness_owner NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
CREATE ROLE claimgrind_witness_admin LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD '${admin_password}';
CREATE ROLE claimgrind_witness_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD '${runtime_password}';
ALTER DATABASE witness OWNER TO claimgrind_witness_owner;
REVOKE ALL ON DATABASE witness FROM PUBLIC;
GRANT CONNECT ON DATABASE witness TO claimgrind_witness_runtime, claimgrind_witness_admin;
GRANT EXECUTE ON FUNCTION pg_catalog.pg_control_system() TO claimgrind_witness_owner, claimgrind_witness_runtime, claimgrind_witness_admin;
SET ROLE claimgrind_witness_owner;
\i /etc/claimgrind-witness.sql
SQL
