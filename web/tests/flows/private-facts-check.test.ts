// @vitest-environment node
import { pathToFileURL } from "node:url";
import { resolve } from "node:path";
import { spawnSync } from "node:child_process";
import { expect, it } from "vitest";

const evaluate = (expression: string): unknown => {
  const module = pathToFileURL(resolve("scripts/private-facts.mjs")).href;
  const result = spawnSync(
    process.execPath,
    [
      "--input-type=module",
      "-e",
      `import * as check from ${JSON.stringify(module)}; process.stdout.write(JSON.stringify(${expression}));`,
    ],
    { encoding: "utf8" },
  );
  expect(result.status, result.stderr).toBe(0);
  return JSON.parse(result.stdout);
};
const source = `const Page = () => {
  const [opened, setOpened] = useState<Document | null>(null);
  const [copied, setCopied] = useState<Document | null>(null);
};`;
const refusal = (line: number) => `src/Page.tsx(${line},31): error TS2554: Expected 2 arguments.`;
const findings = (output: string[], holders: Record<string, Record<string, string>>) =>
  evaluate(
    `check.privateFactFindings(${JSON.stringify(output.join("\n"))}, () => ${JSON.stringify(source)}, ${JSON.stringify(holders)})`,
  ) as string[];
const opened = { "src/Page.tsx": { opened: "It has a reason." } };

it("admits a declared holder", () => {
  expect(findings([refusal(2)], opened)).toEqual([]);
});

it("refuses another variable in a declared holder's place", () => {
  const found = findings([refusal(3)], opened);
  expect(found).toHaveLength(2);
  expect(found[0]).toContain('"copied" may not hold private facts.');
  expect(found[1]).toContain('"opened" is declared a holder of private facts but holds none.');
});

it("refuses a second variable of the same name", () => {
  expect(findings([refusal(2), refusal(2)], opened)).toHaveLength(1);
});

it("refuses every declaration when nothing was refused, as with React's own types", () => {
  expect(findings([], opened)).toHaveLength(1);
});

it("passes on an error without a place in the sources", () => {
  const error = "error TS5058: The specified path does not exist.";
  expect(findings([error], {})).toEqual([error]);
});

it.each([
  ["export { ReactNode, useState };", ["Key"]],
  ["export {\n  Key,\n  ReactNode,\n};\nexport declare const useState: StateHook;", []],
])("compares React's names with those in %j", (repeated, missing) => {
  const types = `declare namespace React {
    type Key = string;
    interface ReactNode {}
    function useState<S>(): S;
}
`;
  const found = evaluate(
    `check.missingReactNames(${JSON.stringify(types)}, ${JSON.stringify(repeated)})`,
  ) as string[];
  for (const name of missing) {
    expect(found).toContain(`private-facts/named-react.d.ts does not repeat React's "${name}".`);
  }
  expect(found.length === 0).toBe(missing.length === 0);
});

it("refuses types of React in a shape it cannot read", () => {
  expect(evaluate('check.missingReactNames("export type Key = string;", "")')).toHaveLength(1);
});
