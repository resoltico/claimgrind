#!/usr/bin/env bash
# A paused register keeps neither the writer nor the front from starting, and readiness names it.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"
# shellcheck source=eng/compose-smoke/readiness.sh
source "$(dirname "${BASH_SOURCE[0]}")/../readiness.sh"
# shellcheck source=eng/compose-smoke/maintenance.sh
source "$(dirname "${BASH_SOURCE[0]}")/../maintenance.sh"

pause_id=00000000-0000-0000-0000-000000000002
refusal=0
generation="$(pause_generation)"
lines="$("${evaluation[@]}" logs writer 2>&1 | wc -l)"
"${administration[@]}" maintenance acquire "${generation}" "${pause_id}"
"${evaluation[@]}" restart writer web
wait_for_writer
await_writer_reasons '"REGISTER_PAUSED"'
started="$(writer_probe started)"
[[ "${started}" == '{"ready":true,"reasons":[]}' ]] ||
  fail "The writer of a paused register did not report that it started: ${started}"
# Another user is refused by the 0700 directory, and by the socket's own peer check behind it.
front_uid="$(setting CLAIMGRIND_FRONT_UID)"
gid="$(setting CLAIMGRIND_GID)"
# The probe exits 3 when it ran and had no answer from the socket.
"${evaluation[@]}" exec -T --user "${front_uid}:${gid}" writer \
  dotnet claimgrind-server.dll probe ready >"${work}/other-user-probe.out" 2>&1 || refusal=$?
if [[ "${refusal}" != 3 ]]; then
  printf 'The writer'"'"'s private health socket must refuse another user (probe exit %s).\n' "${refusal}" >&2
  exit 1
fi
if grep -Fq '"ready"' "${work}/other-user-probe.out"; then
  printf 'Another user read the writer'"'"'s private health answer.\n' >&2
  exit 1
fi
for _ in $(seq 1 30); do
  readiness="$(public_readiness)"
  [[ "${readiness}" == '503 empty' ]] && break
  sleep 2
done
[[ "${readiness}" == '503 empty' ]] ||
  fail "The front of a paused register answered ${readiness}, not 503 without a body."
"${evaluation[@]}" logs writer 2>&1 | tail -n "+$((lines + 1))" >"${work}/paused-writer.log"
grep -Fq '"event":"READINESS_CHANGED","ready":false,"reasons":["REGISTER_PAUSED"]' "${work}/paused-writer.log"
"${administration[@]}" maintenance resume "$((generation + 1))" "${pause_id}"
await_writer_reasons ''
wait_for_web
passed 'A paused register restarted with its writer and front, and readiness named the pause.'
