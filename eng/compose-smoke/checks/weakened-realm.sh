#!/usr/bin/env bash
# A reset refuses a realm that an operator weakened. The realm is as declared again at the end.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

node "${build_source}/web/e2e/changed-realm-smoke.mjs" "${config}" "${identity_origin}" "${web_origin}"
passed 'A reset refuses a realm that an operator weakened and changes nothing; the checks of a new realm see one that lets a password alone in, and ClaimGrind refuses that password.'
