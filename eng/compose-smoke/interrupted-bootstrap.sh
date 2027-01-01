#!/usr/bin/env bash
# Part of set-up that also checks: PostgreSQL refuses invalid provisioning before it creates a cluster,
# and an interrupted first start is neither guessed at nor lost. The evaluation stack then lives on the
# database that was interrupted here.
# Usage: bash interrupted-bootstrap.sh STACK evaluation|production
# shellcheck source=eng/compose-smoke/stack.sh
source "$(dirname "${BASH_SOURCE[0]}")/stack.sh"
case "${2:-}" in
  evaluation) compose=("${evaluation[@]}") ;;
  production) compose=("${production_database[@]}") ;;
  *) fail 'Choose the evaluation or the production database.' ;;
esac

# Keep negative controls inside the disposable configuration and Compose projects.
database_secret() {
  docker run --rm --network none --user 0 --read-only \
    --mount "type=bind,source=${config},target=/fixture" \
    --entrypoint /bin/bash "${postgres_image}" -euc '
      cd /fixture/postgres
      case "$1" in
        invalidate)
          cp -p runtime.password runtime.password.witness
          printf invalid >runtime.password
          ;;
        correct) cat runtime.password.witness >runtime.password; rm runtime.password.witness ;;
        malformed-cert)
          cp -p server.pem server.pem.witness
          printf "not a PEM certificate\n" >server.pem
          ;;
        wrong-host)
          cp -p server.pem server.pem.witness
          cp -p server.key server.key.witness
          cp -p ../witness/server.pem server.pem
          cp -p ../witness/server.key server.key
          ;;
        wrong-trust)
          cp -p server.pem server.pem.witness
          openssl req -x509 -key server.key -subj /CN=postgres -addext subjectAltName=DNS:postgres \
            -addext extendedKeyUsage=serverAuth -days 1 >server.pem
          ;;
        restore-cert) cat server.pem.witness >server.pem; rm server.pem.witness ;;
        restore-pair) cat server.pem.witness >server.pem; cat server.key.witness >server.key; rm server.pem.witness server.key.witness ;;
        mismatched-key)
          cp -p server.key server.key.witness
          openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 2>/dev/null >server.key
          ;;
        restore-key) cat server.key.witness >server.key; rm server.key.witness ;;
        open-key) chmod 0644 server.key ;;
        secure-key) chmod 0600 server.key ;;
      esac
    ' witness "$1"
}

wait_postgres() {
  local expected="$1" cid="$2" diagnostic="${3:-must contain 64 lowercase hexadecimal characters}" state output
  for _ in $(seq 1 45); do
    state="$(docker inspect --format '{{.State.Health.Status}}' "${cid}")"
    # Health status and recorded probe output can outlive a docker restart. Require
    # a live socket and run the role witness against this listener before trusting it.
    if docker exec "${cid}" pg_isready -q -h /var/run/postgresql -U postgres -d claimgrind; then
      if output="$(docker exec "${cid}" /bin/bash /etc/claimgrind-postgres-roles.sh ready 2>&1)"; then
        if [[ "${expected}" == refused ]]; then
          echo 'Invalid provisioning was announced as healthy.' >&2
          return 1
        fi
        if [[ "${state}" == healthy ]]; then
          return 0
        fi
      elif [[ "${expected}" == refused && "${output}" == *"${diagnostic}"* ]]; then
        return 0
      fi
    fi
    sleep 2
  done
  docker logs --tail 25 "${cid}" >&2
  docker inspect --format '{{json .State.Health}}' "${cid}" >&2
  return 1
}

require_boot_refusal() {
  local cid="$1" diagnostic="$2" output
  for _ in $(seq 1 25); do
    output="$(docker logs "${cid}" 2>&1)"
    if [[ "${output}" == *"${diagnostic}"* ]]; then
      return 0
    fi
    sleep 1
  done
  docker logs --tail 25 "${cid}" >&2
  return 1
}

verify_preflight() {
  local fault="$1" correct="$2" diagnostic="$3"
  local cid
  database_secret "${fault}"
  "${compose[@]}" up --detach postgres
  cid="$("${compose[@]}" ps --all --quiet postgres)"
  require_boot_refusal "${cid}" "${diagnostic}"
  "${compose[@]}" stop postgres
  "${compose[@]}" run --rm --no-deps -T --entrypoint /bin/bash postgres -ec "test ! -e \"\$PGDATA/PG_VERSION\""
  database_secret "${correct}"
}

wait_for_control_database() {
  local listening
  for _ in $(seq 1 45); do
    listening="$("${compose[@]}" exec -T postgres psql -XwqAt -U postgres -d postgres \
      -c "SELECT current_setting('listen_addresses') <> ''" 2>/dev/null || true)"
    if [[ "${listening}" == t ]]; then
      return 0
    fi
    sleep 1
  done
  printf 'The PostgreSQL control database did not start listening.\n' >&2
  "${compose[@]}" logs --tail 25 postgres >&2 || true
  return 1
}

