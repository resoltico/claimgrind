#!/usr/bin/env bash
# An approval counts only with a second factor and for its own request. The writer names why it refused
# each; it holds the second line for a minute.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

log="${work}/approvals.log"
lines="$("${production[@]}" logs --no-log-prefix writer 2>&1 | wc -l)"
node "${build_source}/web/e2e/approval-smoke.mjs" "${config}" "${identity_origin}" "${web_origin}"
for _ in $(seq 1 45); do
  "${production[@]}" logs --no-log-prefix writer 2>&1 | tail -n "+$((lines + 1))" | grep -F '"APPROVAL_REFUSED"' >"${log}" || true
  ! grep -Fq '"SECOND_FACTOR_MISSING"' "${log}" || ! grep -Fq '"OTHER_REQUEST"' "${log}" || break
  sleep 2
done
for cause in SECOND_FACTOR_MISSING OTHER_REQUEST; do
  grep -Fq "\"${cause}\"" "${log}" || {
    printf 'The writer refused no approval for %s.\n' "${cause}" >&2
    cat "${log}" >&2
    exit 1
  }
done
passed 'An approval with a one-time code is refused after a sign-in with an authenticator app, and so is one for another request.'
