#!/usr/bin/env bash
# Only the writer can change its socket directory: with the writer down, the front's account cannot
# plant a socket even through a writable mount, and the writer starts again. The writer runs as
# another user than its peer, so it reports no shared user.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

writer_uid="$(setting CLAIMGRIND_UID)"
front_uid="$(setting CLAIMGRIND_FRONT_UID)"
gid="$(setting CLAIMGRIND_GID)"
volume="${evaluation_project}_writer-socket"
messages="$("${evaluation[@]}" logs writer 2>&1)"
if grep -F 'PEER_SHARES_WRITER_USER' <<<"${messages}"; then
  printf 'The writer must not share its user with its peer.\n' >&2
  exit 1
fi
"${evaluation[@]}" stop writer
attempt="$(docker run --rm --pull never --network none --read-only --user "${front_uid}:${gid}" \
  --mount "type=volume,source=${volume},target=/socket,volume-nocopy" \
  --entrypoint /bin/sh "${postgres_image}" \
  -c 'if (: >/socket/writer.sock) 2>/dev/null; then echo planted; else echo refused; fi')"
if [[ "${attempt}" != refused ]]; then
  printf 'The front account planted a socket in the writer socket directory.\n' >&2
  exit 1
fi
listing="$(docker run --rm --pull never --network none --read-only --user 0 \
  --mount "type=volume,source=${volume},target=/socket,readonly,volume-nocopy" \
  --entrypoint /usr/bin/stat "${postgres_image}" -c '%u %a' /socket)"
if [[ "${listing}" != "${writer_uid} 711" ]]; then
  printf 'The writer socket directory must be the writer'"'"'s with mode 0711 (found %s).\n' "${listing}" >&2
  exit 1
fi
"${evaluation[@]}" start writer
wait_for_web
passed 'Only the writer can change its socket directory, and it shares no user with its peer.'
