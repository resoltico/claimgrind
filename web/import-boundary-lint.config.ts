import { coordinatorFiles } from "./browser-transport-lint.config.ts";
import type { OxlintConfig } from "oxlint";
import { join, parse } from "node:path";

type Override = NonNullable<OxlintConfig["overrides"]>[number];

const from = (folders: ReadonlyArray<string>) => folders.map((folder) => `./src/${folder}`);

/** Which way the folders of the frontend depend on each other. */
const folderZones = [
  {
    target: "./src/!(features|shell)/**",
    from: from(["features", "shell"]),
    message: "Only the shell and the entry points import features or the shell.",
  },
  {
    target: from(["api", "hooks", "operation", "recovery", "session"]),
    from: from(["ui", "components"]),
    message: "State and transport know nothing of the controls that show them.",
  },
  {
    target: "./src/ui",
    from: from(["api", "operation", "recovery", "session", "theme"]),
    message: "Controls get what they show from their caller.",
  },
  {
    target: "./src/components",
    from: from(["recovery", "theme"]),
    message: "Shared components depend on neither recovery nor the theme.",
  },
  {
    target: coordinatorFiles,
    from: "./src/presentation",
    message: "Keep presentation outside transport and request coordination.",
  },
];

/**
 * The import rules of the frontend in `web`, an absolute path. One override holds every zone, because
 * a later one for the same file would replace it.
 */
export const importBoundaryPolicy = (web: string): Override[] => {
  const { root } = parse(web);
  const allowed = (path: string) => join(web, path).slice(root.length);
  return [
    {
      files: ["src/**/*.ts", "src/**/*.tsx", "**/contracts/**"],
      rules: {
        "import-boundary/no-restricted-paths": [
          "error",
          {
            zones: [
              ...folderZones,
              {
                target: ["./src/protocol", "../contracts/!(messages).ts"],
                from: root,
                except: ["src/protocol/", "../contracts/"].map(allowed),
                message: "Pure modules import only protocol and contracts.",
              },
              {
                target: "../contracts/messages.ts",
                from: root,
                except: [
                  "../src/ClaimGrind.Presentation/Messages/Localization/en.json",
                  "../src/ClaimGrind.Presentation/Messages/Localization/lv.json",
                  "../src/ClaimGrind.Presentation/Messages/Localization/ar.json",
                  "src/protocol/",
                  "../contracts/",
                ].map(allowed),
              },
            ],
          },
        ],
      },
    },
    {
      files: ["src/protocol/**", "**/contracts/**"],
      rules: {
        "import-boundary/no-unresolved": "error",
        "import-boundary/no-nodejs-modules": "error",
      },
    },
    {
      files: ["src/protocol/**", "**/contracts/**", ...coordinatorFiles],
      rules: { "import/no-dynamic-require": ["error", { esmodule: true }] },
    },
  ];
};
