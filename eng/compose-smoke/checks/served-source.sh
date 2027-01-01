#!/usr/bin/env bash
# The front serves the source archive that its image was built from.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

curl --fail --silent --show-error --max-time 15 --cacert "${config}/ca.pem" \
  "${web_origin}/SOURCE.tar.gz" -o "${work}/served-source.tar.gz"
"${evaluation[@]}" exec -T web cat /app/wwwroot/SOURCE.tar.gz >"${work}/packaged-source.tar.gz"
cmp "${work}/served-source.tar.gz" "${work}/packaged-source.tar.gz"
passed 'The front served the source archive of its own image.'
