#!/usr/bin/env bash
# The image leaves out device sign-in. Its page is then unknown and the other address answers
# without content; with it, both show the page that asks for the other device's code.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

realm="${identity_origin}/realms/claimgrind"
for address in "200 " "404 /device" "204 /protocol/openid-connect/auth/device"; do
  expected="${address%% *}"
  status="$(curl --silent --output /dev/null --write-out '%{http_code}' --max-time 15 \
    --cacert "${config}/ca.pem" "${realm}${address#* }")"
  if [[ "${status}" != "${expected}" ]]; then
    printf 'The provider answered %s for %s, not %s.\n' "${status}" "${realm}${address#* }" "${expected}" >&2
    exit 1
  fi
done
passed 'The provider has no address for signing in another device.'
