#!/usr/bin/env bash
# Someone new gets a password and a one-time code from the operator, and registers a passkey.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

node "${build_source}/deployment/reset-sign-in.mjs" "${config}" newcomer --create
sign_in="$(grep -lx 'Username: newcomer' "${config}"/sign-in-*.txt)"
node "${build_source}/web/e2e/second-factor-smoke.mjs" "${identity_origin}" "${web_origin}" "${sign_in}"
passed 'ClaimGrind opens for a passkey and for an authenticator code, in the browser and with a CLI token, and never for a password or a one-time code alone.'
