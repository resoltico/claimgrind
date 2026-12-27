#!/usr/bin/env bash
# Builds the Compose evaluation stack from this checkout and proves that a stop and restart keeps the
# installation: the explicit first initialization records it, `down` then `up` keeps it, a repeated
# initialization skips it, and Web becomes healthy again. `up` alone never runs administration.
# Usage: bash eng/compose-restart-smoke.sh   (Docker Engine with Compose, OpenSSL; ports are configurable)
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
web_port="${CLAIMGRIND_SMOKE_WEB_PORT:-17443}"
identity_port="${CLAIMGRIND_SMOKE_IDENTITY_PORT:-17444}"
# Compose gives inherited variables precedence over --env-file. Only the two smoke
# port settings above are inputs from another ClaimGrind installation's environment.
claimgrind_environment="$(compgen -e CLAIMGRIND_ || true)"
if [[ -n "${claimgrind_environment}" ]]; then
  while IFS= read -r variable; do
    unset "${variable}"
  done <<< "${claimgrind_environment}"
fi
unset COMPOSE_ENV_FILES COMPOSE_FILE COMPOSE_PROJECT_NAME COMPOSE_PROFILES
# The slow-client probe's interpreter; it runs on the front's network, so the front sees it as
# another client than this host.
probe_image="python:3.15.3-alpine@sha256:13776e2caf0d34b5e76aedb7cec8682d4912b694e2cfda15ec7391124c1d211b"
# Fetched once by its digest, as Compose fetches the stack's images; every probe run then uses only
# that local image.
if ! docker image inspect "${probe_image}" >/dev/null 2>&1; then
  docker pull --quiet "${probe_image}" >/dev/null
fi
postgres_image="$(sed -nE 's/^[[:space:]]+image: (postgres:[^[:space:]]+)$/\1/p' "${root}/deployment/compose.yaml" | sort -u)"
work="$(mktemp -d "${TMPDIR:-/tmp}/claimgrind-smoke.XXXXXXXX")"
config="${work}/config"
build_source="${work}/source"

compose=()
production=()
owned_images=()
qualification_network_id=""

