#!/usr/bin/env bash
# Administration reaches the register and the witness when it allows only the hybrid post-quantum key
# exchange, and a client without that group still connects. The control is a server that lacks only the
# setting ssl_groups: it must refuse the same administration client, which shows that the client's limit
# takes effect, and admit its handshake once it has the setting.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

hybrid=X25519MLKEM768
classical=X25519
for group in "${hybrid}" "${classical}"; do
  printf '%s\n' 'openssl_conf = library' '[library]' 'ssl_conf = tls' '[tls]' 'system_default = limits' \
    '[limits]' "Groups = ${group}" >"${work}/${group}.cnf"
  chmod 0644 "${work}/${group}.cnf"
done
limits=/run/claimgrind-key-exchange.cnf
hybrid_only=(--volume "${work}/${hybrid}.cnf:${limits}:ro" --env "OPENSSL_CONF=${limits}")

"${evaluation[@]}" run --rm --no-deps -T "${hybrid_only[@]}" administration verify ||
  fail "Administration limited to ${hybrid} did not reach both the register and the witness."

database="$("${evaluation[@]}" ps --quiet postgres)"
database_image="$(docker inspect --format '{{.Config.Image}}' "${database}")"
database_network="$(networks_of "${database}")"
cp "${config}/ca.pem" "${work}/probe-ca.pem"
chmod 0644 "${work}/probe-ca.pem"
# classical_login HOST DATABASE ROLE
classical_login() {
  local admitted
  admitted="$(docker run --rm --pull never --network "${database_network}" --user postgres --read-only \
    --cap-drop ALL --security-opt no-new-privileges --env "OPENSSL_CONF=${limits}" \
    --volume "${work}/${classical}.cnf:${limits}:ro" --volume "${work}/probe-ca.pem:/run/claimgrind-ca.pem:ro" \
    --volume "${config}/$1/runtime.password:/run/claimgrind-password:ro" \
    --entrypoint /bin/bash "${database_image}" -euc '
      PGPASSWORD="$(< /run/claimgrind-password)"
      export PGPASSWORD
      exec psql -XwAt "$1" -c "SELECT current_user"
    ' login "host=$1 dbname=$2 user=$3 sslmode=verify-full sslrootcert=/run/claimgrind-ca.pem connect_timeout=5")"
  [[ "${admitted}" == "$3" ]] || fail "$1 did not admit a client limited to ${classical}."
}
classical_login postgres claimgrind claimgrind_runtime
classical_login witness witness claimgrind_witness_runtime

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
      -c ssl_cert_file=/etc/claimgrind-postgres/server.pem -c ssl_key_file=/etc/claimgrind-postgres/server.key \
      -c ssl_min_protocol_version=TLSv1.3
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
# refused_with WORDS: administration, limited to the hybrid group, fails, and the server logs why.
refused_with() {
  local since log
  since="$(docker logs "${control}" 2>&1 | wc -l)"
  if "${evaluation[@]}" -f "${work}/control.yaml" run --rm --no-deps -T "${hybrid_only[@]}" \
      administration verify >"${work}/control.out" 2>&1; then
    fail 'Administration verified a server that holds no register.'
  fi
  log="$(docker logs "${control}" 2>&1 | tail -n "+$((since + 1))")"
  if ! grep -Fq "$1" <<<"${log}"; then
    printf 'The control server did not log "%s" but:\n%s\n' "$1" "${log}" >&2
    cat "${work}/control.out" >&2
    exit 1
  fi
}
for _ in $(seq 1 60); do
  "${control_query[@]}" 'SELECT 1' >/dev/null 2>&1 && break
  sleep 0.5
done
groups="$("${control_query[@]}" 'SHOW ssl_groups')"
[[ "${groups}" != *"${hybrid}"* ]] ||
  fail "PostgreSQL offers ${groups} by itself now, so this control shows nothing."
refused_with 'no suitable'
"${control_query[@]}" "ALTER SYSTEM SET ssl_groups = '${hybrid}:${classical}'"
"${control_query[@]}" 'SELECT pg_reload_conf()' >/dev/null
for _ in $(seq 1 20); do
  groups="$("${control_query[@]}" 'SHOW ssl_groups')"
  [[ "${groups}" == "${hybrid}:${classical}" ]] && break
  sleep 0.5
done
# Past the handshake, the server has no rule that admits the client.
refused_with 'no pg_hba.conf entry'
passed 'Administration reached both databases with the hybrid key exchange alone, a client without it still connects, and a server without the setting refuses administration.'
