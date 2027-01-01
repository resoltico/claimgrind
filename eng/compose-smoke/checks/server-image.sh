#!/usr/bin/env bash
# The built server image keeps its runtime contract, as eng/check-server-image.sh describes it.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

bash "${root}/eng/check-server-image.sh" "${evaluation_project}-runtime"
passed 'The server image keeps its runtime contract.'
