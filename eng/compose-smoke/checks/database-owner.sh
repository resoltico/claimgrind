#!/usr/bin/env bash
# The ClaimGrind database belongs to a role that cannot log in and has no elevated attribute.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

owner="$("${evaluation[@]}" exec -T postgres psql -XwAt -h /var/run/postgresql -U postgres -d claimgrind \
  -c "SELECT r.rolname, r.rolcanlogin, r.rolsuper, r.rolcreaterole, r.rolreplication, r.rolbypassrls
      FROM pg_catalog.pg_database d JOIN pg_catalog.pg_roles r ON r.oid = d.datdba
      WHERE d.datname = current_database()")"
[[ "${owner}" == 'claimgrind_owner|f|f|f|f|f' ]] ||
  fail "Unexpected ClaimGrind database ownership and role attributes: ${owner}"
passed "Database owner, login and elevated attributes: ${owner}"
