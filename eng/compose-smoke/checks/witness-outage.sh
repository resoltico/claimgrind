#!/usr/bin/env bash
# The writer serves through a witness outage and says so, but does not start without its witness.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"
# shellcheck source=eng/compose-smoke/readiness.sh
source "$(dirname "${BASH_SOURCE[0]}")/../readiness.sh"

"${evaluation[@]}" stop witness
await_writer_reasons '"WITNESS_UNAVAILABLE"'
health="$(writer_health)"
[[ "${health}" == healthy ]] ||
  fail "The writer was ${health} without its witness, not healthy."
started="$(writer_probe started)"
[[ "${started}" == '{"ready":true,"reasons":[]}' ]] ||
  fail "The writer did not report that it started: ${started}"
answer="$(public_readiness)"
[[ "${answer}" == '503 empty' ]] ||
  fail "Readiness without the witness was ${answer}, not 503 without a body."
# The front restarts during the outage, because its writer stays started.
"${evaluation[@]}" restart web
for _ in $(seq 1 30); do
  status="$(curl --silent --max-time 12 --cacert "${config}/ca.pem" --output /dev/null \
    --write-out '%{http_code}' "${web_origin}/health/live" || true)"
  [[ "${status}" == 200 ]] && break
  sleep 2
done
[[ "${status}" == 200 ]] ||
  fail "The front restarted without the witness answered ${status}, not 200."
# A writer started without its witness does not start, and says why. The log window opens after
# the old writer has stopped, since it reports STOPPING as it goes.
# Docker starts the same container, as `restart` does, without waiting on the stopped witness.
writer="$("${evaluation[@]}" ps --quiet writer)"
"${evaluation[@]}" stop writer
sleep 1
since="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
sleep 1
docker start "${writer}" >/dev/null
for _ in $(seq 1 30); do
  "${evaluation[@]}" logs --since "${since}" writer >"${work}/witness-start.log" 2>&1 || true
  grep -Fq '"dependency":"Witness"' "${work}/witness-start.log" \
    && grep -Fq 'STARTUP_FAILURE' "${work}/witness-start.log" && break
  sleep 2
done
if ! grep -Fq '"dependency":"Witness"' "${work}/witness-start.log" \
    || ! grep -Fq 'STARTUP_FAILURE' "${work}/witness-start.log"; then
  printf 'A writer without its witness did not report a witness startup failure. Its log:\n' >&2
  tail -n 40 "${work}/witness-start.log" >&2
  exit 1
fi
status="$(writer_health)"
if [[ "${status}" == healthy ]]; then
  printf 'A writer without its witness was healthy.\n' >&2
  exit 1
fi
if grep -Fq '"event":"READINESS_CHANGED"' "${work}/witness-start.log"; then
  printf 'A writer without its witness reported readiness. Its log:\n' >&2
  tail -n 40 "${work}/witness-start.log" >&2
  exit 1
fi
"${evaluation[@]}" start witness
wait_for_writer
await_writer_reasons ''
wait_for_web
passed 'The writer served through a witness outage, and would not start without its witness.'
