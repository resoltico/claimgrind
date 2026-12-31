#!/usr/bin/env bash
# The front runs as its own user with no storage login, key, key ring or identity secret.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

web="$("${evaluation[@]}" ps --quiet web)"
front_uid="$(setting CLAIMGRIND_FRONT_UID)"
web_user="$(docker inspect --format '{{.Config.User}}' "${web}")"
[[ "${web_user}" == "${front_uid}:"* ]] ||
  fail "The Web front runs as ${web_user}, not as its own user."
settings="$(docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "${web}")"
if grep -E '^CLAIMGRIND_(CONNECTION|WITNESS_CONNECTION|DATA_KEY|LEDGER_KEY|OIDC_CLIENT_SECRET|OIDC_WEB_APPROVAL_CLIENT_SECRET|DIGEST_SMTP_CREDENTIALS)_FILE=|^CLAIMGRIND_WEB_KEY_RING_DIRECTORY=' <<<"${settings}"; then
  printf 'The Web front was given a secret setting.\n' >&2
  exit 1
fi
mounts="$(docker inspect --format '{{range .Mounts}}{{println .Destination}}{{end}}' "${web}")"
if grep -Ev '^(/etc/claimgrind/front|/run/claimgrind-writer|/tmp)?$' <<<"${mounts}"; then
  printf 'The Web front mounts more than its certificate and the writer socket.\n' >&2
  exit 1
fi
passed 'The Web front runs as its own user with only its certificate and the writer socket.'
