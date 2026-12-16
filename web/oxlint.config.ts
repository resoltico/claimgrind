import {
  browserTransportPolicy,
  coordinatorFiles,
  siblingTransportImport,
  transportAdapters,
  transportImport,
} from "./browser-transport-lint.config.ts";
import { defineConfig, type OxlintConfig } from "oxlint";
import { fileURLToPath } from "node:url";
import { parse } from "node:path";

const typedPresentationPolicy: NonNullable<OxlintConfig["overrides"]>[number] = {
  files: ["**/*.ts", "**/*.tsx"],
  rules: {
    "jsx-a11y/prefer-tag-over-role": "off",
    "react-hooks-js/config": "error",
    "react-hooks-js/error-boundaries": "error",
    "react-hooks-js/exhaustive-deps": "error",
    "react-hooks-js/gating": "error",
    "react-hooks-js/globals": "error",
    "react-hooks-js/immutability": "error",
    "react-hooks-js/incompatible-library": "error",
    "react-hooks-js/preserve-manual-memoization": "error",
    "react-hooks-js/purity": "error",
    "react-hooks-js/refs": "error",
    "react-hooks-js/rules-of-hooks": "error",
    "react-hooks-js/set-state-in-effect": "error",
    "react-hooks-js/set-state-in-render": "error",
    "react-hooks-js/static-components": "error",
    "react-hooks-js/unsupported-syntax": "error",
    "react-hooks-js/use-memo": "error",
    "react/no-danger": "error",
    "typescript/array-type": [
      "error",
      {
        default: "array",
        readonly: "generic",
      },
    ],
    "typescript/consistent-return": "off",
    "typescript/consistent-type-definitions": "off",
    "typescript/no-array-constructor": "error",
    "typescript/no-empty-object-type": "error",
    "typescript/no-explicit-any": "error",
    "typescript/no-namespace": "error",
    "typescript/no-require-imports": "error",
    "typescript/no-unused-expressions": "error",
    "typescript/no-unused-vars": "error",
    "typescript/prefer-readonly-parameter-types": "off",
    "typescript/switch-exhaustiveness-check": [
      "error",
      {
        considerDefaultExhaustiveForUnions: true,
      },
    ],
  },
  plugins: ["typescript"],
};

const checkout = fileURLToPath(new URL("../", import.meta.url));
const { root } = parse(checkout);
const allowed = (path: string) => fileURLToPath(new URL(path, import.meta.url)).slice(root.length);

const presentationImport = {
  group: ["**/features/**", "**/shell/**", "**/components/**", "**/presentation/**"],
  message: "Lower layers must not import presentation layers.",
};

