#!/usr/bin/env bash
# The provider refuses what does not prove the person. Records failed sign-ins for its own time.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

node "${build_source}/web/e2e/refused-factors-smoke.mjs" "${config}" "${identity_origin}"
passed 'The provider refuses used, old and guessed codes, and passkeys that are unverified, from another address, removed or of a disabled account.'
