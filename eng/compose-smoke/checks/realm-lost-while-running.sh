#!/usr/bin/env bash
# The realm file was consumed by the first import. An identity database that loses the realm must keep
# the running identity service, and so the writer and the front, from reporting healthy, and say why.
# A restart keeps the container: the realm marker must not outlive the start that wrote it.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"
# shellcheck source=eng/compose-smoke/missing-realm.sh
source "$(dirname "${BASH_SOURCE[0]}")/../missing-realm.sh"

identity="$("${evaluation[@]}" ps --quiet identity)"
docker exec "${identity}" test -e /tmp/claimgrind-realm-present
"${evaluation[@]}" rm --stop --force identity-db >/dev/null
docker volume rm "${evaluation_project}_identity-data" >/dev/null
"${evaluation[@]}" up --detach --wait --wait-timeout 300 identity-db >/dev/null
docker restart "${identity}" >/dev/null
status=starting
for _ in $(seq 1 150); do
  status="$(docker inspect --format '{{.State.Health.Status}}' "${identity}")"
  [[ "${status}" == starting ]] || break
  sleep 2
done
[[ "${status}" == unhealthy ]] ||
  fail "A restarted identity service without its realm was ${status}, not unhealthy."
require_missing_realm "${identity}"
passed 'An identity service restarted after its database lost the realm stays unhealthy and names it.'
