#!/usr/bin/env bash
set -euo pipefail
# macOS metadata forks are not source and can masquerade as extra project files.
export COPYFILE_DISABLE=1
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
output="${1:?Usage: bash eng/source-archive.sh OUTPUT.tar.gz}"
output_directory="$(dirname "${output}")"
output_name="$(basename "${output}")"
mkdir -p "${output_directory}"
output_directory="$(cd "${output_directory}" && pwd)"
output="${output_directory}/${output_name}"
cd "${root}"
staging="$(mktemp -d)"
temporary=""
cleanup() {
  rm -rf -- "${staging}"
  if [[ -n "${temporary}" ]]; then rm -f -- "${temporary}"; fi
}
trap cleanup EXIT
# Index membership selects source; working-tree bytes include unpublished modifications.
if [[ -e .git ]]; then
  git ls-files -z > "${staging}/SOURCE-FILES"
elif [[ -f SOURCE-FILES ]]; then
  cp SOURCE-FILES "${staging}/SOURCE-FILES"
else
  echo 'Source publication requires a Git checkout or the SOURCE-FILES inventory from a source archive.' >&2
  exit 1
fi
# The generated inventory must appear exactly once as a separate archive member.
while IFS= read -r -d '' path; do
  if [[ "${path}" == SOURCE-FILES || "${path}" == SOURCE-FILES/* ]]; then
    echo 'The source inventory includes the reserved SOURCE-FILES path. Remove it from the inventory before publishing.' >&2
    exit 1
  fi
done < "${staging}/SOURCE-FILES"
# Untracked files are excluded. Stage new source files before publishing a checkout.
tar --no-xattrs -cf "${staging}/source.tar" --null -T "${staging}/SOURCE-FILES"
tar --no-xattrs -rf "${staging}/source.tar" -C "${staging}" SOURCE-FILES
# Publish complete gzip bytes in one rename, even when two local publications share this path.
temporary="$(mktemp "${output_directory}/.${output_name}.XXXXXX")"
gzip -c "${staging}/source.tar" > "${temporary}"
# mktemp creates a private file; the published offer is readable like the other delivered files.
chmod 0644 "${temporary}"
mv -f -- "${temporary}" "${output}"
temporary=""