cleanup() {
  local failed=0 reference matches
  if (( ${#production[@]} )); then
    "${production[@]}" --profile administration down --volumes --timeout 20 >/dev/null || failed=1
  fi
  if (( ${#compose[@]} )); then
    "${compose[@]}" --profile administration down --volumes --timeout 20 >/dev/null || failed=1
  fi
  if [[ -n "${qualification_network_id}" ]]; then
    docker network rm "${qualification_network_id}" >/dev/null || failed=1
  fi
  for reference in ${owned_images[@]+"${owned_images[@]}"}; do
    if ! matches="$(docker image ls --quiet --filter "reference=${reference}")"; then
      failed=1
    elif [[ -n "${matches}" ]]; then
      docker image rm "${reference}" >/dev/null || failed=1
    fi
  done
  if (( failed )); then
    return 1
  fi

  # Configuration hands PostgreSQL and Keycloak folders to their container users.
  # Use the pinned image only if the host user cannot remove the owned configuration.
  if [[ -d "${config}" ]] && ! rm -rf -- "${config}" 2>/dev/null; then
    docker run --rm --network none --user 0 --entrypoint /bin/rm \
      --mount "type=bind,source=${work},target=/work" "${postgres_image}" -rf /work/config || return 1
  fi
  rm -rf -- "${work}"
}

finish() {
  local status=$? cleanup_status
  set +e
  cleanup
  cleanup_status=$?
  if (( cleanup_status != 0 )); then
    printf 'Compose smoke cleanup failed. Inspect its temporary directory at %s.\n' "${work}" >&2
    if (( status == 0 )); then status=1; fi
  fi
  exit "${status}"
}
trap finish EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

diagnose() {
  "${compose[@]}" ps --all || true
  "${compose[@]}" logs --tail 80 postgres writer web || true
}

wait_for_web() {
  local container status
  for _ in $(seq 1 60); do
    container="$("${compose[@]}" ps --quiet web)"
    status="$(docker inspect --format '{{.State.Health.Status}}' "${container}" 2> /dev/null || true)"
    if [[ "${status}" == "healthy" ]]; then
      return 0
    fi
    sleep 5
  done
  echo "Web did not become healthy." >&2
  diagnose
  return 1
}

start() {
  if ! "${compose[@]}" up --detach; then
    echo "Compose start failed." >&2
    diagnose
    return 1
  fi
  wait_for_web
}

# Runs the profiled initializer once and prints the installation it reports with the expected kind.
installation_id() {
  local kind="$1" identity
  shift
  if ! "${compose[@]}" run --rm -T "$@" administration >"${work}/initialize-${kind}.out" 2>"${work}/initialize-${kind}.err"; then
    printf 'Administration initialization failed.\n' >&2
    cat "${work}/initialize-${kind}.err" >&2
    diagnose >&2
    return 1
  fi
  if ! identity="$(
    node --input-type=module -e '
        import { readFileSync } from "node:fs";
        const kind = process.argv[1];
        const rows = readFileSync(0, "utf8").split("\n")
          .filter((line) => line.trimStart().startsWith("{"))
          .map((line) => JSON.parse(line));
        const reply = rows.findLast((row) => row.kind === kind);
        if (reply === undefined ||
            Object.keys(reply).sort().join(",") !== "installationId,kind" ||
            typeof reply.installationId !== "string" ||
            !/^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/u.test(reply.installationId)) {
          process.exit(1);
        }
        process.stdout.write(reply.installationId);
      ' "${kind}" <"${work}/initialize-${kind}.out"
  )"; then
    printf 'Administration did not return the expected %s installation result.\n' "${kind}" >&2
    diagnose >&2
    return 1
  fi
  printf '%s\n' "${identity}"
}

verify_database_owner() {
  local owner
  owner="$("${compose[@]}" exec -T postgres psql -XwAt -h /var/run/postgresql -U postgres -d claimgrind \
    -c "SELECT r.rolname, r.rolcanlogin, r.rolsuper, r.rolcreaterole, r.rolreplication, r.rolbypassrls
        FROM pg_catalog.pg_database d JOIN pg_catalog.pg_roles r ON r.oid = d.datdba
        WHERE d.datname = current_database()")"
  if [[ "${owner}" != 'claimgrind_owner|f|f|f|f|f' ]]; then
    printf 'Unexpected ClaimGrind database ownership and role attributes: %s\n' "${owner}" >&2
    return 1
  fi
  printf 'Database owner, login and elevated attributes: %s\n' "${owner}"
}

# database_probe HOST DATABASE ROLE SECRET SSLMODE EXPECTED [EXTRA_CONNINFO]
# SECRET names a password file below the configuration directory, or is empty.
database_probe() {
  local host="$1" dbname="$2" role="$3" secret="$4" sslmode="$5" expected="$6" extra="${7:-}" output
  local mounts=(--mount "type=bind,source=${work}/probe-ca.pem,target=/run/claimgrind-ca.pem,readonly")
  if [[ -n "${secret}" ]]; then
    mounts+=(--mount "type=bind,source=${config}/${secret},target=/run/claimgrind-password,readonly")
  fi
  if output="$(docker run --rm --network "${database_network}" --user postgres --read-only \
    --cap-drop ALL --security-opt no-new-privileges "${mounts[@]}" \
    --entrypoint /bin/bash "${database_image}" -euc '
      if [[ -r /run/claimgrind-password ]]; then
        PGPASSWORD="$(< /run/claimgrind-password)"
        export PGPASSWORD
      fi
      export LC_ALL=C
      exec psql -XwAt "$1" -c "SELECT current_user"
    ' probe "host=${host} dbname=${dbname} user=${role} sslmode=${sslmode} sslrootcert=/run/claimgrind-ca.pem gssencmode=disable connect_timeout=5 ${extra}" 2>&1)"; then
    if [[ "${expected}" == admitted && "${output}" == "${role}" ]]; then
      printf '%s admitted %s with sslmode=%s %s.\n' "${host}" "${role}" "${sslmode}" "${extra}"
      return 0
    fi
    printf '%s unexpectedly admitted %s with sslmode=%s %s.\n' "${host}" "${role}" "${sslmode}" "${extra}" >&2
  else
    if [[ "${expected}" == refused && "${output}" == *"pg_hba.conf rejects connection"* ]]; then
      printf '%s HBA refused %s with sslmode=%s.\n' "${host}" "${role}" "${sslmode}"
      return 0
    fi
    if [[ "${expected}" == certificate && "${output}" == *"requires a valid client certificate"* ]]; then
      printf '%s refused %s with sslmode=%s and no client certificate.\n' "${host}" "${role}" "${sslmode}"
      return 0
    fi
    if [[ "${expected}" == protocol && "${output}" == *"protocol version"* ]]; then
      printf '%s refused a TLS 1.2 session for %s.\n' "${host}" "${role}"
      return 0
    fi
    printf 'Unexpected connection failure for %s at %s with sslmode=%s %s.\n%s\n' "${role}" "${host}" "${sslmode}" "${extra}" "${output}" >&2
  fi
  return 1
}

networks_of() {
  docker inspect --format '{{range .NetworkSettings.Networks}}{{println .NetworkID}}{{end}}' "$1" | sed '/^$/d'
}

verify_database_network() {
  local database witness writer web identity writer_networks web_networks identity_networks database_network witness_networks database_image internal
  database="$("${compose[@]}" ps --quiet postgres)"
  database_network="$(networks_of "${database}")"
  witness="$("${compose[@]}" ps --quiet witness)"
  witness_networks="$(networks_of "${witness}")"
  writer="$("${compose[@]}" ps --quiet writer)"
  writer_networks="$(networks_of "${writer}")"
  web="$("${compose[@]}" ps --quiet web)"
  web_networks="$(networks_of "${web}")"
  identity="$("${compose[@]}" ps --quiet identity)"
  identity_networks="$(networks_of "${identity}")"
  if [[ ! "${database_network}" =~ ^[0-9a-f]{64}$ ]] || ! grep -Fqx "${database_network}" <<<"${writer_networks}" \
      || [[ "${witness_networks}" != "${database_network}" ]]; then
    printf 'The database, witness and writer must share one storage network.\n' >&2
    return 1
  fi
  internal="$(docker network inspect --format '{{.Internal}}' "${database_network}")"
  if [[ "${internal}" != true ]]; then
    printf 'The storage network must be internal.\n' >&2
    return 1
  fi
  if grep -Fqx "${database_network}" <<<"${web_networks}"; then
    printf 'The Web front must not reach the database network.\n' >&2
    return 1
  fi
  if grep -Fqx "${database_network}" <<<"${identity_networks}"; then
    printf 'The identity provider must not reach the database network.\n' >&2
    return 1
  fi
  local identity_db identity_db_network identity_db_internal
  identity_db="$("${compose[@]}" ps --quiet identity-db)"
  identity_db_network="$(networks_of "${identity_db}")"
  identity_db_internal=false
  if [[ "${identity_db_network}" =~ ^[0-9a-f]{64}$ ]]; then
    identity_db_internal="$(docker network inspect --format '{{.Internal}}' "${identity_db_network}")"
  fi
  if [[ ! "${identity_db_network}" =~ ^[0-9a-f]{64}$ ]] || ! grep -Fqx "${identity_db_network}" <<<"${identity_networks}" \
      || grep -Fqx "${identity_db_network}" <<<"${writer_networks}" \
      || [[ "${identity_db_internal}" != true ]]; then
    printf 'Only the identity provider may reach its database, on an internal network.\n' >&2
    return 1
  fi
  echo 'The storage network is internal; only the writer joins it beside the databases.'
  echo 'The identity database is on its own internal network with the identity provider alone.'
  database_image="$(docker inspect --format '{{.Config.Image}}' "${database}")"
  # The probe runs as postgres so it can read the private password bind. Only its CA is public.
  cp "${config}/ca.pem" "${work}/probe-ca.pem"
  chmod 0644 "${work}/probe-ca.pem"

  # The schema owner has no login; administration is admitted only with its client certificate,
  # which the administration service presents in verify_owner_commands.
  database_probe postgres claimgrind claimgrind_runtime postgres/runtime.password verify-full admitted channel_binding=require
  database_probe postgres claimgrind claimgrind_runtime postgres/runtime.password verify-full protocol ssl_max_protocol_version=TLSv1.2
  database_probe postgres claimgrind claimgrind_owner "" verify-full refused
  database_probe postgres claimgrind claimgrind_admin postgres/admin.password verify-full certificate
  database_probe postgres claimgrind claimgrind_admin postgres/admin.password disable refused
  database_probe postgres claimgrind postgres "" verify-full refused
  # The witness admits only its two logins, only over TLS 1.3, only to its database; its owner has
  # no login and its administration needs a client certificate.
  database_probe witness witness claimgrind_witness_runtime witness/runtime.password verify-full admitted channel_binding=require
  database_probe witness witness claimgrind_witness_runtime witness/runtime.password verify-full protocol ssl_max_protocol_version=TLSv1.2
  database_probe witness witness claimgrind_witness_runtime witness/runtime.password disable refused
  database_probe witness witness postgres witness/superuser.password verify-full refused
  database_probe witness witness claimgrind_witness_owner "" verify-full refused
  database_probe witness witness claimgrind_witness_admin witness/admin.password verify-full certificate
  database_probe witness postgres claimgrind_witness_admin witness/admin.password verify-full refused
  # Each server records who connected. Capture first: grep -q closing the pipe early would fail it.
  local server_log
  server_log="$(docker logs "${database}" 2>&1)"
  grep -Fq 'connection authorized: user=claimgrind_runtime' <<<"${server_log}"
  server_log="$(docker logs "${witness}" 2>&1)"
  grep -Fq 'connection authorized: user=claimgrind_witness_runtime' <<<"${server_log}"
  echo 'Both servers log authenticated and authorized connections.'
}

# The database servers run as the image's postgres user with read-only roots.
verify_database_containers() {
  local service container user read_only
  for service in postgres witness identity-db; do
    container="$("${compose[@]}" ps --quiet "${service}")"
    user="$(docker inspect --format '{{.Config.User}}' "${container}")"
    read_only="$(docker inspect --format '{{.HostConfig.ReadonlyRootfs}}' "${container}")"
    if [[ "${user}" != 999:999 || "${read_only}" != true ]]; then
      printf '%s must run as 999:999 with a read-only root (found %s, %s).\n' "${service}" "${user}" "${read_only}" >&2
      return 1
    fi
  done
  echo 'PostgreSQL and the witness run as postgres with read-only roots.'
}

# The one-shot import loaded the realm and deleted its file; Keycloak neither mounts the import
# directory nor imports at startup.
verify_realm_import() {
  local importer identity outcome mounts command
  importer="$("${compose[@]}" ps --all --quiet identity-import)"
  identity="$("${compose[@]}" ps --quiet identity)"
  outcome="$(docker inspect --format '{{.State.Status}} {{.State.ExitCode}} {{.Config.User}}' "${importer}")"
  if [[ "${outcome}" != 'exited 0 1000' ]]; then
    printf 'The realm import must run once as the file owner and succeed.\n' >&2
    return 1
  fi
  # The directory belongs to the importer, so only root may look inside it on a Linux host.
  if ! docker run --rm --pull never --network none --user 0 --read-only \
      --mount "type=bind,source=${config}/identity-import,target=/import,readonly" \
      --entrypoint /bin/sh "${postgres_image}" -c 'test -d /import && test ! -e /import/claimgrind.json'; then
    printf 'The realm import left its file and client secrets behind.\n' >&2
    return 1
  fi
  mounts="$(docker inspect --format '{{range .Mounts}}{{println .Source}}{{end}}' "${identity}")"
  command="$(docker inspect --format '{{json .Config.Cmd}}' "${identity}")"
  if grep -F 'identity-import' <<<"${mounts}" || grep -F 'import' <<<"${command}"; then
    printf 'Keycloak must neither mount the import directory nor import at startup.\n' >&2
    return 1
  fi
  echo 'The realm was imported once and its file deleted; Keycloak never reads the import directory.'
}

# Only the writer can change its socket directory: with the writer down, the front's account cannot
# plant a socket even through a writable mount, and the writer starts again. The writer runs as
# another user than its peer, so it reports no shared user.
verify_socket_directory() {
  local writer_uid front_uid gid volume listing messages attempt
  writer_uid="$(sed -n 's/^CLAIMGRIND_UID=//p' "${config}/compose.env")"
  front_uid="$(sed -n 's/^CLAIMGRIND_FRONT_UID=//p' "${config}/compose.env")"
  gid="$(sed -n 's/^CLAIMGRIND_GID=//p' "${config}/compose.env")"
  volume="${evaluation_project}_writer-socket"
  messages="$("${compose[@]}" logs writer 2>&1)"
  if grep -F 'PEER_SHARES_WRITER_USER' <<<"${messages}"; then
    printf 'The writer must not share its user with its peer.\n' >&2
    return 1
  fi
  "${compose[@]}" stop writer
  attempt="$(docker run --rm --pull never --network none --read-only --user "${front_uid}:${gid}" \
    --mount "type=volume,source=${volume},target=/socket,volume-nocopy" \
    --entrypoint /bin/sh "${postgres_image}" \
    -c 'if (: >/socket/writer.sock) 2>/dev/null; then echo planted; else echo refused; fi')"
  if [[ "${attempt}" != refused ]]; then
    printf 'The front account planted a socket in the writer socket directory.\n' >&2
    return 1
  fi
  listing="$(docker run --rm --pull never --network none --read-only --user 0 \
    --mount "type=volume,source=${volume},target=/socket,readonly,volume-nocopy" \
    --entrypoint /usr/bin/stat "${postgres_image}" -c '%u %a' /socket)"
  if [[ "${listing}" != "${writer_uid} 711" ]]; then
    printf 'The writer socket directory must be the writer'"'"'s with mode 0711 (found %s).\n' "${listing}" >&2
    return 1
  fi
  "${compose[@]}" start writer
  wait_for_web
  echo 'Only the writer can change its socket directory, and it shares no user with its peer.'
}

# The front runs as its own user with no storage login, key, key ring or identity secret.
verify_front_isolation() {
  local web front_uid web_user settings mounts
  web="$("${compose[@]}" ps --quiet web)"
  front_uid="$(sed -n 's/^CLAIMGRIND_FRONT_UID=//p' "${config}/compose.env")"
  web_user="$(docker inspect --format '{{.Config.User}}' "${web}")"
  [[ "${web_user}" == "${front_uid}:"* ]]
  settings="$(docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "${web}")"
  if grep -E '^CLAIMGRIND_(CONNECTION|WITNESS_CONNECTION|DATA_KEY|LEDGER_KEY|OIDC_CLIENT_SECRET|DIGEST_SMTP_CREDENTIALS)_FILE=|^CLAIMGRIND_WEB_KEY_RING_DIRECTORY=' <<<"${settings}"; then
    printf 'The Web front was given a secret setting.\n' >&2
    return 1
  fi
  mounts="$(docker inspect --format '{{range .Mounts}}{{println .Destination}}{{end}}' "${web}")"
  if grep -Ev '^(/etc/claimgrind/front|/run/claimgrind-writer|/tmp)?$' <<<"${mounts}"; then
    printf 'The Web front mounts more than its certificate and the writer socket.\n' >&2
    return 1
  fi
  echo 'The Web front runs as its own user with only its certificate and the writer socket.'
}

verify_owner_commands() {
  local pause_id=00000000-0000-0000-0000-000000000001
  local checkpoint=/etc/claimgrind/smoke-checkpoint.json
  local admin=("${compose[@]}" run --rm --no-deps -T administration)
  "${admin[@]}" status
  (umask 077; "${admin[@]}" head >"${config}/administration/smoke-checkpoint.json")
  "${admin[@]}" verify --checkpoint "${checkpoint}"
  "${admin[@]}" maintenance acquire 0 "${pause_id}"
  "${admin[@]}" rebuild --checkpoint "${checkpoint}" --pause-generation 1 --pause-id "${pause_id}"
  "${admin[@]}" maintenance resume 1 "${pause_id}"
}

# The front's network gives no route out. Docker Desktop does not apply the masquerade option, so
# only a Linux engine can show it; the Compose configuration test checks the option everywhere.
verify_front_egress() {
  local engine web edge reach answer
  engine="$(docker info --format '{{.OperatingSystem}}')"
  if [[ "${engine}" == *"Docker Desktop"* ]]; then
    echo 'Front egress not checked: Docker Desktop does not apply the masquerade option.'
    return 0
  fi
  web="$("${compose[@]}" ps --quiet web)"
  edge="$(docker inspect --format '{{range $name, $value := .NetworkSettings.Networks}}{{println $name}}{{end}}' \
    "${web}" | sed '/^$/d')"
  [[ "${edge}" != *$'\n'* && -n "${edge}" ]]
  reach=(docker run --rm --pull never --read-only --user 65534 --cap-drop ALL "${probe_image}" python -c '
import socket, sys
try:
    socket.create_connection(("1.1.1.1", 443), 5).close()
    print("open")
except OSError:
    print("closed")
')
  # The same probe on Docker's default bridge shows that the machine itself has a route out.
  answer="$("${reach[@]:0:3}" --network bridge "${reach[@]:3}")"
  if [[ "${answer}" != open ]]; then
    printf 'Front egress check is inconclusive: this machine has no route out.\n' >&2
    return 1
  fi
  answer="$("${reach[@]:0:3}" --network "${edge}" "${reach[@]:3}")"
  if [[ "${answer}" != closed ]]; then
    printf 'The front network has a route out.\n' >&2
    return 1
  fi
  echo 'The front network publishes its port and has no route out.'
}

# Prints the writer's private answer for one health target, whatever its status.
writer_probe() {
  "${compose[@]}" exec -T writer dotnet claimgrind-server.dll probe "$1" 2>/dev/null || true
}

writer_health() {
  docker inspect --format '{{.State.Health.Status}}' "$("${compose[@]}" ps --quiet writer)" 2>/dev/null || true
}

wait_for_writer() {
  local health
  for _ in $(seq 1 60); do
    health="$(writer_health)"
    [[ "${health}" == healthy ]] && return 0
    sleep 3
  done
  printf 'The writer did not become healthy.\n' >&2
  return 1
}

# Readiness alone reports a pause; the public answer has a status and no detail.
# Prints the public readiness status, and whether it came with a body.
public_readiness() {
  local status
  status="$(curl --silent --show-error --max-time 12 --cacert "${config}/ca.pem" \
    --output "${work}/public-ready.response" --write-out '%{http_code}' "https://localhost:${web_port}/health/ready" || true)"
  if [[ -s "${work}/public-ready.response" ]]; then
    printf '%s body\n' "${status}"
  else
    printf '%s empty\n' "${status}"
  fi
}

expect_public_unready() {
  local answer
  answer="$(public_readiness)"
  [[ "${answer}" == '503 empty' ]]
}

await_writer_reasons() {
  local expected="$1" answer=""
  for _ in $(seq 1 30); do
    answer="$(writer_probe ready)"
    [[ "${answer}" == *"\"reasons\":[${expected}]"* ]] && return 0
    sleep 1
  done
  printf 'The writer reported %s instead of %s.\n' "${answer}" "${expected}" >&2
  return 1
}

# A paused register keeps neither the writer nor the front from starting, and readiness names it.
verify_paused_readiness() {
  local pause_id=00000000-0000-0000-0000-000000000002
  local front_uid gid started readiness refusal=0
  local admin=("${compose[@]}" run --rm --no-deps -T administration)
  "${admin[@]}" maintenance acquire 2 "${pause_id}"
  "${compose[@]}" restart writer web
  wait_for_writer
  await_writer_reasons '"REGISTER_PAUSED"'
  started="$(writer_probe started)"
  [[ "${started}" == '{"ready":true,"reasons":[]}' ]]
  # Another user is refused by the 0700 directory, and by the socket's own peer check behind it.
  front_uid="$(sed -n 's/^CLAIMGRIND_FRONT_UID=//p' "${config}/compose.env")"
  gid="$(sed -n 's/^CLAIMGRIND_GID=//p' "${config}/compose.env")"
  # The probe exits 3 when it ran and had no answer from the socket.
  "${compose[@]}" exec -T --user "${front_uid}:${gid}" writer \
    dotnet claimgrind-server.dll probe ready >"${work}/other-user-probe.out" 2>&1 || refusal=$?
  if [[ "${refusal}" != 3 ]]; then
    printf 'The writer'"'"'s private health socket must refuse another user (probe exit %s).\n' "${refusal}" >&2
    return 1
  fi
  if grep -Fq '"ready"' "${work}/other-user-probe.out"; then
    printf 'Another user read the writer'"'"'s private health answer.\n' >&2
    return 1
  fi
  for _ in $(seq 1 30); do
    readiness="$(public_readiness)"
    [[ "${readiness}" == '503 empty' ]] && break
    sleep 2
  done
  expect_public_unready
  "${compose[@]}" logs writer >"${work}/paused-writer.log" 2>&1
  grep -Fq '"event":"READINESS_CHANGED","ready":false,"reasons":["REGISTER_PAUSED"]' "${work}/paused-writer.log"
  "${admin[@]}" maintenance resume 3 "${pause_id}"
  await_writer_reasons ''
  wait_for_web
  echo 'A paused register restarted with its writer and front, and readiness named the pause.'
}

# The witness is a startup prerequisite and readiness is not.
verify_witness_readiness() {
  local since status health started
  "${compose[@]}" stop witness
  await_writer_reasons '"WITNESS_UNAVAILABLE"'
  health="$(writer_health)"
  [[ "${health}" == healthy ]]
  started="$(writer_probe started)"
  [[ "${started}" == '{"ready":true,"reasons":[]}' ]]
  expect_public_unready
  # The front restarts during the outage, because its writer stays started.
  "${compose[@]}" restart web
  for _ in $(seq 1 30); do
    status="$(curl --silent --max-time 12 --cacert "${config}/ca.pem" --output /dev/null \
      --write-out '%{http_code}' "https://localhost:${web_port}/health/live" || true)"
    [[ "${status}" == 200 ]] && break
    sleep 2
  done
  [[ "${status}" == 200 ]]
  # A writer started without its witness does not start, and says why. The log window opens after
  # the old writer has stopped, since it reports STOPPING as it goes.
  # Docker starts the same container, as `restart` does, without waiting on the stopped witness.
  local writer
  writer="$("${compose[@]}" ps --quiet writer)"
  "${compose[@]}" stop writer
  sleep 1
  since="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  sleep 1
  docker start "${writer}" >/dev/null
  for _ in $(seq 1 30); do
    "${compose[@]}" logs --since "${since}" writer >"${work}/witness-start.log" 2>&1 || true
    grep -Fq '"dependency":"Witness"' "${work}/witness-start.log" \
      && grep -Fq 'STARTUP_FAILURE' "${work}/witness-start.log" && break
    sleep 2
  done
  if ! grep -Fq '"dependency":"Witness"' "${work}/witness-start.log" \
      || ! grep -Fq 'STARTUP_FAILURE' "${work}/witness-start.log"; then
    printf 'A writer without its witness did not report a witness startup failure. Its log:\n' >&2
    tail -n 40 "${work}/witness-start.log" >&2
    return 1
  fi
  status="$(writer_health)"
  if [[ "${status}" == healthy ]]; then
    printf 'A writer without its witness was healthy.\n' >&2
    return 1
  fi
  if grep -Fq '"event":"READINESS_CHANGED"' "${work}/witness-start.log"; then
    printf 'A writer without its witness reported readiness. Its log:\n' >&2
    tail -n 40 "${work}/witness-start.log" >&2
    return 1
  fi
  "${compose[@]}" start witness
  wait_for_writer
  await_writer_reasons ''
  wait_for_web
  echo 'The writer served through a witness outage, and would not start without its witness.'
}

verify_container_settings() {
  local service="$1" pids_limit="$2" container="${3:-}"
  if [[ -z "${container}" ]]; then
    container="$("${compose[@]}" ps --all --quiet "${service}")"
  fi
  docker inspect --format '{{json .HostConfig}}' "${container}" | node --input-type=module -e '
    import assert from "node:assert/strict";
    import { readFileSync } from "node:fs";
    const [service, limit] = process.argv.slice(1);
    const settings = JSON.parse(readFileSync(0, "utf8"));
    const capabilities = (values) => (values ?? []).map((value) => value.replace(/^CAP_/, "")).sort();
    const dropped = capabilities(settings.CapDrop);
    const added = capabilities(settings.CapAdd);
    const security = settings.SecurityOpt ?? [];
    assert.equal(settings.PidsLimit, Number(limit), "Incorrect PID limit for " + service);
    assert.deepEqual(dropped, ["ALL"], "Incorrect dropped capabilities for " + service);
    assert.deepEqual(added, [], "Incorrect added capabilities for " + service);
    assert.ok(security.some((value) => /^no-new-privileges(?:(?:=|:)true)?$/.test(value)),
      "Missing no-new-privileges for " + service);
    assert.equal(settings.ReadonlyRootfs, true, "Writable root for " + service);
    console.log(JSON.stringify({ service, pidsLimit: settings.PidsLimit, dropped, added, security }));
  ' "${service}" "${pids_limit}"
}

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
  shift 3
  local stack=("$@") cid
  database_secret "${fault}"
  "${stack[@]}" up --detach postgres
  cid="$("${stack[@]}" ps --all --quiet postgres)"
  require_boot_refusal "${cid}" "${diagnostic}"
  "${stack[@]}" stop postgres
  "${stack[@]}" run --rm --no-deps -T --entrypoint /bin/bash postgres -ec "test ! -e \"\$PGDATA/PG_VERSION\""
  database_secret "${correct}"
}

wait_for_control_database() {
  local stack=("$@") listening
  for _ in $(seq 1 45); do
    listening="$("${stack[@]}" exec -T postgres psql -XwqAt -U postgres -d postgres \
      -c "SELECT current_setting('listen_addresses') <> ''" 2>/dev/null || true)"
    if [[ "${listening}" == t ]]; then
      return 0
    fi
    sleep 1
  done
  printf 'The PostgreSQL control database did not start listening.\n' >&2
  "${stack[@]}" logs --tail 25 postgres >&2 || true
  return 1
}

verify_interrupted_bootstrap() {
  local stack=("$@") cid owner stored cluster
  verify_preflight invalidate correct 'must contain 64 lowercase hexadecimal characters' "${stack[@]}"
  verify_preflight malformed-cert restore-cert 'TLS server certificate is not a valid PEM' "${stack[@]}"
  verify_preflight mismatched-key restore-key 'TLS private key does not match' "${stack[@]}"
  verify_preflight wrong-host restore-pair 'TLS certificate does not validate for postgres' "${stack[@]}"
  verify_preflight wrong-trust restore-cert 'TLS certificate does not validate for postgres' "${stack[@]}"
  verify_preflight open-key secure-key 'TLS key must have owner-only permissions' "${stack[@]}"
  echo 'Invalid password, PEM, key pairing, hostname, trust and key mode all left PG_VERSION absent.'

  # Start the pinned upstream entrypoint alone to leave an initialized volume without app roles.
  local interrupted="${work}/interrupted.yaml"
  cat >"${interrupted}" <<'YAML'
services:
  postgres:
    entrypoint: [/usr/local/bin/docker-entrypoint.sh]
    environment:
      POSTGRES_DB: postgres
YAML
  "${stack[@]}" -f "${interrupted}" up --detach --force-recreate postgres
  wait_for_control_database "${stack[@]}"
  owner="$("${stack[@]}" exec -T postgres psql -XwqAt -U postgres -d postgres \
    -c "SELECT EXISTS(SELECT FROM pg_database WHERE datname='claimgrind'), (SELECT count(*) FROM pg_roles WHERE rolname LIKE 'claimgrind_%')")"
  [[ "${owner}" == 'f|0' ]]
  cluster="$("${stack[@]}" exec -T postgres psql -XwqAt -U postgres -d postgres \
    -c 'SELECT system_identifier FROM pg_control_system()')"

  "${stack[@]}" stop postgres
  "${stack[@]}" up --detach --force-recreate postgres
  cid="$("${stack[@]}" ps --all --quiet postgres)"
  require_boot_refusal "${cid}" 'no claimgrind database. Startup stopped'
  "${stack[@]}" stop postgres

  # Only this fixture's operator completes the pristine database creation. The runtime
  # wrapper never guesses whether a cluster lacking the database contained real data.
  "${stack[@]}" -f "${interrupted}" up --detach --force-recreate postgres
  wait_for_control_database "${stack[@]}"
  stored="$("${stack[@]}" exec -T postgres psql -XwqAt -U postgres -d postgres \
    -c "SELECT system_identifier, EXISTS(SELECT FROM pg_database WHERE datname='claimgrind'), (SELECT count(*) FROM pg_roles WHERE rolname LIKE 'claimgrind_%') FROM pg_control_system()")"
  [[ "${stored}" == "${cluster}|f|0" ]]
  "${stack[@]}" exec -T postgres psql -XwqAt -U postgres -d postgres -c 'CREATE DATABASE claimgrind TEMPLATE template0'
  "${stack[@]}" stop postgres
  "${stack[@]}" up --detach --force-recreate postgres
  cid="$("${stack[@]}" ps --quiet postgres)"
  wait_postgres healthy "${cid}"
  stored="$("${stack[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
    -c 'SELECT system_identifier FROM pg_control_system()')"
  [[ "${stored}" == "${cluster}" ]]
  echo 'Startup refused before database creation without mutating the cluster, then provisioned the same volume after operator creation.'

  # An initialized cluster with a partial or drifted grant remains preserved and unhealthy.
  "${stack[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
    -c 'CREATE TABLE public.compose_witness(i integer); INSERT INTO public.compose_witness VALUES (7);'
  "${stack[@]}" restart postgres
  wait_postgres healthy "${cid}"
  stored="$("${stack[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
    -c 'SELECT i FROM public.compose_witness; DROP TABLE public.compose_witness;')"
  [[ "${stored}" == 7 ]]

  "${stack[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
    -c 'ALTER ROLE claimgrind_runtime CREATEDB'
  "${stack[@]}" restart postgres
  wait_postgres refused "${cid}" 'the database operator inspect the existing volume'
  stored="$("${stack[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
    -c "SELECT rolcreatedb FROM pg_roles WHERE rolname='claimgrind_runtime'")"
  [[ "${stored}" == t ]]
  "${stack[@]}" exec -T postgres psql -XwqAt -U postgres -d claimgrind \
    -c 'ALTER ROLE claimgrind_runtime NOCREATEDB'
  wait_postgres healthy "${cid}"
  echo 'PostgreSQL resumed an interrupted pristine bootstrap and preserved provisioned state on restart.'
}

# Re-offer a privately extracted source tree through its SOURCE-FILES inventory.
# The build must accept the private license even if the original offer was already private.
bash "${root}/eng/source-archive.sh" "${work}/source.tar.gz"
mkdir "${work}/private-source" "${build_source}" "${work}/public-extraction"
(umask 077; tar --no-same-permissions -xzf "${work}/source.tar.gz" -C "${work}/private-source")
bash "${work}/private-source/eng/source-archive.sh" "${work}/re-offer.tar.gz"
(umask 022; tar --no-same-permissions -xzf "${work}/re-offer.tar.gz" \
  -C "${work}/public-extraction" LICENSE-COMMERCIAL.md)
(umask 077; tar --no-same-permissions -xzf "${work}/re-offer.tar.gz" -C "${build_source}")
public_license="$(find "${work}/public-extraction/LICENSE-COMMERCIAL.md" -perm 0600 -print)"
private_license="$(find "${build_source}/LICENSE-COMMERCIAL.md" -perm 0600 -print)"
if [[ -z "${public_license}" || -z "${private_license}" ]]; then
  printf 'The source re-offer must preserve the private license mode under both extraction masks.\n' >&2
  exit 1
fi
cp "${work}/re-offer.tar.gz" "${build_source}/SOURCE.tar.gz"
# Compose bind-mounts these public inputs outside the image. Keep the archived
# bytes and modes, including the private license, for the image build witness.
chmod 0644 "${build_source}/deployment/postgres-hba.conf" \
  "${build_source}/db/restore-provider.sql" "${build_source}/db/baseline.sql" "${build_source}/db/witness.sql" \
  "${build_source}/deployment/witness-hba.conf" "${build_source}/deployment/identity-db-hba.conf"
chmod 0755 "${build_source}/deployment/postgres-roles.sh" "${build_source}/deployment/witness-roles.sh" \
  "${build_source}/deployment/identity-db-roles.sh"
bash "${build_source}/deployment/configure-local.sh" "${config}" "Smoke owner" Etc/UTC "${web_port}" "${identity_port}"
# The first import deletes the realm file; verify_prior_realm_updated needs it once more.
(umask 077; docker run --rm --network none --user 0 --entrypoint cat \
  --mount "type=bind,source=${config}/identity-import,target=/import,readonly" \
  "${postgres_image}" /import/claimgrind.json >"${work}/realm.json")

evaluation_project="$(sed -n 's/^CLAIMGRIND_COMPOSE_PROJECT=//p' "${config}/compose.env")"
[[ "${evaluation_project}" =~ ^claimgrind-[a-f0-9]{16}$ ]]
# Only remove tags that this invocation starts with unassigned.
for reference in "${evaluation_project}-runtime:latest" "${evaluation_project}-identity:latest"; do
  matches="$(docker image ls --quiet --filter "reference=${reference}")"
  if [[ -n "${matches}" ]]; then
    printf 'Compose smoke project image already exists: %s.\n' "${reference}" >&2
    exit 1
  fi
done
owned_images=("${evaluation_project}-runtime:latest" "${evaluation_project}-identity:latest")
compose=(docker compose --project-name "${evaluation_project}"
  --env-file "${config}/compose.env" -f "${build_source}/deployment/compose.yaml")

# Preflight the production database provisioning before building the candidate runtime image.
export CLAIMGRIND_SERVER_SHA256=0000000000000000000000000000000000000000000000000000000000000000
export CLAIMGRIND_BIND_ADDRESS=127.0.0.1
export CLAIMGRIND_PRODUCTION_SMOKE_ORIGIN="https://localhost:${web_port}"
production=(docker compose --project-name "claimgrind-smoke-$(basename "${work}" | tr '[:upper:]_.' '[:lower:]--')" \
  --env-file "${config}/compose.env" --env-file "${config}/writer.env" -f "${build_source}/deployment/production/compose.yaml")
verify_interrupted_bootstrap "${production[@]}"
"${production[@]}" down --volumes --timeout 20
verify_interrupted_bootstrap "${compose[@]}"

first_installation="$(set -e; installation_id INITIALIZED --build)"
start
# Without a profile, `up` must not have created the administration service.
administration="$("${compose[@]}" ps --all --quiet administration)"
if [[ -n "${administration}" ]]; then
  printf 'Compose up started the administration service.\n' >&2
  exit 1
fi
bash "${root}/eng/check-server-image.sh" "${evaluation_project}-runtime"
curl --fail --silent --show-error --max-time 15 --cacert "${config}/ca.pem" \
  "https://localhost:${web_port}/SOURCE.tar.gz" -o "${work}/served-source.tar.gz"
"${compose[@]}" exec -T web cat /app/wwwroot/SOURCE.tar.gz >"${work}/packaged-source.tar.gz"
cmp "${work}/served-source.tar.gz" "${work}/packaged-source.tar.gz"
# The Linux front negotiates TLS 1.3, or TLS 1.2 with forward-secret AEAD suites only, and sends
# COEP and no HSTS for its local origin. OpenSSL, which setup requires, can pin each version and
# suite; some system curl builds cannot.
front_handshake() {
  openssl s_client -connect "localhost:${web_port}" -servername localhost -CAfile "${config}/ca.pem" \
    -verify_return_error -brief "$@" </dev/null 2>&1
}
# The transcript of a handshake the front must refuse: OpenSSL's failing exit is that refusal, so
# only a transcript that shows a negotiated protocol fails the check.
front_refusal() {
  openssl s_client -connect "localhost:${web_port}" -servername localhost -CAfile "${config}/ca.pem" \
    -verify_return_error -brief "$@" </dev/null 2>&1 || true
}
# One TLS 1.2 request for /health/live; "R" first asks openssl to renegotiate before sending it.
front_live_tls12() {
  {
    [[ "$1" == renegotiate ]] && { printf 'R\n'; sleep 2; }
    printf 'GET /health/live HTTP/1.1\r\nHost: localhost:%s\r\nConnection: close\r\n\r\n' "${web_port}"
    sleep 3
  } | openssl s_client -connect "localhost:${web_port}" -servername localhost -CAfile "${config}/ca.pem" \
    -verify_return_error -tls1_2 -ign_eof 2>&1 | grep -c '^HTTP/1.1 200' || true
}
verify_front_tls() {
  local url="https://localhost:${web_port}" handshake answer refusal=0
  front_handshake -tls1_3 | grep -F 'Protocol version: TLSv1.3' >/dev/null
  front_handshake -tls1_2 -cipher ECDHE-RSA-AES256-GCM-SHA384 | grep -F 'Protocol version: TLSv1.2' >/dev/null
  handshake="$(front_refusal -tls1_2 -cipher ECDHE-RSA-AES128-SHA)"
  if grep -Fq 'Protocol version' <<<"${handshake}"; then
    printf 'The front must refuse a TLS 1.2 suite without AEAD.\n' >&2
    return 1
  fi
  # The front fails the handshake of a connection that asks for another name; --insecure keeps
  # certificate checks from being the reason the request fails, and curl exits 35 for a handshake.
  curl --silent --max-time 12 --insecure --resolve "other.example.test:${web_port}:127.0.0.1" \
    --output /dev/null "https://other.example.test:${web_port}/health/live" || refusal=$?
  if [[ "${refusal}" != 35 ]]; then
    printf 'The front must refuse another TLS server name in the handshake (curl exit %s).\n' "${refusal}" >&2
    return 1
  fi
  answer="$(front_live_tls12 plain)"
  if [[ "${answer}" != 1 ]]; then
    printf 'The renegotiation check could not see an answer without renegotiation.\n' >&2
    return 1
  fi
  answer="$(front_live_tls12 renegotiate)"
  if [[ "${answer}" != 0 ]]; then
    printf 'The front must refuse TLS renegotiation.\n' >&2
    return 1
  fi
  # Security level 0 lets this client offer TLS 1.1 at all, so only the server can refuse it.
  handshake="$(front_refusal -tls1_1 -cipher 'ALL:@SECLEVEL=0')"
  if grep -Fq 'Protocol version' <<<"${handshake}"; then
    printf 'The front must refuse TLS 1.1.\n' >&2
    return 1
  fi
  curl --fail --silent --show-error --max-time 12 --cacert "${config}/ca.pem" \
    --dump-header "${work}/front.headers" --output /dev/null "${url}/health/ready"
  if grep -Fqi 'strict-transport-security' "${work}/front.headers" \
      || ! grep -Fqi 'cross-origin-embedder-policy: require-corp' "${work}/front.headers"; then
    printf 'The local front must send COEP and no HSTS.\n' >&2
    return 1
  fi
  echo 'The front served TLS 1.3 and AEAD TLS 1.2, refused CBC, TLS 1.1, renegotiation and other server names, and sent COEP and no HSTS.'
}

# One host holding hundreds of slow requests takes only its own share of the front, which drops
# them for their data rate, while another client keeps being answered.
# GET /api/session without a contract header: the route's own answer, after the client share.
session_answer() {
  curl --silent --output "$1" --write-out '%{http_code}' --max-time 5 \
    --cacert "${config}/ca.pem" "https://localhost:${web_port}/api/session" || true
}

verify_client_share() {
  local web network summary status statuses=() attack index=0 contract body token identity
  contract='{"hostFailure":{"code":"CONTRACT_MISMATCH","phase":"NOT_STARTED"}}'
  status="$(session_answer "${work}/session-baseline.json")"
  body="$(cat "${work}/session-baseline.json")"
  if [[ "${status}" != 409 || "${body}" != "${contract}" ]]; then
    printf 'Without load, GET /api/session must answer 409 %s.\n' "${contract}" >&2
    return 1
  fi
  web="$("${compose[@]}" ps --quiet web)"
  network="$(networks_of "${web}" | head -n 1)"
  cp "${config}/ca.pem" "${work}/slow-ca.pem"
  chmod 0644 "${work}/slow-ca.pem"
  # The secret and the token stay out of every argument list.
  token="$(curl --fail --silent --show-error --max-time 15 --cacert "${config}/ca.pem" \
    --data-urlencode grant_type=client_credentials --data-urlencode client_id=claimgrind-service \
    --data-urlencode "client_secret@${config}/service-client.secret" \
    "https://identity.localhost:${identity_port}/realms/claimgrind/protocol/openid-connect/token" |
    python3 -I -c 'import json, sys; print(json.load(sys.stdin)["access_token"])')"
  identity="$(sed -nE 's/^export const consumerContractIdentity = "([0-9a-f]{64})".*$/\1/p' "${root}/contracts/client.ts")"
  printf '%s\n' "${token}" "${identity}" "${first_installation}" |
    docker run --rm --interactive --network "${network}" --read-only --user 65534 --cap-drop ALL \
    --mount "type=bind,source=${root}/eng/slow-clients.py,target=/probe/slow-clients.py,readonly" \
    --mount "type=bind,source=${work}/slow-ca.pem,target=/probe/ca.pem,readonly" \
    "${probe_image}" python3 -I /probe/slow-clients.py web 5443 /probe/ca.pem "localhost:${web_port}" 300 30 \
    >"${work}/slow-clients.json" 2>"${work}/slow-clients.err" &
  attack=$!
  sleep 8
  for index in $(seq 1 10); do
    statuses+=("$(session_answer "${work}/session-${index}.json")")
    sleep 2
  done
  wait "${attack}"
  summary="$(cat "${work}/slow-clients.json")"
  index=0
  for status in "${statuses[@]}"; do
    index=$((index + 1))
    body="$(cat "${work}/session-${index}.json")"
    if [[ "${status}" != 409 || "${body}" != "${contract}" ]]; then
      printf 'Another client got %s, not the unloaded answer, while one host held slow requests: %s; %s\n' \
        "${status}" "${statuses[*]}" "${summary}" >&2
      return 1
    fi
  done
  # mostUnanswered counts requests the front admitted and held; its share per client is 32.
  if ! python3 -I -c 'import json,sys; c=json.loads(sys.argv[1]); sys.exit(0 if c["refused"] > 0 and c["closed"] > 0 and c["other"] == 0 and 0 < c["mostUnanswered"] <= 32 else 1)' "${summary}"; then
    printf 'The front must hold at most 32 of the slow host, refuse and drop the rest, and answer it nothing else: %s\n' "${summary}" >&2
    return 1
  fi
  echo "Another client was answered (${statuses[*]}) while one host held slow requests: ${summary}"
}

# The image's server processes refuse to run as root before reading any configuration.
verify_privileged_refusal() {
  local command status
  for command in serve serve-writer; do
    status=0
    docker run --rm --pull never --network none --read-only --user 0 \
      "${evaluation_project}-runtime:latest" "${command}" >/dev/null 2>"${work}/privileged.err" || status=$?
    if [[ "${status}" != 78 ]] || ! grep -Fq '"code":"PRIVILEGED_PROCESS"' "${work}/privileged.err"; then
      printf '%s must refuse to run as root.\n' "${command}" >&2
      return 1
    fi
  done
  echo 'serve and serve-writer refused to run as root.'
}

verify_cold_identity_dependency() {
  local url="https://localhost:${web_port}" status
  "${compose[@]}" stop identity
  "${compose[@]}" restart writer
  # Web's health status lags a writer restart; wait until readiness passes through the front again.
  for _ in $(seq 1 60); do
    status="$(curl --silent --max-time 12 --cacert "${config}/ca.pem" \
      --output /dev/null --write-out '%{http_code}' "${url}/health/ready" || true)"
    [[ "${status}" == 200 ]] && break
    sleep 2
  done
  [[ "${status}" == 200 ]]
  # Dependency detail is answered only on the writer's private health socket.
  status="$(curl --silent --show-error --max-time 12 --cacert "${config}/ca.pem" \
    --output /dev/null --write-out '%{http_code}' "${url}/health/identity")"
  [[ "${status}" == 404 ]]
  if "${compose[@]}" exec -T writer dotnet claimgrind-server.dll probe identity >"${work}/identity-probe.json"; then
    printf 'The private identity probe passed without the identity provider.\n' >&2
    return 1
  fi
  grep -Fq '"reasons":["IDENTITY_UNAVAILABLE"]' "${work}/identity-probe.json"
  status="$(curl --silent --show-error --max-time 12 --cacert "${config}/ca.pem" \
    --output "${work}/identity-login.json" --write-out '%{http_code}' "${url}/auth/login")"
  [[ "${status}" == 503 ]]
  grep -Fq 'IDENTITY_PROVIDER_UNAVAILABLE' "${work}/identity-login.json"
  "${compose[@]}" start identity
  for _ in $(seq 1 45); do
    if "${compose[@]}" exec -T writer dotnet claimgrind-server.dll probe identity >/dev/null; then
      echo 'Local readiness survived cold discovery failure and the issuer recovered without restarting the writer.'
      return 0
    fi
    sleep 2
  done
  return 1
}

verify_database_owner
verify_database_network
verify_database_containers
verify_realm_import
verify_front_isolation
verify_front_egress
verify_socket_directory
verify_owner_commands
verify_paused_readiness
verify_witness_readiness
verify_cold_identity_dependency
verify_container_settings postgres 512
verify_container_settings witness 256
verify_container_settings writer 1024
verify_container_settings web 1024
verify_front_tls
verify_client_share
verify_privileged_refusal
verify_container_settings identity 512
verify_container_settings identity-db 256
verify_container_settings identity-import 512
# Administration runs only as a one-off; keep one stopped run to inspect its settings.
administration_probe="${evaluation_project}-administration-settings"
"${compose[@]}" run --no-deps -T --name "${administration_probe}" administration status >/dev/null
verify_container_settings administration 256 "${administration_probe}"
docker rm "${administration_probe}" >/dev/null

"${compose[@]}" down --timeout 20
start
restarted_installation="$(set -e; installation_id INITIALIZATION_SKIPPED)"
[[ "${restarted_installation}" == "${first_installation}" ]]

echo "Compose restart smoke passed: the installation survived down and up."

# Start the production template with this checkout's exact final image and the disposable
# identity and witness on the evaluation network. No registry image is fetched or published.
# Its business zone observes daylight saving, so initialization reads the image's time-zone data.
"${compose[@]}" stop web writer
qualification_network="${evaluation_project}-qualification-dependencies"
qualification_network_id="$(docker network create "${qualification_network}")"
qualification_witness="$("${compose[@]}" ps --quiet witness)"
qualification_identity="$("${compose[@]}" ps --quiet identity)"
docker network connect --alias witness "${qualification_network_id}" "${qualification_witness}"
docker network connect --alias identity.localhost "${qualification_network_id}" "${qualification_identity}"
web_image="${evaluation_project}-runtime"
production_override="${work}/production.override.yaml"
cat >"${production_override}" <<YAML
services:
  administration:
    image: ${web_image}
    pull_policy: never
    # The evaluation connection names its trust root and client certificate at the evaluation paths.
    volumes:
      - "${config}/ca.pem:/etc/claimgrind/ca.pem:ro"
      - "${config}/administration/admin.pem:/etc/claimgrind/admin.pem:ro"
      - "${config}/administration/admin.key:/etc/claimgrind/admin.key:ro"
      - "${config}/administration/witness-admin.pem:/etc/claimgrind/witness-admin.pem:ro"
      - "${config}/administration/witness-admin.key:/etc/claimgrind/witness-admin.key:ro"
    networks: [database, evaluation]
  writer:
    image: ${web_image}
    pull_policy: never
    environment:
      CLAIMGRIND_OIDC_CA_CERT_FILE: /etc/claimgrind/runtime/ca.pem
    networks: [default, database, evaluation]
  web:
    image: ${web_image}
    pull_policy: never
    environment:
      CLAIMGRIND_WEB_PROBE_CA_CERT_FILE: /etc/claimgrind/front/ca.pem
networks:
  evaluation:
    external: true
    name: ${qualification_network}
YAML
production+=(-f "${production_override}")
"${production[@]}" up --wait --wait-timeout 120 -d postgres
owner_subject="$(sed -n 's/^CLAIMGRIND_OWNER_SUBJECT=//p' "${config}/compose.env")"
"${production[@]}" --profile administration run --rm administration initialize Europe/Riga \
  --owner-issuer "https://identity.localhost:${identity_port}/realms/claimgrind" \
  --owner-subject "${owner_subject}" --owner-name 'Synthetic production-template owner' \
  --owner-role CASE_HANDLER --owner-role PAYMENT_RECORDER --owner-role DATA_STEWARD
"${production[@]}" up --wait --wait-timeout 180 -d web
curl --fail --silent --show-error --max-time 15 --cacert "${config}/ca.pem" \
  "${CLAIMGRIND_PRODUCTION_SMOKE_ORIGIN}/health/ready"
"${production[@]}" exec -T writer dotnet claimgrind-server.dll probe recovery
# Test the complete omission against the evaluator's exact packaged executable.
production_web="$("${production[@]}" ps --quiet web)"
missing_lazy="${work}/missing-lazy"
mkdir -m 755 "${missing_lazy}"
docker cp "${production_web}:/app/wwwroot/." "${missing_lazy}/"
python3 - "${missing_lazy}" <<'PYTHON'
import json
from pathlib import Path
import sys

root = Path(sys.argv[1])
manifest = root / "public-assets.json"
inventory = json.loads(manifest.read_bytes())
html = (root / "index.html").read_text()
lazy, = (path for path in inventory["graph"] if "/assets/workspace~RecoveryPanel-" in path)
assert lazy not in html
assert any(lazy in dependencies for dependencies in inventory["graph"].values())
(root / lazy.lstrip("/")).unlink()
del inventory["graph"][lazy]
for dependencies in inventory["graph"].values():
    if lazy in dependencies:
        dependencies.remove(lazy)
inventory["assets"] = [asset for asset in inventory["assets"] if asset["path"] != lazy]
manifest.write_text(json.dumps(inventory))
PYTHON
if docker run --rm --network none --entrypoint dotnet \
    --mount "type=bind,source=${missing_lazy},target=/qa,readonly" "${web_image}" \
    /app/claimgrind-server.dll validate-browser-assets /qa > "${work}/missing-lazy.json" 2>&1; then
  echo "The packaged server admitted a wholly omitted lazy module." >&2
  exit 1
fi
grep -Fq '"code":"ASSETS_MISSING"' "${work}/missing-lazy.json"
echo "The packaged server refused a wholly omitted lazy module."
(cd "${build_source}/web" && npm ci && npm exec -- playwright install chromium)
node "${build_source}/web/e2e/production-image-smoke.mjs" \
  "${CLAIMGRIND_PRODUCTION_SMOKE_ORIGIN}" "${config}/owner-login.password"
echo "Production template boot, session handshake, lazy entry and viewer checks passed."

# Runs one statement in the identity database as its administrator.
identity_database() {
  "${compose[@]}" exec -T identity-db psql -XqwAt -v ON_ERROR_STOP=1 -h /var/run/postgresql \
    -U postgres -d keycloak -c "$1"
}

identity_event_rows() {
  identity_database 'SELECT count(*) FROM event_entity'
}

# The live realm's session maximum in seconds, and how many sessions it holds, offline ones included.
session_maximum() {
  "${compose[@]}" exec -T identity-db psql -XwAt -h /var/run/postgresql -U postgres -d keycloak \
    -c "SELECT sso_max_lifespan FROM realm WHERE name='claimgrind'"
}

realm_sessions() {
  "${compose[@]}" exec -T identity-db psql -XwAt -h /var/run/postgresql -U postgres -d keycloak \
    -c "SELECT count(*) FROM offline_user_session s JOIN realm r ON r.id=s.realm_id WHERE r.name='claimgrind'"
}

require_session_maximum() {
  local actual
  actual="$(session_maximum)"
  if [[ "${actual}" != "$1" ]]; then
    printf '%s has a session maximum of %s seconds, not %s.\n' "$2" "${actual}" "$1" >&2
    return 1
  fi
}

# Writes the live realm, without its people, to a private file. A second Keycloak process reads the
# database; it needs a management port of its own.
export_realm() {
  # shellcheck disable=SC2016 # Expanded by the shell in the container.
  (umask 077; "${compose[@]}" exec -T identity bash -c 'set -euo pipefail; umask 077
    directory="$(mktemp -d /tmp/realm-export.XXXXXXXX)"; trap '"'"'rm -rf -- "${directory}"'"'"' EXIT
    /opt/keycloak/bin/kc.sh --config-file=/etc/claimgrind-identity/keycloak.conf export --optimized \
      --http-management-host=127.0.0.1 --http-management-port=9001 \
      --realm claimgrind --users skip --dir "${directory}" >&2
    cat "${directory}/claimgrind-realm.json"' >"$1" 2>"${work}/realm-export.log") || {
    cat "${work}/realm-export.log" >&2
    return 1
  }
}

identity_events=(node "${build_source}/deployment/list-identity-events.mjs" "${config}")

# The provider's record of the sign-ins above, read by the command that operators use. It must fail
# here when an upgrade changes the provider's tables.
verify_identity_events() {
  local events="${work}/identity-events.log" text status listed before after docker_path
  "${identity_events[@]}" --user owner >"${events}"
  # The first sign-in replaced the password and enrolled an authenticator app.
  for text in ' LOGIN .*name="owner"' ' UPDATE_CREDENTIAL .*credential_type="password"' \
      ' UPDATE_CREDENTIAL .*credential_type="otp"'; do
    grep -Eq "${text}" "${events}" || {
      printf 'The provider recorded no event like %s.\n' "${text}" >&2
      cut -d ' ' -f 1,2 "${events}" >&2
      return 1
    }
  done
  # Failed sign-ins need no account, so they must leave nothing that could fill the database.
  before="$(identity_event_rows)"
  node "${build_source}/web/e2e/failed-sign-ins-smoke.mjs" \
    "https://identity.localhost:${identity_port}" 50
  after="$(identity_event_rows)"
  if [[ "${before}" != "${after}" ]]; then
    printf 'Failed sign-ins of unknown names left %s event rows, after %s.\n' "${after}" "${before}" >&2
    return 1
  fi
  if "${identity_events[@]}" --user "x'; DROP TABLE event_entity; --" >"${events}" 2>&1 ||
      ! grep -Fq 'The realm has nobody with that user name.' "${events}"; then
    printf 'The event list did not take a hostile user name as a name.\n' >&2
    cat "${events}" >&2
    return 1
  fi
  "${identity_events[@]}" --limit 1 >"${events}" 2>&1
  listed="$(grep -c '^20' "${events}" || true)"
  if [[ "${listed}" != 1 ]] ||
      ! grep -Fq 'Only the newest 1 events are listed; there are older ones.' "${events}"; then
    printf 'The event list did not say that it was cut off.\n' >&2
    cat "${events}" >&2
    return 1
  fi
  "${identity_events[@]}" --since 2100-01-01 >"${events}" 2>&1
  grep -Fxq 'No recorded event matches.' "${events}"
  if grep -Fq 'they are off' "${events}"; then
    printf 'The event list calls a recording realm silent.\n' >&2
    return 1
  fi
  # What people choose must not reach the terminal as control characters.
  identity_database "UPDATE event_entity SET details_json_long_value=json_build_object(
      'credential_user_label', E'one\ntwo\u001b[2J\u202Ethree')::text
    WHERE type='UPDATE_CREDENTIAL'" >/dev/null
  "${identity_events[@]}" --user owner >"${events}"
  if ! grep -Fq 'credential_user_label="one\ntwo\u001b[2J\u{202e}three"' "${events}"; then
    printf 'The event list did not escape a label.\n' >&2
    cat -v "${events}" >&2
    return 1
  fi
  # The same command with a write for its statements: PostgreSQL itself must refuse.
  mkdir "${work}/writing"
  docker_path="$(command -v docker)"
  printf '#!/usr/bin/env bash\nexec %q "$@" <<<"DELETE FROM event_entity;"\n' "${docker_path}" \
    >"${work}/writing/docker"
  chmod 700 "${work}/writing/docker"
  if PATH="${work}/writing:${PATH}" "${identity_events[@]}" >"${events}" 2>&1 ||
      ! grep -Fq 'cannot execute DELETE in a read-only transaction' "${events}"; then
    printf 'The event list could have changed the identity database.\n' >&2
    cat "${events}" >&2
    return 1
  fi
  # A column that an upgrade renamed is named instead of read as nothing.
  identity_database 'ALTER TABLE event_entity RENAME COLUMN ip_address TO address' >/dev/null
  status=0
  "${identity_events[@]}" >"${events}" 2>&1 || status=$?
  identity_database 'ALTER TABLE event_entity RENAME COLUMN address TO ip_address' >/dev/null
  if [[ "${status}" == 0 ]] ||
      ! grep -Fq 'Missing or changed: event_entity.ip_address.' "${events}"; then
    printf 'The event list did not refuse a changed table.\n' >&2
    cat "${events}" >&2
    return 1
  fi
  echo 'The provider records sign-ins and changed factors, no failed sign-in of an unknown name, and lists them escaped, bounded and by person.'
}

# Before the checks below remove the realm that the first import wrote.
require_session_maximum 28800 "A new realm"
export_realm "${work}/fresh-realm.json"
verify_identity_events

# Last, because it discards the identity database: the realm file was consumed by the first
# import, so an identity database lost under a kept configuration must keep the identity service,
# and so the writer and the front, from reporting healthy, and say why.
verify_lost_realm_refused() {
  local identity status
  # A restart keeps the container: the realm marker must not outlive the start that wrote it.
  identity="$("${compose[@]}" ps --quiet identity)"
  docker exec "${identity}" test -e /tmp/claimgrind-realm-present
  "${compose[@]}" rm --stop --force identity-db >/dev/null
  docker volume rm "${evaluation_project}_identity-data" >/dev/null
  "${compose[@]}" up --detach --wait --wait-timeout 300 identity-db >/dev/null
  docker restart "${identity}" >/dev/null
  status=starting
  for _ in $(seq 1 150); do
    status="$(docker inspect --format '{{.State.Health.Status}}' "${identity}")"
    [[ "${status}" == starting ]] || break
    sleep 2
  done
  if [[ "${status}" != unhealthy ]]; then
    printf 'A restarted identity service without its realm was %s, not unhealthy.\n' "${status}" >&2
    return 1
  fi
  if ! docker inspect --format '{{range .State.Health.Log}}{{println .Output}}{{end}}' "${identity}" \
      | grep -F 'The identity database holds no claimgrind realm.' >/dev/null; then
    printf 'The restarted identity service did not name the missing realm.\n' >&2
    return 1
  fi
  echo 'An identity service restarted after its database lost the realm stays unhealthy and names it.'
  "${compose[@]}" rm --stop --force identity identity-db >/dev/null
  docker volume rm "${evaluation_project}_identity-data" >/dev/null
  if "${compose[@]}" up --detach --wait --wait-timeout 300 identity > "${work}/lost-realm.log" 2>&1; then
    printf 'An identity database without the realm reported healthy.\n' >&2
    return 1
  fi
  identity="$("${compose[@]}" ps --all --quiet identity)"
  status="$(docker inspect --format '{{.State.Health.Status}}' "${identity}")"
  if [[ "${status}" != unhealthy ]]; then
    printf 'The identity service without its realm was %s, not unhealthy.\n' "${status}" >&2
    return 1
  fi
  if ! docker inspect --format '{{range .State.Health.Log}}{{println .Output}}{{end}}' "${identity}" \
      | grep -F 'The identity database holds no claimgrind realm.' >/dev/null; then
    printf 'The unhealthy identity service did not name the missing realm.\n' >&2
    return 1
  fi
  echo 'An identity database lost under a kept configuration stays unhealthy and names the missing realm.'
}

verify_lost_realm_refused

setup_clients() {
  "${compose[@]}" exec -T identity-db psql -XwAt -h /var/run/postgresql -U postgres -d keycloak \
    -c "SELECT count(*) FROM client WHERE client_id LIKE 'claimgrind-setup-%'"
}

# Only the run on a realm that records failed sign-ins warns, and of nothing else.
require_update_warning() {
  local expected=0 warned lines
  if [[ "$1" == 3600 ]]; then expected=1; fi
  warned="$(grep -c '^The realm records failed sign-ins' "$2" || true)"
  lines="$(grep -c '' "$2" || true)"
  if [[ "${warned}" != "${expected}" || "${lines}" != "${expected}" ]]; then
    printf 'The realm update did not warn as expected:\n' >&2
    cat "$2" >&2
    return 1
  fi
}

# update-identity-realm.mjs brings a live provider's realm to the one a first import writes. Start from
# the realm as releases up to 0.3.0 wrote it, stop one run where it does most harm, with its
# administration client created, and require the next run to finish the change and leave no such client.
verify_prior_realm_updated() {
  local prior="${work}/prior-owner" update="${build_source}/deployment/update-identity-realm.mjs"
  local provider="https://identity.localhost:${identity_port}" interrupted status=0 left=0 run rows
  mkdir -m 700 "${prior}"
  python3 - "${work}/realm.json" "${prior}" <<'PYTHON'
import json
from pathlib import Path
import sys

realm = json.loads(Path(sys.argv[1]).read_bytes())
prior = Path(sys.argv[2])
del realm["ssoSessionMaxLifespan"]
for key in ("eventsEnabled", "eventsExpiration", "enabledEventTypes", "adminEventsEnabled",
            "adminEventsDetailsEnabled"):
    del realm[key]
# Setting the expiry of operator events must keep an attribute that an operator added.
realm["attributes"] = {"operatorNote": "synthetic"}
# An operator's own flow that has the name of a nested one of ours.
realm["authenticationFlows"] = [{
    "alias": "claimgrind second factor", "providerId": "basic-flow", "topLevel": True,
    "builtIn": False, "authenticationExecutions": [],
}]
for client in realm["clients"]:
    for key in ("authenticationFlowBindingOverrides", "defaultClientScopes", "optionalClientScopes"):
        client.pop(key, None)
(prior / "claimgrind.json").write_text(json.dumps(realm))
login = prior / "owner-login.password"
login.touch(mode=0o600)
login.write_text(realm["users"][0]["credentials"][0]["value"] + "\n")
PYTHON
  "${compose[@]}" rm --stop --force identity identity-import identity-db >/dev/null
  docker volume rm "${evaluation_project}_identity-data" >/dev/null
  docker run --rm --network none --user 0 --entrypoint install \
    --mount "type=bind,source=${prior},target=/prior,readonly" \
    --mount "type=bind,source=${config}/identity-import,target=/import" \
    "${postgres_image}" -o 1000 -g 1000 -m 600 /prior/claimgrind.json /import/claimgrind.json
  "${compose[@]}" up --detach --wait --wait-timeout 300 identity >/dev/null
  node "${build_source}/web/e2e/prior-realm-smoke.mjs" "${provider}" \
    "${CLAIMGRIND_PRODUCTION_SMOKE_ORIGIN}" "${prior}" reused
  require_session_maximum 36000 "A realm from an earlier release"
  left="$(realm_sessions)"
  if [[ "${left}" == 0 ]]; then
    printf 'The sign-in at the earlier realm left no session for the script to end.\n' >&2
    return 1
  fi

  export_realm "${work}/prior-realm.json"
  if python3 "${build_source}/eng/identity-realm-difference.py" "${work}/fresh-realm.json" \
      "${work}/prior-realm.json" >"${work}/realm-difference.log"; then
    printf 'The comparison found no difference between a new realm and one from an earlier release.\n' >&2
    return 1
  fi

  if node "${update}" "${config}" >"${work}/refused.log" 2>&1 ||
      ! grep -Fq 'already named: claimgrind second factor.' "${work}/refused.log" ||
      ! grep -Fq 'The update is not finished, and earlier sign-ins still work.' "${work}/refused.log"; then
    printf 'The realm update did not refuse a flow name that another flow has.\n' >&2
    cat "${work}/refused.log" >&2
    return 1
  fi
  "${compose[@]}" exec -T identity-db psql -XqwAt -h /var/run/postgresql -U postgres -d keycloak \
    -c "DELETE FROM authentication_flow WHERE alias='claimgrind second factor'"
  "${compose[@]}" restart identity >/dev/null
  "${compose[@]}" up --detach --wait --wait-timeout 300 identity >/dev/null

  node "${update}" "${config}" >"${work}/interrupted.log" 2>&1 &
  interrupted=$!
  for _ in $(seq 1 300); do
    left="$(setup_clients)"
    [[ "${left}" == 0 ]] || break
    sleep 0.1
  done
  kill -KILL "${interrupted}"
  wait "${interrupted}" || status=$?
  left="$(setup_clients)"
  if [[ "${status}" == 0 || "${left}" != 1 ]]; then
    printf 'The interrupted run exited %s and left %s administration clients, not one.\n' "${status}" "${left}" >&2
    return 1
  fi

  # The first run finishes the interrupted change. The second keeps a maximum the operator lowered, and
  # events and an expiry they chose, and replaces a sign-in flow whose second factor is switched off
  # (requirement 3).
  for run in 28800 3600; do
    if [[ "${run}" == 3600 ]]; then
      "${compose[@]}" exec -T identity-db psql -XqwAt -h /var/run/postgresql -U postgres -d keycloak \
        -c "UPDATE realm SET sso_max_lifespan=3600 WHERE name='claimgrind'" \
        -c "UPDATE authentication_execution SET requirement=3 WHERE authenticator='auth-otp-form'
            AND flow_id IN (SELECT id FROM authentication_flow WHERE alias='claimgrind second factor')" \
        -c "UPDATE realm SET events_expiration=2592000 WHERE name='claimgrind'" \
        -c "DELETE FROM realm_enabled_event_types WHERE value='LOGOUT'
            AND realm_id=(SELECT id FROM realm WHERE name='claimgrind')" \
        -c "INSERT INTO realm_enabled_event_types (realm_id, value)
            SELECT id, 'LOGIN_ERROR' FROM realm WHERE name='claimgrind'"
      "${compose[@]}" restart identity >/dev/null
      "${compose[@]}" up --detach --wait --wait-timeout 300 identity >/dev/null
    fi
    node "${update}" "${config}" 2>"${work}/update-warnings.log"
    require_update_warning "${run}" "${work}/update-warnings.log"
    require_session_maximum "${run}" "The updated realm"
    left="$(realm_sessions)"
    if [[ "${left}" != 0 ]]; then
      printf 'The realm update left %s sessions in the realm.\n' "${left}" >&2
      return 1
    fi
    left="$(setup_clients)"
    if [[ "${left}" != 0 ]]; then
      printf 'The realm update left %s administration clients.\n' "${left}" >&2
      return 1
    fi
    node "${build_source}/web/e2e/prior-realm-smoke.mjs" "${provider}" \
      "${CLAIMGRIND_PRODUCTION_SMOKE_ORIGIN}" "${prior}" fresh
    export_realm "${work}/updated-realm.json"
    python3 - "${work}/updated-realm.json" "${run}" <<'PYTHON'
import json
from pathlib import Path
import sys

path = Path(sys.argv[1])
realm = json.loads(path.read_bytes())
assert realm["attributes"].pop("operatorNote") == "synthetic", "The operator's attribute is gone."
if sys.argv[2] == "3600":
    # What the operator chose stays, and is not a difference.
    assert realm["eventsExpiration"] == 2_592_000, "The operator's expiry is gone."
    realm["enabledEventTypes"].remove("LOGIN_ERROR")
    realm["ssoSessionMaxLifespan"] = 28_800
    realm["eventsExpiration"] = 7_776_000
path.write_text(json.dumps(realm))
PYTHON
    python3 "${build_source}/eng/identity-realm-difference.py" "${work}/fresh-realm.json" \
      "${work}/updated-realm.json" || {
      printf 'The updated realm differs from a new one.\n' >&2
      return 1
    }
  done
  # The updates changed the realm after they had switched the recording on, as an operator would.
  "${identity_events[@]}" --limit 10000 >"${work}/operator-events.log"
  if ! grep -Eq ' OPERATOR_[A-Z_]+ .*operatorClient="[^"]+".* changed="[^"]+"' "${work}/operator-events.log"; then
    printf 'The event list shows no change by an operator.\n' >&2
    cut -d ' ' -f 1,2 "${work}/operator-events.log" >&2
    return 1
  fi
  # The control for the failed sign-ins above: this realm keeps them, as its operator chose.
  left="$(identity_event_rows)"
  node "${build_source}/web/e2e/failed-sign-ins-smoke.mjs" "${provider}" 3
  rows="$(identity_event_rows)"
  if (( rows != left + 3 )); then
    printf 'A realm that records failed sign-ins did not record three of them.\n' >&2
    return 1
  fi
  echo 'Once updated, a realm from an earlier release equals a new one: it asks for credentials at every sign-in, ends sessions within 8 hours, gives no offline tokens and holds no earlier session.'
}

verify_prior_realm_updated
