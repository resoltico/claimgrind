# shellcheck shell=bash
# What set-up and the checks can do with the stack in the directory STACK. Each script sources this
# file with that directory as its first argument. Set-up writes stack.env once; nothing changes it later.
# shellcheck disable=SC2034 # The scripts that source this file use the values that it does not.
set -euo pipefail
stack="${1:?Give the directory of the stack.}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
config="${stack}/config"
build_source="${stack}/source"
stack_value() {
  sed -n "s/^$1=//p" "${stack}/stack.env"
}
evaluation_project="$(stack_value evaluation_project)"
production_project="$(stack_value production_project)"
web_port="$(stack_value web_port)"
identity_port="$(stack_value identity_port)"
postgres_image="$(stack_value postgres_image)"
probe_image="$(stack_value probe_image)"
web_origin="https://claimgrind.localhost:${web_port}"
identity_origin="https://identity.localhost:${identity_port}"
# Values that deployment/production/compose.yaml requires and this image has no registry digest for.
export CLAIMGRIND_SERVER_SHA256=0000000000000000000000000000000000000000000000000000000000000000
export CLAIMGRIND_BIND_ADDRESS=127.0.0.1

# The evaluation stack, as the user guide starts it.
evaluation=(docker compose --project-name "${evaluation_project}" --env-file "${config}/compose.env"
  -f "${build_source}/deployment/compose.yaml")
administration=("${evaluation[@]}" run --rm --no-deps -T administration)
# The production template's database alone, and all of it with the image, the identity provider and the
# witness of the evaluation stack.
production_database=(docker compose --project-name "${production_project}" --env-file "${config}/compose.env"
  --env-file "${config}/writer.env" -f "${build_source}/deployment/production/compose.yaml")
production=("${production_database[@]}" -f "${stack}/production.override.yaml")

setting() {
  sed -n "s/^$1=//p" "${config}/compose.env"
}

fail() {
  printf '%s\n' "$*" >&2
  exit 1
}

diagnose() {
  "${evaluation[@]}" ps --all || true
  "${evaluation[@]}" logs --tail 80 postgres writer web || true
}

wait_for_web() {
  local container status
  for _ in $(seq 1 60); do
    container="$("${evaluation[@]}" ps --quiet web)"
    status="$(docker inspect --format '{{.State.Health.Status}}' "${container}" 2> /dev/null || true)"
    if [[ "${status}" == healthy ]]; then
      return 0
    fi
    sleep 5
  done
  echo "Web did not become healthy." >&2
  diagnose >&2
  return 1
}

start_evaluation() {
  if ! "${evaluation[@]}" up --detach; then
    echo "Compose start failed." >&2
    diagnose >&2
    return 1
  fi
  wait_for_web
}

# initialize KIND [COMPOSE_RUN_OPTION...]: runs the profiled initializer once and prints the
# installation that it reports with the expected kind.
initialize() {
  local kind="$1" log="${stack}/initialize-$1" identity
  shift
  if ! "${evaluation[@]}" run --rm -T "$@" administration >"${log}.out" 2>"${log}.err"; then
    printf 'Administration initialization failed.\n' >&2
    cat "${log}.err" >&2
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
      ' "${kind}" <"${log}.out"
  )"; then
    printf 'Administration did not return the expected %s installation result.\n' "${kind}" >&2
    diagnose >&2
    return 1
  fi
  printf '%s\n' "${identity}"
}

networks_of() {
  docker inspect --format '{{range .NetworkSettings.Networks}}{{println .NetworkID}}{{end}}' "$1" | sed '/^$/d'
}

# Runs one statement in the identity database as its administrator.
identity_database() {
  "${evaluation[@]}" exec -T identity-db psql -XqwAt -v ON_ERROR_STOP=1 -h /var/run/postgresql \
    -U postgres -d keycloak -c "$1"
}
