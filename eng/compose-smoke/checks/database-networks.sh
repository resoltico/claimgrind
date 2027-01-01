#!/usr/bin/env bash
# The databases are on internal networks that only their own clients join, and each server admits only
# its own logins, over TLS 1.3, to its own database. Each records who connected.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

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

database="$("${evaluation[@]}" ps --quiet postgres)"
database_network="$(networks_of "${database}")"
witness="$("${evaluation[@]}" ps --quiet witness)"
witness_networks="$(networks_of "${witness}")"
writer="$("${evaluation[@]}" ps --quiet writer)"
writer_networks="$(networks_of "${writer}")"
web="$("${evaluation[@]}" ps --quiet web)"
web_networks="$(networks_of "${web}")"
identity="$("${evaluation[@]}" ps --quiet identity)"
identity_networks="$(networks_of "${identity}")"
if [[ ! "${database_network}" =~ ^[0-9a-f]{64}$ ]] || ! grep -Fqx "${database_network}" <<<"${writer_networks}" \
    || [[ "${witness_networks}" != "${database_network}" ]]; then
  printf 'The database, witness and writer must share one storage network.\n' >&2
  exit 1
fi
internal="$(docker network inspect --format '{{.Internal}}' "${database_network}")"
if [[ "${internal}" != true ]]; then
  printf 'The storage network must be internal.\n' >&2
  exit 1
fi
if grep -Fqx "${database_network}" <<<"${web_networks}"; then
  printf 'The Web front must not reach the database network.\n' >&2
  exit 1
fi
if grep -Fqx "${database_network}" <<<"${identity_networks}"; then
  printf 'The identity provider must not reach the database network.\n' >&2
  exit 1
fi
identity_db="$("${evaluation[@]}" ps --quiet identity-db)"
identity_db_network="$(networks_of "${identity_db}")"
identity_db_internal=false
if [[ "${identity_db_network}" =~ ^[0-9a-f]{64}$ ]]; then
  identity_db_internal="$(docker network inspect --format '{{.Internal}}' "${identity_db_network}")"
fi
if [[ ! "${identity_db_network}" =~ ^[0-9a-f]{64}$ ]] || ! grep -Fqx "${identity_db_network}" <<<"${identity_networks}" \
    || grep -Fqx "${identity_db_network}" <<<"${writer_networks}" \
    || [[ "${identity_db_internal}" != true ]]; then
  printf 'Only the identity provider may reach its database, on an internal network.\n' >&2
  exit 1
fi
# The front and the provider meet on a network of their own, and nobody else is on it.
sign_out_network="$(grep -Fx "${web_networks}" <<<"${identity_networks}" || true)"
sign_out_internal=false
if [[ "${sign_out_network}" =~ ^[0-9a-f]{64}$ ]]; then
  sign_out_internal="$(docker network inspect --format '{{.Internal}}' "${sign_out_network}")"
fi
if [[ "${sign_out_internal}" != true ]]; then
  printf 'The front and the identity provider must share exactly one network, an internal one.\n' >&2
  exit 1
fi
sign_out_members="$(docker network inspect --format '{{range $id, $value := .Containers}}{{println $id}}{{end}}' \
  "${sign_out_network}" | sed '/^$/d' | sort)"
expected_members="$(printf '%s\n' "${web}" "${identity}" | sort)"
if [[ "${sign_out_members}" != "${expected_members}" ]]; then
  printf 'Only the front and the identity provider may join the sign-out network.\n' >&2
  exit 1
fi
echo 'The storage network is internal; only the writer joins it beside the databases.'
echo 'The identity provider reaches the front on an internal network that nobody else joins.'
echo 'The identity database is on its own internal network with the identity provider alone.'
database_image="$(docker inspect --format '{{.Config.Image}}' "${database}")"
# The probe runs as postgres so it can read the private password bind. Only its CA is public.
cp "${config}/ca.pem" "${work}/probe-ca.pem"
chmod 0644 "${work}/probe-ca.pem"

# The schema owner has no login; administration is admitted only with its client certificate,
# which the administration service presents in register-maintenance.sh.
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
server_log="$(docker logs "${database}" 2>&1)"
grep -Fq 'connection authorized: user=claimgrind_runtime' <<<"${server_log}"
server_log="$(docker logs "${witness}" 2>&1)"
grep -Fq 'connection authorized: user=claimgrind_witness_runtime' <<<"${server_log}"
passed 'Both servers log authenticated and authorized connections.'
