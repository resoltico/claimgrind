// @vitest-environment node
import { mkdtempSync, writeFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { spawnSync } from "node:child_process";
import { expect, it } from "vitest";

const check = (source: string) => {
  const root = mkdtempSync(join(tmpdir(), "claimgrind-core-token-lint-"));
  try {
    const config = join(root, ".oxlintrc.json");
    const fixture = join(root, "fixture.ts");
    writeFileSync(
      config,
      JSON.stringify({
        jsPlugins: [
          {
            name: "core-token",
            specifier: resolve("scripts/core-token-lint.plugin.mjs"),
          },
        ],
        rules: { "core-token/reply-kind": "error", "core-token/recommended-action": "error" },
      }),
    );
    writeFileSync(fixture, source);
    return spawnSync(
      process.execPath,
      [resolve("node_modules/oxlint/bin/oxlint"), "-c", config, fixture],
      {
        cwd: root,
        encoding: "utf8",
      },
    );
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
};

it.each([
  [
    'const keep = ["OUTCOME_UNKNOWN", "RECEIPT_UNAVAILABLE"].includes(outcome.kind);',
    "Use the generated reply kinds and change consequences.",
  ],
  ['const retry = action === "RETRY_SAFE";', "Use the generated recommended-action properties."],
])("rejects a client-owned token rule in %s", (source, message) => {
  const result = check(source);
  expect(result.status, result.stderr).toBe(1);
  expect(result.stdout).toContain(message);
});

it("admits decisions derived from generated properties", () => {
  const result = check("const retry = recommendedActions[action].offersReread;");
  expect(result.status, result.stdout + result.stderr).toBe(0);
});
