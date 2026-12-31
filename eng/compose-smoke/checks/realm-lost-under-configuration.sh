#!/usr/bin/env bash
# A new identity service on an empty database, under a configuration whose realm file was consumed, must
# not report healthy, and must say why.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"
# shellcheck source=eng/compose-smoke/missing-realm.sh
source "$(dirname "${BASH_SOURCE[0]}")/../missing-realm.sh"

"${evaluation[@]}" rm --stop --force identity identity-db >/dev/null
docker volume rm "${evaluation_project}_identity-data" >/dev/null
if "${evaluation[@]}" up --detach --wait --wait-timeout 300 identity >"${work}/lost-realm.log" 2>&1; then
  fail 'An identity database without the realm reported healthy.'
fi
identity="$("${evaluation[@]}" ps --all --quiet identity)"
status="$(docker inspect --format '{{.State.Health.Status}}' "${identity}")"
[[ "${status}" == unhealthy ]] || fail "The identity service without its realm was ${status}, not unhealthy."
require_missing_realm "${identity}"
passed 'An identity database lost under a kept configuration stays unhealthy and names the missing realm.'
