// Type-checks the sources against state hooks that refuse private facts (private-facts/react.d.ts).
// Each holder must be declared by name, with its reason. A declared holder that is no longer
// refused fails too, which also proves that the check applied: with React's own types nothing
// would be refused, and every declaration would be stale.
import { spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { privateFactHolders } from "../private-facts/holders.mjs";

const root = fileURLToPath(new URL("..", import.meta.url));
const tsc = resolve(root, "node_modules/typescript/bin/tsc");

/**
 * The variable whose declaration contains the refused call.
 * @param {string} source @param {number} line @param {number} column
 */
const holderAt = (source, line, column) => {
  const lines = source.split("\n").slice(0, line);
  const before = [...lines.slice(0, -1), (lines.at(-1) ?? "").slice(0, column - 1)].join("\n");
  return [...before.matchAll(/\bconst\s+[[{]?\s*(\w+)/gu)].at(-1)?.[1] ?? "?";
};

/**
 * @param {string} output What tsc wrote.
 * @param {(path: string) => string} read
 * @param {Record<string, Record<string, string>>} holders Reasons by path and variable.
 */
export const privateFactFindings = (output, read, holders) => {
  const findings = [];
  /** @type {Set<string>} */
  const seen = new Set();
  for (const line of output.split("\n")) {
    const match = /^(.+?)\((\d+),(\d+)\): error TS\d+:/u.exec(line);
    const [, file, row, column] = match ?? [];
    if (file === undefined) {
      if (/\berror TS/u.test(line)) {
        findings.push(line);
      }
      continue;
    }
    const path = file.split(sep).join("/");
    const name = holderAt(read(path), Number(row), Number(column));
    const key = `${path} ${name}`;
    if (holders[path]?.[name] === undefined || seen.has(key)) {
      findings.push(`${line}\n  "${name}" may not hold private facts.`);
    }
    seen.add(key);
  }
  for (const [path, names] of Object.entries(holders)) {
    for (const name of Object.keys(names)) {
      if (!seen.has(`${path} ${name}`)) {
        findings.push(`${path}: "${name}" is declared a holder of private facts but holds none.`);
      }
    }
  }
  return findings;
};

/** @param {string} types @param {string} repeated */
export const missingReactNames = (types, repeated) => {
  const start = types.indexOf("declare namespace React {");
  const end = types.indexOf("\n}\n", start);
  if (start === -1 || end === -1) {
    return ["React's types have another shape, so their names can't be compared."];
  }
  const names = types
    .slice(start, end)
    .matchAll(/^ {4}(?:export )?(?:abstract )?[a-z]+ ([\w$]+)/gmu);
  return [...new Set([...names].map(([, name]) => name))]
    .filter(
      (name) => !new RegExp(`^(?:  ${name},|export declare const ${name}:)`, "mu").test(repeated),
    )
    .map((name) => `private-facts/named-react.d.ts does not repeat React's "${name}".`);
};

export const checkPrivateFacts = (project = "tsconfig.private-facts.json") => {
  const run = spawnSync(process.execPath, [tsc, "-p", project, "--pretty", "false"], {
    cwd: root,
    encoding: "utf8",
    maxBuffer: 64 * 1024 * 1024,
  });
  if (run.error !== undefined || run.status === null) {
    return [`tsc did not finish: ${run.error?.message ?? run.signal}.`];
  }
  /** @param {string} path */
  const read = (path) => readFileSync(resolve(root, path), "utf8");
  return [
    ...missingReactNames(
      read("node_modules/@types/react/index.d.ts"),
      read("private-facts/named-react.d.ts"),
    ),
    ...privateFactFindings(run.stdout + run.stderr, read, privateFactHolders),
  ];
};
