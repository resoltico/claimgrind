#!/usr/bin/env bash
# Capture the amd64 payloads from images built with the current Docker engine's default builder.
set -euo pipefail

output="${1:?Usage: bash eng/capture-image-evidence.sh OUTPUT SERVER IDENTITY DOCKERFILE SOURCE_ARCHIVE COMMIT}"
server="${2:?Set the local server image tag.}"
identity="${3:?Set the local identity image tag.}"
dockerfile="${4:?Set the Dockerfile used for both builds.}"
source_archive="${5:?Set the exact SOURCE.tar.gz used for both builds.}"
commit="${6:?Set the source commit SHA.}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

# The Docker driver embeds BuildKit in this engine. Its advertised targets can include emulation.
builder="$(docker buildx inspect default)"
if ! printf '%s\n' "${builder}" | awk '$1 == "Driver:" && $2 == "docker" { found = 1 } END { exit !found }'; then
  echo 'Image evidence requires the engine-backed default Docker builder.' >&2
  exit 1
fi
identity_platform="$(docker image inspect --format '{{.Os}}/{{.Architecture}}' "${identity}")"
if [[ "${identity_platform}" != linux/amd64 ]]; then
  echo 'Image evidence requires the Linux amd64 identity target.' >&2
  exit 1
fi
git -C "${root}" show "${commit}:deployment/Dockerfile" | cmp - "${dockerfile}"
mkdir "${output}"
printf '%s\n' "${commit}" >"${output}/commit.txt"
docker version --format '{{.Server.Os}}/{{.Server.Arch}}' >"${output}/builder-platform.txt"
printf '%s\n' "${builder}" | sed -n -E '/^[[:space:]]*(Name|Driver|Endpoint|Status|BuildKit version):/p' >"${output}/builder.txt"
cp "${dockerfile}" "${output}/Dockerfile"
(
  cd "${output}"
  shasum -a 256 Dockerfile
) >"${output}/inputs.sha256"
source_hash="$(shasum -a 256 <"${source_archive}")"
printf '%s  SOURCE.tar.gz\n' "${source_hash%% *}" >>"${output}/inputs.sha256"

describe() {
  printf 'target=%s\n' "$1"
  docker image inspect --format 'platform={{.Os}}/{{.Architecture}}{{printf "\n"}}id={{.Id}}' "$2"
}

describe runtime "${server}" >"${output}/server-image.txt"
describe identity "${identity}" >"${output}/identity-image.txt"
bash "${root}/eng/check-server-image.sh" "${server}" amd64 | tee "${output}/server-image-check.txt"
printf 'result=pass\n' >>"${output}/server-image-check.txt"

inspect_app() {
  docker run --rm --platform linux/amd64 --network none --cap-drop ALL \
    --security-opt no-new-privileges --entrypoint /bin/sh "${server}" -euc "$1"
}
inspect_app 'set -o pipefail; find /app -type f | LC_ALL=C sort' >"${output}/server-files.txt"
inspect_app 'set -o pipefail; find /app -type f -name "*.dll" -exec sha256sum {} + | LC_ALL=C sort -k 2' \
  >"${output}/server-dll.sha256"
inspect_app 'cat /app/wwwroot/THIRD-PARTY-NOTICES.txt' >"${output}/server-web-notices.txt"

scratch="$(mktemp -d)"
container=''
cleanup() {
  if [[ -n "${container}" ]]; then docker rm "${container}" >/dev/null; fi
  rm -rf "${scratch}"
}
trap cleanup EXIT
container="$(docker create --platform linux/amd64 "${identity}")"
docker cp "${container}:/opt/keycloak/themes/claimgrind/login" "${scratch}/theme"
docker cp "${container}:/opt/keycloak/providers/claimgrind-script-locale.jar" "${scratch}/locale.jar"
python3 - "${scratch}" "${output}" <<'PY'
from hashlib import sha256
from pathlib import Path
import sys
from zipfile import ZipFile

scratch, output = map(Path, sys.argv[1:])
theme = scratch / "theme"
with (output / "identity-theme.sha256").open("w", encoding="utf-8") as manifest:
    for path in sorted(theme.rglob("*")):
        if path.is_file():
            print(f"{sha256(path.read_bytes()).hexdigest()}  {path.relative_to(theme).as_posix()}", file=manifest)

# Compare the JAR contents and paths independently of ZIP entry metadata.
with ZipFile(scratch / "locale.jar") as archive:
    with (output / "identity-jar.sha256").open("w", encoding="utf-8") as manifest:
        for entry in sorted(archive.infolist(), key=lambda entry: entry.filename):
            print(f"{sha256(archive.read(entry)).hexdigest()}  {entry.filename}", file=manifest)
PY
