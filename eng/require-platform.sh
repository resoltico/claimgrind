#!/usr/bin/env bash
# Refuse to qualify a release target unless this process runs natively on it.
# --host checks only the CI runner's kernel and CPU, before a target container starts:
# a container's own CPU report cannot distinguish native execution from emulation.
set -euo pipefail

host_only=false
if [[ "${1:-}" == --host ]]; then
  host_only=true
  shift
fi
rid="${1:?Usage: bash eng/require-platform.sh [--host] RID}"

case "${rid}" in
  linux-musl-x64) kernel=Linux machine=x86_64 loader=/lib/ld-musl-x86_64.so.1 ;;
  linux-musl-arm64) kernel=Linux machine=aarch64 loader=/lib/ld-musl-aarch64.so.1 ;;
  osx-arm64) kernel=Darwin machine=arm64 loader="" ;;
  *) printf 'Unsupported release target: %s\n' "${rid}" >&2; exit 64 ;;
esac

system="$(uname -s)"
cpu="$(uname -m)"
description="$(uname -srm)"
fail() {
  printf '%s is not the native %s platform: %s\n' "${description}" "${rid}" "$1" >&2
  exit 1
}

[[ "${system}" == "${kernel}" ]] || fail "kernel"
[[ "${cpu}" == "${machine}" ]] || fail "CPU"
if [[ "${kernel}" == Darwin ]]; then
  translated="$(sysctl -n sysctl.proc_translated 2>/dev/null || echo 0)"
  [[ "${translated}" == 0 ]] || fail "translated process"
fi
if ${host_only}; then
  printf 'Native runner: %s\n' "${description}"
  exit 0
fi

if [[ -n "${loader}" ]]; then
  [[ -e "${loader}" ]] || fail "missing musl loader ${loader}"
fi
information="$(dotnet --info)"
runtime="$(sed -nE 's/^[[:space:]]*RID:[[:space:]]*([^[:space:]]+).*/\1/p' <<< "${information}" | head -n 1)"
[[ "${runtime}" == "${rid}" ]] || fail ".NET runtime RID ${runtime:-unknown}"
printf 'Native platform: %s; .NET RID %s\n' "${description}" "${runtime}"
