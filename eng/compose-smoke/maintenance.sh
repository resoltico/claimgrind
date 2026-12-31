# shellcheck shell=bash
# The register's pause, whose commands name the generation that they change.

pause_generation() {
  local status
  status="$("${administration[@]:?}" status)"
  node --input-type=module -e '
    import { readFileSync } from "node:fs";
    const row = readFileSync(0, "utf8").split("\n").find((line) => line.startsWith("{"));
    const { generation, pauseId } = JSON.parse(row).maintenance;
    if (!Number.isSafeInteger(generation) || pauseId !== null) process.exit(1);
    process.stdout.write(String(generation));
  ' <<<"${status}" || fail 'The register must report its pause generation and not be paused already.'
}
