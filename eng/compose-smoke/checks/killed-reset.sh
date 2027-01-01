#!/usr/bin/env bash
# A killed reset leaves its administration client in the provider. The next one removes it and finishes.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

setup_clients() {
  identity_database "SELECT count(*) FROM client WHERE client_id LIKE 'claimgrind-setup-%'"
}

reset=(node "${build_source}/deployment/reset-sign-in.mjs" "${config}" interrupted --create)
log="${work}/killed-reset.log"
left=0
status=0
"${reset[@]}" >"${log}" 2>&1 &
killed=$!
for _ in $(seq 1 300); do
  left="$(setup_clients)"
  [[ "${left}" == 0 ]] || break
  sleep 0.1
done
kill -KILL "${killed}"
wait "${killed}" || status=$?
left="$(setup_clients)"
if [[ "${status}" == 0 || "${left}" != 1 ]]; then
  printf 'The killed reset exited %s and left %s administration clients, not one.\n' "${status}" "${left}" >&2
  exit 1
fi
"${reset[@]}" >"${log}" 2>&1 || { cat "${log}" >&2; exit 1; }
left="$(setup_clients)"
if [[ "${left}" != 0 ]] || ! grep -Fq ', which an interrupted run left.' "${log}"; then
  printf 'The next reset left %s administration clients.\n' "${left}" >&2
  cat "${log}" >&2
  exit 1
fi
passed 'The reset after a killed one finishes and removes its administration client.'
