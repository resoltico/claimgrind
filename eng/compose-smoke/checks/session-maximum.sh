#!/usr/bin/env bash
# A new realm ends a session at the provider after eight hours.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

session_maximum="$(identity_database "SELECT sso_max_lifespan FROM realm WHERE name='claimgrind'")"
[[ "${session_maximum}" == 28800 ]] ||
  fail "A new realm has a session maximum of ${session_maximum} seconds, not 28800."
passed 'A new realm has a session maximum of eight hours.'
