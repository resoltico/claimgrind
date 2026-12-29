import { defineConfig, devices } from "@playwright/test";
import { tmpdir } from "node:os";
import { isAbsolute, resolve } from "node:path";

const requiredBaseURL = process.env["CLAIMGRIND_WEB_BASE_URL"] ?? "https://localhost:5443";

const localHttpsOrigin = (value: string): string => {
  const parsed = new URL(value);
  const port = Number.parseInt(parsed.port, 10);
  if (
    parsed.protocol !== "https:" ||
    parsed.hostname !== "localhost" ||
    !Number.isSafeInteger(port) ||
    port < 1 ||
    port > 65535 ||
    parsed.username.length > 0 ||
    parsed.password.length > 0 ||
    parsed.pathname !== "/" ||
    parsed.search.length > 0 ||
    parsed.hash.length > 0
  ) {
    throw new Error("Published browser tests must target one explicit local HTTPS origin.");
  }
  return parsed.origin;
};

const baseURL = localHttpsOrigin(requiredBaseURL);
const reportScope = process.env["CLAIMGRIND_WEB_E2E_ENGINE"] ?? "all";
const privateOutput =
  process.env["CLAIMGRIND_WEB_E2E_PRIVATE_OUTPUT_DIR"] ??
  resolve(tmpdir(), `claimgrind-playwright-private-${process.pid}`);

if (!["all", "chromium", "firefox", "webkit"].includes(reportScope)) {
  throw new Error("Published browser reports require one recognized engine scope.");
}
if (!isAbsolute(privateOutput)) {
  throw new Error("Published browser private output requires one absolute temporary directory.");
}

// The acceptance harness bounds each shard's whole run with the budget eng/ci_policy.py declares;
// a direct interactive run has no global bound.
const shardMinutes = process.env["CLAIMGRIND_WEB_E2E_SHARD_MINUTES"];
if (shardMinutes !== undefined && !/^[1-9][0-9]{0,3}$/u.test(shardMinutes)) {
  throw new Error("Published browser shard minutes must be one positive whole number.");
}
const globalTimeout = shardMinutes === undefined ? 0 : Number(shardMinutes) * 60_000;

// These tests wait for real minutes and need a server with short session limits, which the
// acceptance harness starts for them alone. Each has its own session, so they wait side by side.
const sessionLimits = process.env["CLAIMGRIND_WEB_E2E_SESSION_LIMITS"] === "short";
const sessionLimitsSpec = "**/session-limits.spec.ts";

const ordinary = sessionLimits
  ? { testMatch: sessionLimitsSpec }
  : { testIgnore: ["**/design-anatomy-classic*.spec.ts", sessionLimitsSpec] };

export default defineConfig({
  testDir: "./e2e",
  globalSetup: "./e2e/auth-setup.ts",
  // Specs mutate shared actor grants and relay state within one isolated fixture.
  fullyParallel: sessionLimits,
  forbidOnly: true,
  maxFailures: 0,
  // Bound one shard's matrix and workflow inventory, independently of per-test deadlines.
  globalTimeout,
  workers: sessionLimits ? 6 : 1,
  outputDir: privateOutput,
  reporter: [["list"], ["json", { outputFile: resolve(privateOutput, "playwright.json") }]],
  retries: 0,
  use: {
    baseURL,
    ignoreHTTPSErrors: true,
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
  },
  projects: [
    {
      name: "chromium",
      ...ordinary,
      use: { ...devices["Desktop Chrome"] },
    },
    {
      name: "chromium-classic",
      testMatch: ["**/design-anatomy-classic*.spec.ts", "**/design-worklist-density.spec.ts"],
      use: {
        ...devices["Desktop Chrome"],
        // macOS gives scrollbars no width unless a mouse is attached or its settings ask for one, and
        // then these checks have no gutter to measure. Chromium takes only the last list of disabled
        // features, so this one replaces Playwright's, which also stops Chromium's own requests to
        // the internet. The host rules keep the browser on this machine instead.
        launchOptions: {
          ignoreDefaultArgs: ["--hide-scrollbars"],
          args: [
            "--disable-features=OverlayScrollbar",
            "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1",
          ],
        },
      },
    },
    {
      name: "firefox",
      ...ordinary,
      grepInvert: /@chromium\b/u,
      use: { ...devices["Desktop Firefox"] },
    },
    {
      name: "webkit",
      ...ordinary,
      grepInvert: /@chromium\b/u,
      use: {
        ...devices["Desktop Safari"],
        // The trace's screenshots slow WebKit down with each test in one browser process. Six turns
        // of one design-matrix test took 45 s to 146 s with them, and nine took 45 s to 34 s
        // without them (Playwright 1.66.0, WebKit 2405, macOS). DOM snapshots, network, console and
        // the screenshot of a failure stay.
        trace: { mode: "retain-on-failure", screenshots: false },
      },
    },
  ],
});
