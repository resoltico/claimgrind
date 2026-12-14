import { execFileSync } from "node:child_process";
import { readFileSync, readdirSync, realpathSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const approved = new Set([
  "MIT",
  "Apache-2.0",
  "BSD-2-Clause",
  "BSD-3-Clause",
  "ISC",
  "0BSD",
  "CC0-1.0",
]);
const webDirectory = resolve(dirname(fileURLToPath(import.meta.url)), "..");

/** @typedef {{name: string, version: string, license?: string, repository?: string | {url?: string}, optionalDependencies?: Record<string, string>}} PackageMetadata */

/** @param {PackageMetadata} metadata */
const repository = (metadata) =>
  typeof metadata.repository === "string" ? metadata.repository : metadata.repository?.url;

/** @param {string} directory */
const readLicense = (directory) => {
  const file = readdirSync(directory).find((name) => /^license(?:\.txt|\.md)?$/iu.test(name));
  return file === undefined ? undefined : readFileSync(resolve(directory, file), "utf8").trim();
};

/** @param {PackageMetadata} metadata @param {Map<string, {path: string, metadata: PackageMetadata}>} packages */
const sharedLicense = (metadata, packages) => {
  const react = packages.get("react");
  if (metadata.name === "client-only" && metadata.version === "0.0.1" && react !== undefined) {
    return readLicense(react.path);
  }
  // Canvas publishes the version-matched platform binaries under its shared upstream license.
  const canvas = packages.get("@napi-rs/canvas");
  if (
    canvas !== undefined &&
    canvas.metadata.optionalDependencies?.[metadata.name] === metadata.version &&
    canvas.metadata.version === metadata.version &&
    canvas.metadata.license === metadata.license &&
    repository(canvas.metadata) === repository(metadata)
  ) {
    return readLicense(canvas.path);
  }
  return undefined;
};

/** @param {string} directory */
export function productionLicenses(directory) {
  const root = realpathSync(directory);
  const paths = execFileSync("npm", ["ls", "--omit=dev", "--all", "--parseable"], {
    cwd: root,
    encoding: "utf8",
    maxBuffer: 16 * 1024 * 1024,
  })
    .trim()
    .split(/\r?\n/u);
  const packages = paths
    .filter((path) => path !== root)
    .map((path) => ({
      path,
      metadata: /** @type {PackageMetadata} */ (
        JSON.parse(readFileSync(resolve(path, "package.json"), "utf8"))
      ),
    }));
  if (packages.length === 0) {
    throw new Error("No installed production dependencies were found.");
  }
  const byName = new Map(packages.map((entry) => [entry.metadata.name, entry]));
  const dependencies = new Map();

  for (const { path, metadata } of packages) {
    const name = `${metadata.name}@${metadata.version}`;
    if (metadata.license === undefined || !approved.has(metadata.license)) {
      throw new Error(`${name} declares an unapproved production license: ${metadata.license}.`);
    }

    const licenseText = readLicense(path) ?? sharedLicense(metadata, byName);
    if (!licenseText) {
      throw new Error(`${name} does not provide reviewed redistribution license text.`);
    }

    dependencies.set(name, {
      name,
      licenses: metadata.license,
      repository: repository(metadata) ?? "Not supplied",
      licenseText,
    });
  }
  return [...dependencies.values()].sort((left, right) => left.name.localeCompare(right.name));
}

if (import.meta.main) {
  const dependencies = productionLicenses(webDirectory);
  process.stdout.write(`Checked production licenses for ${dependencies.length} packages.\n`);
}
