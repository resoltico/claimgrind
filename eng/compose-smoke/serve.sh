#!/usr/bin/env bash
# Puts the evaluation stack or the production template behind the one Web port. The production template
# uses the evaluation stack's identity provider and witness and has a register of its own. Both are on the
# network that reaches them only while the template serves, so the evaluation stack keeps its own networks.
# Usage: bash serve.sh STACK evaluation|production
# shellcheck source=eng/compose-smoke/stack.sh
source "$(dirname "${BASH_SOURCE[0]}")/stack.sh"

dependencies="${evaluation_project}-qualification-dependencies"

# lend SERVICE ALIAS: puts a service of the evaluation stack on the production template's network.
lend() {
  local container
  container="$("${evaluation[@]}" ps --quiet "$1")"
  take_back "$1"
  docker network connect --alias "$2" "${dependencies}" "${container}"
}

take_back() {
  local container network joined
  container="$("${evaluation[@]}" ps --quiet "$1")"
  network="$(docker network inspect --format '{{.Id}}' "${dependencies}")"
  joined="$(networks_of "${container}")"
  if grep -Fqx "${network}" <<<"${joined}"; then
    docker network disconnect "${dependencies}" "${container}"
  fi
}

create_production() {
  local subject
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
    docker network inspect "${dependencies}" >/dev/null 2>&1 || docker network create "${dependencies}" >/dev/null
    lend witness witness
    lend identity identity.localhost
    [[ -e "${stack}/production-initialized" ]] || create_production
    "${production[@]}" up --wait --wait-timeout 180 -d web
    ;;
  evaluation)
    "${production[@]}" stop web writer
    take_back witness
    take_back identity
    start_evaluation
    ;;
  *) fail 'Choose the evaluation stack or the production template.' ;;
esac
