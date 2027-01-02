#!/usr/bin/env bash
# The register and the witness accept the hybrid post-quantum key exchange alone: the running writer and
# administration reach both, and a client without that group is refused. Administration offers nothing
# else, and ClaimGrind itself no TLS version before 1.3. The control is a server that an operator set up
# without either: it must be refused, and get past the handshake once it has the setting.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

hybrid=X25519MLKEM768
classical=X25519
"${administration[@]}" verify || fail 'Administration did not reach both the register and the witness.'

printf '%s\n' 'openssl_conf = library' '[library]' 'ssl_conf = tls' '[tls]' 'system_default = limits' \
  '[limits]' "Groups = ${classical}" >"${work}/classical.cnf"
database="$("${evaluation[@]}" ps --quiet postgres)"
database_image="$(docker inspect --format '{{.Config.Image}}' "${database}")"
database_network="$(networks_of "${database}")"
cp "${config}/ca.pem" "${work}/probe-ca.pem"
chmod 0644 "${work}/probe-ca.pem" "${work}/classical.cnf"
# login HOST DATABASE ROLE [OPTION...]: the role that the server admits, or REFUSED after the error.
login() {
  local host="$1" name="$2" role="$3"
  shift 3
  docker run --rm --pull never --network "${database_network}" --user postgres --read-only \
    --cap-drop ALL --security-opt no-new-privileges "$@" \
    --volume "${work}/classical.cnf:/run/classical.cnf:ro" --volume "${work}/probe-ca.pem:/run/claimgrind-ca.pem:ro" \
    --volume "${config}/${host}/runtime.password:/run/claimgrind-password:ro" \
    --entrypoint /bin/bash "${database_image}" -euc '
      PGPASSWORD="$(< /run/claimgrind-password)"
      export PGPASSWORD
      exec psql -XwAt "$1" -c "SELECT current_user"
    ' login "host=${host} dbname=${name} user=${role} sslmode=verify-full sslrootcert=/run/claimgrind-ca.pem connect_timeout=5" 2>&1 ||
    printf 'REFUSED\n'
}
# hybrid_alone HOST DATABASE ROLE: one client, admitted as it is and refused without the hybrid group.
hybrid_alone() {
  local answer
  answer="$(login "$@")"
  [[ "${answer}" == "$3" ]] || fail "$1 did not admit its login: ${answer}"
  answer="$(login "$@" --env OPENSSL_CONF=/run/classical.cnf)"
  [[ "${answer}" == *'handshake failure'*REFUSED ]] ||
    fail "$1 did not refuse the handshake of a client without ${hybrid}: ${answer}"
}
hybrid_alone postgres claimgrind claimgrind_runtime
hybrid_alone witness witness claimgrind_witness_runtime

control="${evaluation_project}-key-exchange-control"
remove_control() {
  docker rm --force --volumes "${control}" >/dev/null 2>&1 || true
  docker network rm "${control}" >/dev/null 2>&1 || true
}
trap remove_control EXIT
docker network create --internal "${control}" >/dev/null
docker run --detach --pull never --name "${control}" --network "${control}" --network-alias postgres \
  --user 999:999 --read-only --tmpfs /tmp:rw,noexec,nosuid,nodev,size=256m,uid=999,gid=999,mode=0700 \
  --cap-drop ALL --security-opt no-new-privileges \
  --volume "${config}/postgres:/etc/claimgrind-postgres:ro" --entrypoint /bin/bash "${database_image}" -euc '
    initdb --pgdata /tmp/control --auth-local trust --auth-host scram-sha-256 >/dev/null
    exec postgres -D /tmp/control -c "listen_addresses=*" -c unix_socket_directories=/tmp -c ssl=on \
      -c ssl_cert_file=/etc/claimgrind-postgres/server.pem -c ssl_key_file=/etc/claimgrind-postgres/server.key
  ' >/dev/null
control_query=(docker exec "${control}" psql -XwqAt -h /tmp -d postgres -c)
cat >"${work}/control.yaml" <<YAML
services:
  administration:
    networks: !override [control]
networks:
  control:
    external: true
    name: ${control}
YAML
# refused_with FAULT WORDS [OPTION...]: administration fails with the fault, and the server logs why.
refused_with() {
  local fault="$1" words="$2" since log
  shift 2
  since="$(docker logs "${control}" 2>&1 | wc -l)"
  if "${evaluation[@]}" -f "${work}/control.yaml" run --rm --no-deps -T "$@" \
      administration verify >"${work}/control.out" 2>&1; then
    fail 'Administration verified a server that holds no register.'
  fi
  log="$(docker logs "${control}" 2>&1 | tail -n "+$((since + 1))")"
  if ! grep -Fq "${words}" <<<"${log}" || ! grep -Fq "\"${fault}\"" "${work}/control.out"; then
    printf 'Expected "%s" in the log of the control server and %s from administration, not:\n%s\n' \
      "${words}" "${fault}" "${log}" >&2
    cat "${work}/control.out" >&2
    exit 1
  fi
}
# settings NAME VALUE: the control server applies the setting.
settings() {
  local name="$1" value="$2" current=''
  "${control_query[@]}" "ALTER SYSTEM SET ${name} = '${value}'"
  "${control_query[@]}" 'SELECT pg_reload_conf()' >/dev/null
  for _ in $(seq 1 20); do
    current="$("${control_query[@]}" "SHOW ${name}")"
    [[ "${current}" == "${value}" ]] && return
    sleep 0.5
  done
  fail "The control server kept ${name} at ${current}."
}
for _ in $(seq 1 60); do
  "${control_query[@]}" 'SELECT 1' >/dev/null 2>&1 && break
  sleep 0.5
done
groups="$("${control_query[@]}" 'SHOW ssl_groups')"
[[ "${groups}" != *"${hybrid}"* ]] ||
  fail "PostgreSQL offers ${groups} by itself now, so this control shows nothing."
refused_with UNSAFE_TRANSPORT 'no suitable'
# Without its own limit on the key exchange, administration still refuses a server that has TLS 1.2 only.
any_group=(--env OPENSSL_CONF=/etc/ssl/openssl.cnf)
refused_with CONNECTION_REJECTED 'no pg_hba.conf entry' "${any_group[@]}"
settings ssl_max_protocol_version TLSv1.2
refused_with UNSAFE_TRANSPORT 'could not accept SSL connection' "${any_group[@]}"
settings ssl_max_protocol_version TLSv1.3
settings ssl_groups "${hybrid}"
# Past the handshake, the server has no rule that admits the client.
refused_with CONNECTION_REJECTED 'no pg_hba.conf entry'
passed 'Both databases accept the hybrid key exchange alone, and administration refuses a server without it or with TLS 1.2 only.'