verify_preflight invalidate correct 'must contain 64 lowercase hexadecimal characters'
verify_preflight malformed-cert restore-cert 'TLS server certificate is not a valid PEM'
verify_preflight mismatched-key restore-key 'TLS private key does not match'
verify_preflight wrong-host restore-pair 'TLS certificate does not validate for postgres'
verify_preflight wrong-trust restore-cert 'TLS certificate does not validate for postgres'
verify_preflight open-key secure-key 'TLS key must have owner-only permissions'
echo 'Invalid password, PEM, key pairing, hostname, trust and key mode all left PG_VERSION absent.'

# Start the pinned upstream entrypoint alone to leave an initialized volume without app roles.
interrupted="${stack}/interrupted.yaml"
cat >"${interrupted}" <<'YAML'
services:
  postgres:
    entrypoint: [/usr/local/bin/docker-entrypoint.sh]
    environment:
      POSTGRES_DB: postgres
YAML
"${compose[@]}" -f "${interrupted}" up --detach --force-recreate postgres
wait_for_control_database
owner="$("${compose[@]}" exec -T postgres psql -XwqAt -U postgres -d postgres \
  -c "SELECT EXISTS(SELECT FROM pg_database WHERE datname='claimgrind'), (SELECT count(*) FROM pg_roles WHERE rolname LIKE 'claimgrind_%')")"
[[ "${owner}" == 'f|0' ]] ||
  fail "The interrupted cluster was not pristine: ${owner}"
cluster="$("${compose[@]}" exec -T postgres psql -XwqAt -U postgres -d postgres \
  -c 'SELECT system_identifier FROM pg_control_system()')"

"${compose[@]}" stop postgres
"${compose[@]}" up --detach --force-recreate postgres
cid="$("${compose[@]}" ps --all --quiet postgres)"
require_boot_refusal "${cid}" 'no claimgrind database. Startup stopped'
"${compose[@]}" stop postgres

# Only this fixture's operator completes the pristine database creation. The runtime
# wrapper never guesses whether a cluster lacking the database contained real data.
"${compose[@]}" -f "${interrupted}" up --detach --force-recreate postgres
wait_for_control_database
stored="$("${compose[@]}" exec -T postgres psql -XwqAt -U postgres -d postgres \
  -c "SELECT system_identifier, EXISTS(SELECT FROM pg_database WHERE datname='claimgrind'), (SELECT count(*) FROM pg_roles WHERE rolname LIKE 'claimgrind_%') FROM pg_control_system()")"
[[ "${stored}" == "${cluster}|f|0" ]] ||
  fail "The refused start changed the cluster: ${stored}"
"${compose[@]}" exec -T postgres psql -XwqAt -U postgres -d postgres -c 'CREATE DATABASE claimgrind TEMPLATE template0'
"${compose[@]}" stop postgres
"${compose[@]}" up --detach --force-recreate postgres
cid="$("${compose[@]}" ps --quiet postgres)"
wait_postgres healthy "${cid}"
stored="$("${compose[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
  -c 'SELECT system_identifier FROM pg_control_system()')"
[[ "${stored}" == "${cluster}" ]] ||
  fail "The provisioned cluster is another one: ${stored}"
echo 'Startup refused before database creation without mutating the cluster, then provisioned the same volume after operator creation.'

# An initialized cluster with a partial or drifted grant remains preserved and unhealthy.
"${compose[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
  -c 'CREATE TABLE public.compose_witness(i integer); INSERT INTO public.compose_witness VALUES (7);'
"${compose[@]}" restart postgres
wait_postgres healthy "${cid}"
stored="$("${compose[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
  -c 'SELECT i FROM public.compose_witness; DROP TABLE public.compose_witness;')"
[[ "${stored}" == 7 ]] ||
  fail "A restart lost a stored row: ${stored}"

"${compose[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
  -c 'ALTER ROLE claimgrind_runtime CREATEDB'
"${compose[@]}" restart postgres
wait_postgres refused "${cid}" 'the database operator inspect the existing volume'
stored="$("${compose[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
  -c "SELECT rolcreatedb FROM pg_roles WHERE rolname='claimgrind_runtime'")"
[[ "${stored}" == t ]] ||
  fail "Startup changed a drifted grant: ${stored}"
"${compose[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
  -c 'ALTER ROLE claimgrind_runtime NOCREATEDB'
wait_postgres healthy "${cid}"
echo 'PostgreSQL resumed an interrupted pristine bootstrap and preserved provisioned state on restart.'
