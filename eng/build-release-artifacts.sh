#!/usr/bin/env bash
set -euo pipefail
export COPYFILE_DISABLE=1

output="${1:?Usage: bash eng/build-release-artifacts.sh OUTPUT_DIRECTORY IMAGE_TAG}"
image="${2:?Set a local tag for the built server image.}"
# The output holds exactly this build's files; earlier files would join the checksum set.
mkdir -p "${output}"
existing="$(ls -A "${output}")"
if [[ -n "${existing}" ]]; then
  echo "The release output directory must be new or empty: ${output}" >&2
  exit 1
fi
output="$(cd "${output}" && pwd)"
cd "$(dirname "${BASH_SOURCE[0]}")/.."

staging="$(mktemp -d)"
trap 'rm -rf "${staging}"' EXIT
context="${staging}/image"
mkdir -p "${context}/deployment"
cp deployment/Dockerfile "${context}/deployment/"
bash eng/source-archive.sh "${context}/SOURCE.tar.gz"

project=src/ClaimGrind.Cli/ClaimGrind.Cli.fsproj
runtime_identifiers="$(dotnet msbuild "${project}" -getProperty:RuntimeIdentifiers)"
IFS=';' read -r -a runtimes <<< "${runtime_identifiers}"
test "${#runtimes[@]}" -gt 0
archives=(SOURCE.tar.gz)
for runtime in "${runtimes[@]}"; do
  archive="claimgrind-cli-${runtime}.tar.gz"
  published="${staging}/${runtime}"
  dotnet publish "${project}" --configuration Release --self-contained false \
    -p:ClaimGrindCliReleaseRid="${runtime}" -p:RestoreLockedMode=true --output "${published}"
  test -x "${published}/claimgrind"
  # Published files keep the modes of their sources, such as the NuGet cache. Archive the
  # same modes from every builder: readable by every user, with only the native host executable.
  find "${published}" -type d -exec chmod 0755 {} +
  find "${published}" -type f -exec chmod 0644 {} +
  chmod 0755 "${published}/claimgrind"
  tar --no-xattrs -czf "${output}/${archive}" -C "${published}" .
  archives+=("${archive}")
done

# The published server image is Linux x64.
docker build --platform linux/amd64 --tag "${image}" \
  --file "${context}/deployment/Dockerfile" "${context}"
bash eng/check-server-image.sh "${image}" amd64
mv "${context}/SOURCE.tar.gz" "${output}/SOURCE.tar.gz"
(cd "${output}" && shasum -a 256 "${archives[@]}" > SHA256SUMS)