const config: OxlintConfig = defineConfig({
  categories: {
    correctness: "error",
    suspicious: "error",
    pedantic: "error",
    perf: "error",
    style: "error",
  },
  env: {
    es2024: true,
  },
  plugins: ["eslint", "oxc", "react", "jsx-a11y", "import"],
  options: {
    denyWarnings: true,
    reportUnusedDisableDirectives: "error",
    typeAware: true,
  },
  rules: {
    "capitalized-comments": "off",
    complexity: [
      "error",
      {
        max: 12,
      },
    ],
    "func-style": "off",
    "id-length": "off",
    "init-declarations": "off",
    "max-lines": "off",
    "max-lines-per-function": "off",
    "max-params": "off",
    "max-statements": "off",
    "no-alert": "error",
    "no-continue": "off",
    "no-empty": "error",
    "no-empty-function": "error",
    "no-eq-null": "error",
    "no-inline-comments": "off",
    "no-magic-numbers": "off",
    "no-regex-spaces": "error",
    "no-ternary": "off",
    "no-use-before-define": [
      "error",
      {
        functions: false,
        classes: true,
        variables: true,
      },
    ],
    "no-useless-assignment": "error",
    "no-var": "error",
    "one-var": ["error", "never"],
    "prefer-named-capture-group": "off",
    "sort-imports": "off",
    "sort-keys": "off",
    "no-console": "error",
    "no-duplicate-imports": [
      "error",
      {
        allowSeparateTypeImports: true,
      },
    ],
    "react/function-component-definition": "off",
    "react/jsx-handler-names": "off",
    "react/jsx-max-depth": "off",
    "react/jsx-props-no-spreading": "off",
    "react/react-in-jsx-scope": "off",
    "import/no-cycle": "error",
    "no-restricted-imports": [
      "error",
      {
        patterns: [transportImport],
      },
    ],
    "import/consistent-type-specifier-style": "off",
    "import/default": "off",
    "import/exports-last": "off",
    "import/first": "off",
    "import/group-exports": "off",
    "import/max-dependencies": "off",
    "import/namespace": "off",
    "import/newline-after-import": "off",
    "import/no-absolute-path": "off",
    "import/no-anonymous-default-export": "off",
    "import/no-duplicates": "off",
    "import/no-empty-named-blocks": "off",
    "import/no-mutable-exports": "off",
    "import/no-named-as-default": "off",
    "import/no-named-as-default-member": "off",
    "import/no-named-default": "off",
    "import/no-named-export": "off",
    "import/no-namespace": "off",
    "import/no-nodejs-modules": "off",
    "import/no-self-import": "off",
    "import/no-unassigned-import": "off",
    "import/prefer-default-export": "off",
  },
  jsPlugins: [
    {
      name: "core-token",
      specifier: fileURLToPath(new URL("./scripts/core-token-lint.plugin.mjs", import.meta.url)),
    },
    {
      name: "presenter-message",
      specifier: fileURLToPath(
        new URL("./scripts/presenter-message-lint.plugin.mjs", import.meta.url),
      ),
    },
    {
      name: "react-hooks-js",
      specifier: "eslint-plugin-react-hooks",
    },
    {
      name: "import-boundary",
      specifier: fileURLToPath(
        new URL("./scripts/import-boundary-lint.plugin.mjs", import.meta.url),
      ),
    },
  ],
  settings: {
    "import-x/resolver": {
      typescript: {
        project: "tsconfig.app.json",
      },
    },
  },
  overrides: [
    {
      files: ["src/**/*.ts", "src/**/*.tsx"],
      rules: {
        "presenter-message/whole-messages": "error",
        "core-token/recommended-action": "error",
      },
    },
    {
      files: ["src/protocol/**/*.ts", "src/operation/**/*.ts"],
      rules: { "core-token/reply-kind": "error" },
    },
    {
      files: [
        "src/**/*.ts",
        "src/**/*.tsx",
        "tests/**/*.ts",
        "tests/**/*.tsx",
        "e2e/**/*.ts",
        "e2e/**/*.tsx",
      ],
      env: {
        browser: true,
      },
    },
    {
      files: [
        "scripts/**/*.mjs",
        "*.config.ts",
        "*.config.mjs",
        "e2e/**/*.ts",
        "tests/**/*.ts",
        "tests/**/*.tsx",
      ],
      env: {
        node: true,
      },
    },
    {
      files: ["scripts/**/*.mjs", "*.config.ts", "*.config.mjs"],
      rules: {
        "no-restricted-globals": [
          "error",
          "window",
          "document",
          "navigator",
          "localStorage",
          "sessionStorage",
          "self",
        ],
        "no-undef": "error",
      },
    },
    typedPresentationPolicy,
    ...browserTransportPolicy,
    {
      files: ["tests/**", "e2e/**"],
      env: {
        vitest: true,
      },
    },
    {
      files: ["tests/**/*.ts", "tests/**/*.tsx", "e2e/**/*.ts", "e2e/**/*.tsx"],
      rules: {
        "typescript/strict-void-return": "off",
        "typescript/no-unsafe-type-assertion": "off",
      },
      plugins: ["typescript"],
    },
    {
      files: ["tests/**", "e2e/**", "scripts/**"],
      rules: {
        "no-await-in-loop": "off",
      },
    },
    {
      files: coordinatorFiles,
      excludeFiles: transportAdapters,
      rules: {
        "no-restricted-imports": [
          "error",
          {
            patterns: [transportImport, presentationImport],
          },
        ],
      },
    },
    {
      files: ["src/api/**"],
      excludeFiles: transportAdapters,
      rules: {
        "no-restricted-imports": [
          "error",
          {
            patterns: [transportImport, siblingTransportImport, presentationImport],
          },
        ],
      },
    },
    {
      files: transportAdapters,
      rules: {
        "no-restricted-imports": [
          "error",
          {
            patterns: [presentationImport],
          },
        ],
      },
    },
    {
      files: ["src/protocol/**", "**/contracts/**"],
      env: { browser: false, node: false },
      rules: {
        "no-restricted-imports": [
          "error",
          {
            patterns: [
              {
                group: [
                  "react",
                  "react-*",
                  "node:*",
                  "**/features/**",
                  "**/shell/**",
                  "**/components/**",
                  "**/presentation/**",
                  "**/hooks/**",
                  "**/operation/**",
                  "**/utils/**",
                ],
                message: "Protocol modules are pure and import only protocol/contracts.",
              },
              {
                group: ["**/api/**"],
                allowTypeImports: false,
                message: "Protocol modules cannot import API implementation or types.",
              },
            ],
          },
        ],
        "no-restricted-globals": [
          "error",
          {
            globals: [
              "fetch",
              "XMLHttpRequest",
              "WebSocket",
              "EventSource",
              "setTimeout",
              "setInterval",
              "require",
              "Intl",
              "crypto",
              "process",
              "window",
              "navigator",
              "localStorage",
              "sessionStorage",
              "performance",
              "Date",
              "globalThis",
              "global",
              "self",
            ],
            checkGlobalObject: true,
          },
        ],
        "no-restricted-properties": [
          "error",
          {
            object: "Date",
            property: "now",
          },
          {
            object: "Math",
            property: "random",
          },
          {
            object: "globalThis",
            property: "fetch",
          },
          {
            object: "globalThis",
            property: "crypto",
          },
        ],
      },
    },
    {
      files: ["src/protocol/**", "**/contracts/**"],
      rules: {
        "import-boundary/no-unresolved": "error",
        "import-boundary/no-nodejs-modules": "error",
        "import-boundary/no-restricted-paths": [
          "error",
          {
            zones: [
              {
                target: ["./src/protocol", "../contracts/!(messages).ts"],
                from: root,
                except: ["./src/protocol/", "../contracts/"].map(allowed),
                message: "Pure modules import only protocol and contracts.",
              },
              {
                target: "../contracts/messages.ts",
                from: root,
                except: [
                  "../src/ClaimGrind.Presentation/Messages/Localization/en.json",
                  "../src/ClaimGrind.Presentation/Messages/Localization/lv.json",
                  "../src/ClaimGrind.Presentation/Messages/Localization/ar.json",
                  "./src/protocol/",
                  "../contracts/",
                ].map(allowed),
              },
            ],
          },
        ],
        "import/no-dynamic-require": ["error", { esmodule: true }],
      },
    },
    {
      files: coordinatorFiles,
      rules: {
        "import-boundary/no-restricted-paths": [
          "error",
          {
            zones: [
              {
                target: coordinatorFiles,
                from: "./src/presentation",
                message: "Keep presentation outside transport and request coordination.",
              },
            ],
          },
        ],
        "import/no-dynamic-require": ["error", { esmodule: true }],
      },
    },
  ],
});

export default config;
