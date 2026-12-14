import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";

const version = "3.54.0";
/** @type {ReadonlyArray<readonly [extension: string, sha256: string]>} */
const originalModules = [
  ["cjs", "f271dbdc67981048b11e35eb02e2d94ae258908b72bcce54606d1aa743d7aee0"],
  ["js", "e60e86801357c47be562e3dfd7d2e0e32b08ca5045292d1fc272d3c103326859"],
  ["mjs", "eda64422dc98d8db3e623be3dcf87396ece0dc6ba8951227f1ba02008dcb0330"],
];

const moduleDirectory = "dist/private/live-announcer";
const changeNotice =
  "/*! ClaimGrind modifies React Aria to style live announcements through external CSS. */";
const review =
  "Review the React Aria LiveAnnouncer transform and the locked dependency. Run npm ci to replace an older patched installation.";

/** @param {string} id */
const originalModule = (id) => {
  if (id.startsWith("\0")) {
    return undefined;
  }
  const [path] = id.replaceAll("\\", "/").split("?");
  const match = originalModules.find(([extension]) =>
    path?.endsWith(`/node_modules/react-aria/${moduleDirectory}/LiveAnnouncer.${extension}`),
  );
  return path !== undefined && match !== undefined
    ? { path, extension: match[0], sha256: match[1] }
    : undefined;
};

/** @param {string} source @param {string} extension @param {string} expected */
const checkOriginal = (source, extension, expected) => {
  if (createHash("sha256").update(source).digest("hex") !== expected) {
    throw new Error(
      `Unexpected react-aria ${version} source in LiveAnnouncer.${extension}. ${review}`,
    );
  }
};

/** @returns {import("vite").Plugin} */
export default function reactAriaLiveAnnouncer() {
  return {
    name: "claimgrind-react-aria-live-announcer",
    enforce: "pre",
    buildStart() {
      // Detect package layout changes even when an updated package no longer loads these modules.
      const manifest = createRequire(import.meta.url).resolve("react-aria/package.json");
      const installed = JSON.parse(readFileSync(manifest, "utf8")).version;
      if (installed !== version) {
        throw new Error(`Expected react-aria ${version}, found ${installed}. ${review}`);
      }
      const directory = join(dirname(manifest), moduleDirectory);
      for (const [extension, expected] of originalModules) {
        const source = readFileSync(join(directory, `LiveAnnouncer.${extension}`), "utf8");
        checkOriginal(source, extension, expected);
      }
    },
    transform(source, id) {
      const original = originalModule(id);
      if (original === undefined) {
        return null;
      }
      const upstream = readFileSync(original.path, "utf8");
      checkOriginal(upstream, original.extension, original.sha256);
      // The Vite dev loader blanks source map directives before calling transform.
      const directive = `//# sourceMappingURL=LiveAnnouncer.${original.extension}.map`;
      if (
        source !== upstream &&
        source !== upstream.replace(directive, " ".repeat(directive.length))
      ) {
        throw new Error(
          `Unexpected transform input in LiveAnnouncer.${original.extension}. ${review}`,
        );
      }
      return {
        code: source.replace(/Object\.assign\(this\.node\.style, \{[\s\S]*?\}\);/u, changeNotice),
        map: null,
      };
    },
  };
}

/** @param {{moduleIds: readonly string[]}} chunk */
export function reactAriaLiveAnnouncerBanner(chunk) {
  // Minification can remove source comments. Mark the chunk that contains the modified module.
  return chunk.moduleIds.some((id) => originalModule(id) !== undefined) ? changeNotice : "";
}
