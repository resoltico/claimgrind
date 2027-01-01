#!/usr/bin/env bash
# Removes what set-up and the checks created for the stack in STACK, and then its directory.
# Usage: bash tear-down.sh STACK
set -euo pipefail
stack="${1:?Give the directory of the stack.}"
# Without stack.env, set-up created no container, network, volume or image.
if [[ -e "${stack}/stack.env" ]]; then
  # shellcheck source=eng/compose-smoke/stack.sh
  source "$(dirname "${BASH_SOURCE[0]}")/stack.sh"
  failed=0
  "${production[@]}" --profile administration down --volumes --timeout 20 >/dev/null || failed=1
  "${evaluation[@]}" --profile administration down --volumes --timeout 20 >/dev/null || failed=1
  network="$(docker network ls --quiet --filter "name=^${evaluation_project}-qualification-dependencies$")" || failed=1
  if [[ -n "${network}" ]]; then
    docker network rm "${network}" >/dev/null || failed=1
  fi
  for reference in "${evaluation_project}-runtime:latest" "${evaluation_project}-identity:latest"; do
    if ! matches="$(docker image ls --quiet --filter "reference=${reference}")"; then
      failed=1
    elif [[ -n "${matches}" ]]; then
      docker image rm "${reference}" >/dev/null || failed=1
    fi
  done
  (( failed == 0 )) || exit 1
fi
# Configuration hands PostgreSQL and Keycloak folders to their container users.
# Use the pinned image only if the host user cannot remove the owned configuration.
if [[ -d "${stack}/config" ]] && ! rm -rf -- "${stack}/config" 2>/dev/null; then
  postgres_image="$(sed -nE 's/^[[:space:]]+image: (postgres:[^[:space:]]+)$/\1/p' "${stack}/source/deployment/compose.yaml" | sort -u)"
  docker run --rm --network none --user 0 --entrypoint /bin/rm \
    --mount "type=bind,source=${stack},target=/work" "${postgres_image}" -rf /work/config
fi
rm -rf -- "${stack}"
