#!/usr/bin/env bash
# PostgreSQL runs this once, before the identity database accepts TCP connections.
set -euo pipefail
password="$(< /etc/claimgrind-identity-db/keycloak.password)"
[[ "${password}" =~ ^[a-f0-9]{64}$ ]] || exit 1
psql -Xwq --set ON_ERROR_STOP=1 --username postgres --dbname postgres <<SQL
CREATE ROLE keycloak LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD '${password}';
CREATE DATABASE keycloak OWNER keycloak;
REVOKE ALL ON DATABASE keycloak FROM PUBLIC;
GRANT CONNECT, TEMPORARY ON DATABASE keycloak TO keycloak;
SQL
