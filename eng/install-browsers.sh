#!/usr/bin/env bash
# Installs the named Playwright browsers and, on Linux, the packages they need. `eng/verify.sh browsers`
# chooses the browsers and first installs web/node_modules, which this needs.
# Usage: bash eng/install-browsers.sh chromium|firefox|webkit ...
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

if [[ $# -eq 0 ]]; then
  echo "Name the browsers to install." >&2
  exit 64
fi

# Fetches the packages Playwright's browsers need, so that its own installation finds them in apt's
# cache. A CI runner's nearest mirror can send them at a crawl, which apt never treats as a failure,
# so one that has not finished in three minutes is dropped for the runner image's next one.
fetch_browser_packages() {
  local mirrors="$1" simulation selected status=0
  shift
  sudo timeout --kill-after=10 60 apt-get update || {
    sudo sed -i '1d' "${mirrors}"
    sudo apt-get update
  }
  # Playwright lists each missing package on an indented line of its own, and exits 1 for it as for
  # an error. Without any, there is nothing to fetch.
  simulation="$(cd web && npm exec -- playwright install-deps --dry-run "$@")" || status=$?
  selected="$(sed -nE 's/^  ([a-z0-9][a-z0-9.+-]*)$/\1/p' <<<"${simulation}")"
  if [[ -z "${selected}" ]]; then return "${status}"; fi
  local packages=()
  mapfile -t packages <<<"${selected}"
  local download=(apt-get install --yes --no-install-recommends --download-only)
  if ! sudo timeout --kill-after=10 180 "${download[@]}" "${packages[@]}"; then
    printf 'The nearest package mirror was too slow or failed; using the next one.\n' >&2
    sudo sed -i '1d' "${mirrors}"
    sudo apt-get update
    sudo "${download[@]}" "${packages[@]}"
  fi
}

platform="$(uname -s)"
if [[ "${platform}" == Linux ]]; then
  # A CI native shard only signs the CLI in through Chromium, whose libraries the runner image
  # has. Playwright's dependencies would add nothing but fonts, from a mirror that has taken
  # eight minutes to send them.
  if [[ "${CLAIMGRIND_CI_INSTALL_NSS_TOOLS:-0}" == 1 && -n "${CLAIMGRIND_ACCEPTANCE_SHARD:-}" ]]; then
    (cd web && npm exec -- playwright install "$@")
  else
    mirrors=/etc/apt/apt-mirrors.txt
    if [[ "${CLAIMGRIND_CI_INSTALL_NSS_TOOLS:-0}" == 1 && -e "${mirrors}" ]]; then
      fetch_browser_packages "${mirrors}" "$@"
    fi
    (cd web && npm exec -- playwright install --with-deps "$@")
  fi
  if [[ "${CLAIMGRIND_CI_INSTALL_NSS_TOOLS:-0}" == 1 ]] && ! command -v certutil >/dev/null 2>&1; then
    # The image may ship no package indexes, or stale ones.
    sudo apt-get install --yes --no-install-recommends libnss3-tools ||
      { sudo apt-get update && sudo apt-get install --yes --no-install-recommends libnss3-tools; }
  fi
else
  (cd web && npm exec -- playwright install "$@")
fi
