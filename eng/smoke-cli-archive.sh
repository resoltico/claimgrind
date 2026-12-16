#!/bin/sh
# Run an extracted CLI release's native host for offline discovery in a runtime-only environment.
# POSIX sh: the runtime-only images have no bash or SDK.
set -eu
cli="${1:?Usage: sh eng/smoke-cli-archive.sh PATH/TO/claimgrind}"
output="$(mktemp)"
trap 'rm -f "${output}"' EXIT

expect() {
  if ! grep -Fq -- "$1" "${output}"; then
    printf 'Expected %s in the output of the released CLI.\n' "$1" >&2
    cat "${output}" >&2
    exit 1
  fi
}

"${cli}" version --json > "${output}"
expect '"product":"ClaimGrind"'
"${cli}" help case open > "${output}"
expect 'claimgrind case open'
"${cli}" schema operation.execute request > "${output}"
expect '"operationId"'
"${cli}" people list --dry-run --text=-h > "${output}"
expect '"endpoint":"people.list"'
if "${cli}" case get --dry-run -- --help > "${output}" 2>&1; then
  echo 'The released CLI accepted an invalid case reference.' >&2
  exit 1
fi
expect 'Invalid value --help for CASE-REFERENCE.'
platform="$(uname -srm)"
printf 'Released CLI offline discovery passed on %s.\n' "${platform}"
