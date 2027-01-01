#!/usr/bin/env bash
# The front's network gives no route out. Docker Desktop does not apply the masquerade option, so
# only a Linux engine can show it; the Compose configuration test checks the option everywhere.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

engine="$(docker info --format '{{.OperatingSystem}}')"
if [[ "${engine}" == *"Docker Desktop"* ]]; then
  not_checked 'Front egress not checked: Docker Desktop does not apply the masquerade option.'
  exit 0
fi
web="$("${evaluation[@]}" ps --quiet web)"
networks="$(networks_of "${web}")"
edge=""
while IFS= read -r network; do
  internal="$(docker network inspect --format '{{.Internal}}' "${network}")"
  if [[ "${internal}" != true ]]; then
    [[ -z "${edge}" ]] ||
      fail 'The front has more than one network that is not internal.'
    edge="${network}"
  fi
done <<<"${networks}"
[[ -n "${edge}" ]] ||
  fail 'The front has no network that publishes its port.'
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
  exit 1
fi
answer="$("${reach[@]:0:3}" --network "${edge}" "${reach[@]:3}")"
if [[ "${answer}" != closed ]]; then
  printf 'The front network has a route out.\n' >&2
  exit 1
fi
passed 'The front network publishes its port and has no route out.'
