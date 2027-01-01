#!/usr/bin/env bash
# While one host holds slow requests and sends hundreds more, the front refuses the surplus and drops
# the held ones for their data rate, and another client keeps being answered.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

# GET /api/session without a contract header: the route's own answer, after the client share.
session_answer() {
  curl --silent --output "$1" --write-out '%{http_code}' --max-time 5 \
    --cacert "${config}/ca.pem" "${web_origin}/api/session" || true
}

statuses=()
index=0
installation="$(cat "${stack}/installation")"
contract='{"hostFailure":{"code":"CONTRACT_MISMATCH","phase":"NOT_STARTED"}}'
status="$(session_answer "${work}/session-baseline.json")"
body="$(cat "${work}/session-baseline.json")"
if [[ "${status}" != 409 || "${body}" != "${contract}" ]]; then
  printf 'Without load, GET /api/session must answer 409 %s.\n' "${contract}" >&2
  exit 1
fi
web="$("${evaluation[@]}" ps --quiet web)"
network="$(networks_of "${web}" | head -n 1)"
cp "${config}/ca.pem" "${work}/slow-ca.pem"
chmod 0644 "${work}/slow-ca.pem"
# The secret and the token stay out of every argument list.
token="$(curl --fail --silent --show-error --max-time 15 --cacert "${config}/ca.pem" \
  --data-urlencode grant_type=client_credentials --data-urlencode client_id=claimgrind-service \
  --data-urlencode "client_secret@${config}/service-client.secret" \
  "${identity_origin}/realms/claimgrind/protocol/openid-connect/token" |
  python3 -I -c 'import json, sys; print(json.load(sys.stdin)["access_token"])')"
identity="$(sed -nE 's/^export const consumerContractIdentity = "([0-9a-f]{64})".*$/\1/p' "${root}/contracts/client.ts")"
printf '%s\n' "${token}" "${identity}" "${installation}" |
  docker run --rm --interactive --network "${network}" --read-only --user 65534 --cap-drop ALL \
  --mount "type=bind,source=${root}/eng/compose-smoke/slow-clients.py,target=/probe/slow-clients.py,readonly" \
  --mount "type=bind,source=${work}/slow-ca.pem,target=/probe/ca.pem,readonly" \
  "${probe_image}" python3 -I /probe/slow-clients.py web "${web_port}" /probe/ca.pem "claimgrind.localhost:${web_port}" 300 30 \
  >"${work}/slow-clients.json" 2>"${work}/slow-clients.err" &
attack=$!
sleep 8
for index in $(seq 1 10); do
  statuses+=("$(session_answer "${work}/session-${index}.json")")
  sleep 2
done
wait "${attack}"
summary="$(cat "${work}/slow-clients.json")"
index=0
for status in "${statuses[@]}"; do
  index=$((index + 1))
  body="$(cat "${work}/session-${index}.json")"
  if [[ "${status}" != 409 || "${body}" != "${contract}" ]]; then
    printf 'Another client got %s, not the unloaded answer, while one host held slow requests: %s; %s\n' \
      "${status}" "${statuses[*]}" "${summary}" >&2
    exit 1
  fi
done
# mostUnanswered counts requests admitted and held. The writer's limit per account applies before the
# front's share per client, which ClientAdmissionTests covers.
if ! python3 -I -c 'import json,sys; c=json.loads(sys.argv[1]); sys.exit(0 if c["refused"] > 0 and c["closed"] > 0 and c["other"] == 0 and 0 < c["mostUnanswered"] <= 32 else 1)' "${summary}"; then
  printf 'The front must hold few requests of the slow host, refuse and drop others, and answer it nothing else: %s\n' "${summary}" >&2
  exit 1
fi
passed "Another client was answered (${statuses[*]}) while one host held slow requests: ${summary}"
