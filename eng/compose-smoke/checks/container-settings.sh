#!/usr/bin/env bash
# Every container runs with a process limit, no capability, no new privilege and a read-only root.
# shellcheck source=eng/compose-smoke/check.sh
source "$(dirname "${BASH_SOURCE[0]}")/../check.sh"

verify_container_settings() {
  local service="$1" pids_limit="$2" container="$3"
  docker inspect --format '{{json .HostConfig}}' "${container}" | node --input-type=module -e '
    import assert from "node:assert/strict";
    import { readFileSync } from "node:fs";
    const [service, limit] = process.argv.slice(1);
    const settings = JSON.parse(readFileSync(0, "utf8"));
    const capabilities = (values) => (values ?? []).map((value) => value.replace(/^CAP_/, "")).sort();
    const dropped = capabilities(settings.CapDrop);
    const added = capabilities(settings.CapAdd);
    const security = settings.SecurityOpt ?? [];
    assert.equal(settings.PidsLimit, Number(limit), "Incorrect PID limit for " + service);
    assert.deepEqual(dropped, ["ALL"], "Incorrect dropped capabilities for " + service);
    assert.deepEqual(added, [], "Incorrect added capabilities for " + service);
    assert.ok(security.some((value) => /^no-new-privileges(?:(?:=|:)true)?$/.test(value)),
      "Missing no-new-privileges for " + service);
    assert.equal(settings.ReadonlyRootfs, true, "Writable root for " + service);
    console.log(JSON.stringify({ service, pidsLimit: settings.PidsLimit, dropped, added, security }));
  ' "${service}" "${pids_limit}"
}

while read -r service pids_limit; do
  container="$("${evaluation[@]}" ps --all --quiet "${service}")"
  verify_container_settings "${service}" "${pids_limit}" "${container}"
done <<'SERVICES'
postgres 512
witness 256
writer 1024
web 1024
identity 512
identity-db 256
identity-import 512
SERVICES
# Administration runs only as a one-off; keep one stopped run to inspect its settings.
administration_probe="${evaluation_project}-administration-settings"
"${evaluation[@]}" run --no-deps -T --name "${administration_probe}" administration status >/dev/null
verify_container_settings administration 256 "${administration_probe}"
docker rm "${administration_probe}" >/dev/null
passed 'Eight services run with a process limit, no capability, no new privilege and a read-only root.'
