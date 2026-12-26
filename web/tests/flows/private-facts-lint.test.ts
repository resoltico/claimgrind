// @vitest-environment node
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { spawnSync } from "node:child_process";
import { expect, it } from "vitest";
import { importPolicy } from "../../private-facts-lint.config";

const check = (path: string, source: string) => {
  const root = mkdtempSync(join(tmpdir(), "claimgrind-private-facts-lint-"));
  try {
    const config = join(root, ".oxlintrc.json");
    const fixture = join(root, path);
    writeFileSync(
      config,
      JSON.stringify({ categories: { correctness: "off" }, overrides: importPolicy }),
    );
    mkdirSync(dirname(fixture), { recursive: true });
    writeFileSync(fixture, source);
    return spawnSync(
      process.execPath,
      [resolve("node_modules/oxlint/bin/oxlint"), "-c", config, fixture],
      { cwd: root, encoding: "utf8" },
    );
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
};
const request = 'import { requestEndpoint } from "../../api/service"; requestEndpoint();';

it.each([
  ["src/features/work/New.tsx", request, "Ask with useAskPrivately"],
  [
    "src/features/work/New.tsx",
    'import { service } from "../../api/service"; service.get();',
    "Ask with useAskPrivately",
  ],
  ...["src/features/work/New.tsx", "src/presentation/new.ts", "src/hooks/useEndpoint.ts"].map(
    (path) => [
      path,
      'import { openNotice } from "../../api/outcomes"; openNotice();',
      "Use readerNotice or accessNotice",
    ],
  ),
  ...[
    "src/features/work/WorkOperation.tsx",
    "src/hooks/new.ts",
    "src/operation/useOperation.ts",
  ].map((path) => [
    path,
    'import { openedWith } from "../../operation/opening"; openedWith();',
    "Render OpenedEditor or OpenedWorkOperation",
  ]),
  ...[
    "import React from 'react'; React.useState();",
    "import * as React from 'react'; React.useOptimistic();",
    "import { Component } from 'react'; new Component();",
    "import { PureComponent } from 'react'; new PureComponent();",
    "import { createRef } from 'react'; createRef();",
    "import { useActionState } from 'react'; useActionState();",
    "import { useDeferredValue } from 'react'; useDeferredValue();",
    "import { useOptimistic } from 'react'; useOptimistic();",
  ].flatMap((source) =>
    ["src/features/work/New.tsx", "src/hooks/useEndpoint.ts"].map((path) => [
      path,
      source,
      "Keep state with useState, useRef or useReducer",
    ]),
  ),
])("refuses in %s: %s", (path, source, message) => {
  const result = check(path, source);
  expect(result.status, result.stdout + result.stderr).toBe(1);
  expect(result.stdout).toContain(message);
});

it.each([
  ["src/hooks/usePrivateAnswer.ts", request],
  [
    "src/features/operation/useOpened.ts",
    'import { openedWith } from "../../operation/opening"; openedWith();',
  ],
  [
    "src/features/work/New.tsx",
    'import { Openings } from "../../operation/opening"; new Openings();',
  ],
  ["src/api/attachments.ts", 'import { openNotice } from "./outcomes"; openNotice();'],
  [
    "src/features/work/New.tsx",
    'import { accessNotice } from "../../api/outcomes"; accessNotice();',
  ],
  [
    "src/features/work/New.tsx",
    'import { apiEndpoints } from "../../api/service"; import { useEffect } from "react"; useEffect(apiEndpoints);',
  ],
])("admits in %s: %s", (path, source) => {
  const result = check(path, source);
  expect(result.status, result.stdout + result.stderr).toBe(0);
});
