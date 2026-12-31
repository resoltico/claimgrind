#!/usr/bin/env bash
# On the evaluation stack as delivered: its provider alone knows where to report a sign-out.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

node "${build_source}/web/e2e/provider-sign-out-smoke.mjs" "${config}" "${identity_origin}" "${web_origin}"
passed 'A sign-out at the provider ends that browser alone, also after an approval; signing out all devices on the account page of the imported owner ends every one.'
