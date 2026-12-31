#!/usr/bin/env bash
# The one-shot import loaded the realm and deleted its file; Keycloak neither mounts the import
# directory nor imports at startup.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

importer="$("${evaluation[@]}" ps --all --quiet identity-import)"
identity="$("${evaluation[@]}" ps --quiet identity)"
outcome="$(docker inspect --format '{{.State.Status}} {{.State.ExitCode}} {{.Config.User}}' "${importer}")"
if [[ "${outcome}" != 'exited 0 1000' ]]; then
  printf 'The realm import must run once as the file owner and succeed.\n' >&2
  exit 1
fi
# The directory belongs to the importer, so only root may look inside it on a Linux host.
if ! docker run --rm --pull never --network none --user 0 --read-only \
    --mount "type=bind,source=${config}/identity-import,target=/import,readonly" \
    --entrypoint /bin/sh "${postgres_image}" -c 'test -d /import && test ! -e /import/claimgrind.json'; then
  printf 'The realm import left its file and client secrets behind.\n' >&2
  exit 1
fi
mounts="$(docker inspect --format '{{range .Mounts}}{{println .Source}}{{end}}' "${identity}")"
command="$(docker inspect --format '{{json .Config.Cmd}}' "${identity}")"
if grep -F 'identity-import' <<<"${mounts}" || grep -F 'import' <<<"${command}"; then
  printf 'Keycloak must neither mount the import directory nor import at startup.\n' >&2
  exit 1
fi
passed 'The realm was imported once and its file deleted; Keycloak never reads the import directory.'
