# shellcheck shell=bash
# How the writer and the front of the evaluation stack report that they are ready.

# Prints the writer's private answer for one health target, whatever its status.
writer_probe() {
  "${evaluation[@]:?}" exec -T writer dotnet claimgrind-server.dll probe "$1" 2>/dev/null || true
}

writer_health() {
  docker inspect --format '{{.State.Health.Status}}' "$("${evaluation[@]:?}" ps --quiet writer)" 2>/dev/null || true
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

# Prints the public readiness status, and whether it came with a body: the answer has no detail.
public_readiness() {
  local status answer="${work:?}/public-ready.response"
  status="$(curl --silent --show-error --max-time 12 --cacert "${config:?}/ca.pem" \
    --output "${answer}" --write-out '%{http_code}' "${web_origin:?}/health/ready" || true)"
  if [[ -s "${answer}" ]]; then
    printf '%s body\n' "${status}"
  else
    printf '%s empty\n' "${status}"
  fi
}
