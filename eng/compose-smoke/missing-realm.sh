# shellcheck shell=bash
# require_missing_realm CONTAINER: the identity service's health check says that the realm is missing.
require_missing_realm() {
  local answers
  answers="$(docker inspect --format '{{range .State.Health.Log}}{{println .Output}}{{end}}' "$1")"
  grep -Fq 'The identity database holds no claimgrind realm.' <<<"${answers}" ||
    fail 'The identity service did not name the missing realm.'
}
