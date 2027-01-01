#!/usr/bin/env bash
# Administration, which presents its client certificates, reads and verifies the register, pauses it,
# rebuilds its projections against a checkpoint and resumes it.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"
# shellcheck source=eng/compose-smoke/maintenance.sh
source "$(dirname "${BASH_SOURCE[0]}")/../maintenance.sh"

pause_id=00000000-0000-0000-0000-000000000001
checkpoint=/etc/claimgrind/smoke-checkpoint.json
generation="$(pause_generation)"
"${administration[@]}" status
(umask 077; "${administration[@]}" head >"${config}/administration/smoke-checkpoint.json")
"${administration[@]}" verify --checkpoint "${checkpoint}"
"${administration[@]}" maintenance acquire "${generation}" "${pause_id}"
"${administration[@]}" rebuild --checkpoint "${checkpoint}" --pause-generation "$((generation + 1))" --pause-id "${pause_id}"
"${administration[@]}" maintenance resume "$((generation + 1))" "${pause_id}"
passed 'Administration verified the register and rebuilt it during a pause.'
