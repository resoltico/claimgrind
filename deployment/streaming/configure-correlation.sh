#!/usr/bin/env bash
set -euo pipefail

usage='Usage: bash deployment/streaming/configure-correlation.sh NEW_DIRECTORY FRONT_UID'
directory="${1:?${usage}}"
front_uid="${2:?${usage}}"
# The front must run as an unprivileged account other than the edge's.
if [[ ! "${front_uid}" =~ ^[1-9][0-9]{0,9}$ ]] || (( front_uid > 4294967294 || front_uid == 101 )); then
  printf 'FRONT_UID must be the front'"'"'s numeric CLAIMGRIND_FRONT_UID, not 0 or 101.\n%s\n' "${usage}" >&2
  exit 2
fi
umask 077
mkdir -- "${directory}"
credential="$(openssl rand -hex 32)"
printf '%s\n' "${credential}" >"${directory}/edge.key"
printf 'proxy_set_header ClaimGrind-Edge-Token "%s";\n' "${credential}" >"${directory}/headers.conf"
unset credential
# Each reader owns its own copy of the credential: the front its key, the edge (the nginx image's
# user) its header file. Both stay mode 0600.
printf 'As root, give the front its key and the edge its header file: chown %s %q && chown 101:101 %q\n' \
  "${front_uid}" "${directory}/edge.key" "${directory}/headers.conf"
