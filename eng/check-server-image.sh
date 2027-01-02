#!/usr/bin/env bash
# Check the built server image's runtime contract: Alpine musl ASP.NET runtime with full ICU,
# time-zone data and CA certificates; an explicit non-root user; and a DLL-only payload started
# by dotnet, with no development tooling from eng/. Pass the expected OCI architecture to check
# it too.
set -euo pipefail
image="${1:?Usage: bash eng/check-server-image.sh IMAGE [ARCHITECTURE]}"
architecture="${2:-}"

fail() { printf 'Server image %s: %s\n' "${image}" "$1" >&2; exit 1; }

format='{{.Os}}|{{.Architecture}}|{{.Config.User}}|{{json .Config.Entrypoint}}|{{.Config.WorkingDir}}'
format+='|{{range .Config.Env}}{{.}};{{end}}'
metadata="$(docker image inspect --format "${format}" "${image}")"
IFS='|' read -r os actual_architecture user entrypoint working_directory environment <<< "${metadata}"
[[ "${os}" == linux ]] || fail "expected a Linux image"
if [[ -n "${architecture}" && "${actual_architecture}" != "${architecture}" ]]; then
  fail "expected architecture ${architecture}"
fi
[[ "${user}" == 1654 ]] || fail "expected the non-root APP_UID user 1654"
[[ "${entrypoint}" == '["dotnet","claimgrind-server.dll"]' ]] || fail "unexpected entrypoint"
[[ "${working_directory}" == /app ]] || fail "unexpected working directory"
# Process memory holds case data in plaintext, so the image disables .NET crash dumps and the
# diagnostics socket through which another process could request one.
[[ ";${environment}" == *";DOTNET_DbgEnableMiniDump=0;"* ]] || fail "crash dumps must be disabled (DOTNET_DbgEnableMiniDump=0)"
[[ ";${environment}" == *";DOTNET_EnableDiagnostics=0;"* ]] || fail "the diagnostics socket must be disabled (DOTNET_EnableDiagnostics=0)"
case ";${environment}" in
  *";DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1;"* | *";DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=true;"*)
    fail "globalization must not be invariant" ;;
  *) ;;
esac

# Development tooling projects, such as the ledger seeder, by assembly name.
tooling="$(cd "$(dirname "${BASH_SOURCE[0]}")" && find . -mindepth 2 -maxdepth 2 -name '*.fsproj' -exec basename {} .fsproj \; | sort | tr '\n' ' ')"
[[ -n "${tooling}" ]] || fail "no development tooling projects were found to exclude"

# Inspect the contents as the image user. The root filesystem stays writable here so that the
# writability check observes ownership and modes rather than the deployments' read-only mount.
docker run --rm --network none --cap-drop ALL --security-opt no-new-privileges \
  --env "CLAIMGRIND_TOOLING=${tooling}" --entrypoint /bin/sh "${image}" -euc '
    test -f /etc/alpine-release
    test -e "/lib/ld-musl-$(uname -m).so.1"
    test "$(id -u)" = 1654
    apk info -e icu-data-full icu-libs tzdata ca-certificates-bundle >/dev/null
    test -s /usr/share/zoneinfo/Europe/Riga
    test -s /etc/ssl/certs/ca-certificates.crt
    # Compose mounts the socket volume of the writer over this root-owned mount point.
    test "$(stat -c %a:%u /run/claimgrind-writer)" = 755:0
    test -f /app/claimgrind-server.dll
    test -f /app/claimgrind-server.runtimeconfig.json
    grep -Fxq "Groups = X25519MLKEM768" /app/database-clients.cnf
    test ! -e /app/claimgrind-server
    source_archives="$(find /app -name SOURCE.tar.gz)"
    if [ "${source_archives}" != /app/wwwroot/SOURCE.tar.gz ]; then
      printf "Expected exactly one SOURCE.tar.gz at /app/wwwroot/SOURCE.tar.gz.\nFound:\n%s\n" "${source_archives}" >&2
      exit 1
    fi
    for name in ${CLAIMGRIND_TOOLING}; do
      # Directories the image user cannot read are skipped; the payload under /app is readable.
      found="$(find / -xdev -name "${name}.*" 2>/dev/null || true)"
      if [ -n "${found}" ]; then
        printf "Development tooling in the image:\n%s\n" "${found}" >&2
        exit 1
      fi
    done
    # The image user reads every delivered path, cannot change the payload, and finds no native
    # executable or library in a DLL-only payload.
    find /app | while IFS= read -r path; do
      test -r "${path}" || { echo "Unreadable payload path: ${path}" >&2; exit 1; }
      test ! -w "${path}" || { echo "Writable payload path: ${path}" >&2; exit 1; }
      if [ -f "${path}" ] && [ "$(head -c 4 "${path}" | od -An -c | tr -d " ")" = "177ELF" ]; then
        echo "Unexpected native file in the payload: ${path}" >&2
        exit 1
      fi
    done
    printf "Alpine %s, %s, user %s\n" "$(cat /etc/alpine-release)" "$(uname -m)" "$(id -u)"
  '
