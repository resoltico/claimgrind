#!/usr/bin/env bash
# `down` and then `up` keep the installation, which a repeated initialization skips.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

"${evaluation[@]}" down --timeout 20
start_evaluation
restarted="$(set -e; initialize INITIALIZATION_SKIPPED)"
installation="$(cat "${stack}/installation")"
[[ "${restarted}" == "${installation}" ]] || fail 'The restarted stack holds another installation.'
passed 'The installation survived down and up.'
