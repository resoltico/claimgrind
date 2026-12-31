#!/usr/bin/env bash
# Puts the evaluation stack or the production template behind the one Web port. The production template
# uses the evaluation stack's identity provider and witness and has a register of its own.
# Usage: bash serve.sh STACK evaluation|production
# shellcheck source=eng/compose-smoke/stack.sh
source "$(dirname "${BASH_SOURCE[0]}")/stack.sh"

create_production() {
  local network="${evaluation_project}-qualification-dependencies" witness identity subject
  docker network create "${network}" >/dev/null
  witness="$("${evaluation[@]}" ps --quiet witness)"
  identity="$("${evaluation[@]}" ps --quiet identity)"
  docker network connect --alias witness "${network}" "${witness}"
  docker network connect --alias identity.localhost "${network}" "${identity}"
  "${production[@]}" up --wait --wait-timeout 120 -d postgres
  subject="$(setting CLAIMGRIND_OWNER_SUBJECT)"
  # This zone observes daylight saving, so initialization reads the image's time-zone data.
  "${production[@]}" --profile administration run --rm administration initialize Europe/Riga \
    --owner-issuer "${identity_origin}/realms/claimgrind" \
    --owner-subject "${subject}" --owner-name 'Synthetic production-template owner' \
    --owner-role CASE_HANDLER --owner-role PAYMENT_RECORDER --owner-role DATA_STEWARD
  touch "${stack}/production-initialized"
}

case "${2:-}" in
  production)
    "${evaluation[@]}" stop web writer
    [[ -e "${stack}/production-initialized" ]] || create_production
    "${production[@]}" up --wait --wait-timeout 180 -d web
    ;;
  evaluation)
    "${production[@]}" stop web writer
    start_evaluation
    ;;
  *) fail 'Choose the evaluation stack or the production template.' ;;
esac
