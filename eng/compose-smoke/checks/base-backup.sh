#!/usr/bin/env bash
# Each database gives a base backup to its own administrator inside the container, and to nobody over
# the network.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

for service in postgres witness identity-db; do
  "${evaluation[@]}" exec -T "${service}" pg_basebackup -h /var/run/postgresql -U postgres -D - -Ft -X fetch -c fast \
    >"${work}/${service}.tar"
  contents="$(tar -tf "${work}/${service}.tar")"
  for file in backup_label backup_manifest PG_VERSION; do
    grep -Fqx "${file}" <<<"${contents}" || fail "The base backup of ${service} has no ${file}."
  done
  rm "${work}/${service}.tar"

  answer="$("${evaluation[@]}" exec -T "${service}" psql -Xw \
    "host=127.0.0.1 user=postgres dbname=postgres replication=true sslmode=require" \
    -c 'IDENTIFY_SYSTEM' 2>&1 || printf 'REFUSED\n')"
  [[ "${answer}" == *'no pg_hba.conf entry for replication connection'*REFUSED ]] ||
    fail "${service} did not refuse a replication connection over the network: ${answer}"
done
passed 'Each database gives a base backup through its local socket, and none over the network.'
