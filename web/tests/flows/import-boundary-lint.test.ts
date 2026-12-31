// @vitest-environment node
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, relative, resolve } from "node:path";
import { expect, it } from "vitest";
import { importBoundaryPolicy } from "../../import-boundary-lint.config";

/** Lints one module, whose imports exist, in a frontend of its own. */
const check = (path: string, imported: string) => {
  const root = realpathSync(mkdtempSync(join(tmpdir(), "claimgrind-import-boundary-lint-")));
  const web = join(root, "web");
  const write = (file: string, source: string) => {
    mkdirSync(dirname(join(web, file)), { recursive: true });
    writeFileSync(join(web, file), source);
  };
  try {
    write("tsconfig.app.json", JSON.stringify({ include: ["src", "../contracts"] }));
    write(
      ".oxlintrc.json",
      JSON.stringify({
        categories: { correctness: "off" },
        jsPlugins: [
          {
            name: "import-boundary",
            specifier: resolve("scripts/import-boundary-lint.plugin.mjs"),
          },
        ],
        settings: {
          "import-x/resolver": {
            [resolve("node_modules/eslint-import-resolver-typescript")]: {
              project: "tsconfig.app.json",
            },
          },
        },
        overrides: importBoundaryPolicy(web),
      }),
    );
    write(imported, "export const value = 1;");
    const specifier = relative(dirname(path), imported).replace(/\.tsx?$/u, "");
    const target = specifier.startsWith(".") ? specifier : `./${specifier}`;
    write(path, `import { value } from "${target}";\nexport const own = value;\n`);
    return spawnSync(
      process.execPath,
      [resolve("node_modules/oxlint/bin/oxlint"), "-c", ".oxlintrc.json", join(web, path)],
      { cwd: web, encoding: "utf8" },
    );
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
};
const crossing = (
  folders: ReadonlyArray<string>,
  imported: ReadonlyArray<string>,
  message: string,
) =>
  folders.flatMap((folder) =>
    imported.map((other) => [`src/${folder}/own.ts`, `src/${other}/other.ts`, message] as const),
  );
const areas = "Only the shell and the entry points import features or the shell.";
const controls = "State and transport know nothing of the controls that show them.";
const presentation = "Keep presentation outside transport and request coordination.";
const pure = "Pure modules import only protocol and contracts.";

it.each<readonly [path: string, imported: string, message: string]>([
  ...crossing(
    [
      "api",
      "components",
      "hooks",
      "operation",
      "presentation",
      "protocol",
      "recovery",
      "routing",
      "session",
      "theme",
      "ui",
      "ui/regions",
      "utils",
    ],
    ["features/work", "shell"],
    areas,
  ),
  ...crossing(["api", "hooks", "operation", "recovery", "session"], ["ui", "components"], controls),
  ...crossing(
    ["ui"],
    ["api", "operation", "recovery", "session", "theme"],
    "Controls get what they show from their caller.",
  ),
  ...crossing(
    ["components"],
    ["recovery", "theme"],
    "Shared components depend on neither recovery nor the theme.",
  ),
  ...crossing(["api", "hooks", "operation"], ["presentation"], presentation),
  ["src/features/people/usePeopleTarget.ts", "src/presentation/other.ts", presentation],
  ...crossing(["protocol"], ["api", "utils"], pure),
  ["../contracts/client.ts", "src/utils/other.ts", pure],
  ["../contracts/messages.ts", "src/utils/other.ts", "no-restricted-paths"],
])("rejects %s importing %s", (path, imported, message) => {
  const result = check(path, imported);
  expect(result.status, result.stdout + result.stderr).toBe(1);
  expect(result.stdout).toContain(message);
});

it.each([
  ["src/shell/own.ts", "src/features/work/other.ts"],
  ["src/main.tsx", "src/shell/other.ts"],
  ["src/features/work/own.ts", "src/features/case/other.ts"],
  ["src/ui/own.ts", "src/components/other.ts"],
  ["src/components/own.ts", "src/operation/other.ts"],
  ["src/hooks/own.ts", "src/session/other.ts"],
  ["src/features/people/PeoplePanel.tsx", "src/presentation/other.ts"],
  ["src/protocol/own.ts", "src/protocol/other.ts"],
  ["src/protocol/own.ts", "../contracts/client.ts"],
  ["../contracts/messages.ts", "../contracts/client.ts"],
])("admits %s importing %s", (path, imported) => {
  const result = check(path, imported);
  expect(result.status, result.stdout + result.stderr).toBe(0);
});
