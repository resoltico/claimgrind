#!/usr/bin/env bash
# The packaged server refuses browser assets from which a lazily loaded module was left out entirely.
# Tested with the exact packaged executable.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

missing_lazy="${work}/missing-lazy"
mkdir -m 755 "${missing_lazy}"
web="$("${production[@]}" ps --quiet web)"
docker cp "${web}:/app/wwwroot/." "${missing_lazy}/"
python3 - "${missing_lazy}" <<'PYTHON'
import json
from pathlib import Path
import sys

root = Path(sys.argv[1])
manifest = root / "public-assets.json"
inventory = json.loads(manifest.read_bytes())
html = (root / "index.html").read_text()
lazy, = (path for path in inventory["graph"] if "/assets/workspace~RecoveryPanel-" in path)
assert lazy not in html
assert any(lazy in dependencies for dependencies in inventory["graph"].values())
(root / lazy.lstrip("/")).unlink()
del inventory["graph"][lazy]
for dependencies in inventory["graph"].values():
    if lazy in dependencies:
        dependencies.remove(lazy)
inventory["assets"] = [asset for asset in inventory["assets"] if asset["path"] != lazy]
manifest.write_text(json.dumps(inventory))
PYTHON
if docker run --rm --network none --entrypoint dotnet \
    --mount "type=bind,source=${missing_lazy},target=/qa,readonly" "${evaluation_project}-runtime" \
    /app/claimgrind-server.dll validate-browser-assets /qa > "${work}/missing-lazy.json" 2>&1; then
  echo "The packaged server admitted a wholly omitted lazy module." >&2
  exit 1
fi
grep -Fq '"code":"ASSETS_MISSING"' "${work}/missing-lazy.json"
passed 'The packaged server refused a wholly omitted lazy module.'
