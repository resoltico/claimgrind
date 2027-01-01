#!/usr/bin/env bash
# The image's server processes refuse to run as root before reading any configuration.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

for command in serve serve-writer; do
  status=0
  docker run --rm --pull never --network none --read-only --user 0 \
    "${evaluation_project}-runtime:latest" "${command}" >/dev/null 2>"${work}/privileged.err" || status=$?
  if [[ "${status}" != 78 ]] || ! grep -Fq '"code":"PRIVILEGED_PROCESS"' "${work}/privileged.err"; then
    printf '%s must refuse to run as root.\n' "${command}" >&2
    exit 1
  fi
done
passed 'serve and serve-writer refused to run as root.'
