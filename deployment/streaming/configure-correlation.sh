#!/usr/bin/env bash
set -euo pipefail

directory="${1:?Usage: bash deployment/streaming/configure-correlation.sh NEW_DIRECTORY}"
umask 077
mkdir -- "${directory}"
credential="$(openssl rand -hex 32)"
printf '%s\n' "${credential}" >"${directory}/edge.key"
printf 'proxy_set_header ClaimGrind-Edge-Token "%s";\n' "${credential}" >"${directory}/headers.conf"
unset credential
