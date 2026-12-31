#!/usr/bin/env bash
# The production template serves; the owner signs in for the first time, which replaces the password and
# enrols an authenticator app, and reaches the lazily loaded pages and the viewer.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

curl --fail --silent --show-error --max-time 15 --cacert "${config}/ca.pem" "${web_origin}/health/ready"
"${production[@]}" exec -T writer dotnet claimgrind-server.dll probe recovery
node "${build_source}/web/e2e/production-image-smoke.mjs" "${web_origin}" "${config}/owner-login.password"
passed 'Production template boot, session handshake, lazy entry and viewer checks passed.'
