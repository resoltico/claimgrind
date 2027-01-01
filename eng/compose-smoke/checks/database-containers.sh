#!/usr/bin/env bash
# The database servers run as the image's postgres user with read-only roots.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

for service in postgres witness identity-db; do
  container="$("${evaluation[@]}" ps --quiet "${service}")"
  user="$(docker inspect --format '{{.Config.User}}' "${container}")"
  read_only="$(docker inspect --format '{{.HostConfig.ReadonlyRootfs}}' "${container}")"
  if [[ "${user}" != 999:999 || "${read_only}" != true ]]; then
    printf '%s must run as 999:999 with a read-only root (found %s, %s).\n' "${service}" "${user}" "${read_only}" >&2
    exit 1
  fi
done
passed 'PostgreSQL and the witness run as postgres with read-only roots.'
