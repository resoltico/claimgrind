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

export default defineConfig({
  testDir: "./e2e",
  globalSetup: "./e2e/auth-setup.ts",
  // Specs mutate shared actor grants and relay state within one isolated fixture.
  fullyParallel: false,
  forbidOnly: true,
  maxFailures: 0,
  // Bound the complete matrix and workflow inventory, independently of per-test deadlines.
  globalTimeout: 20 * 60_000,
  workers: 1,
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
      testIgnore: "**/design-anatomy-classic*.spec.ts",
      use: { ...devices["Desktop Chrome"] },
    },
    {
      name: "chromium-classic",
      testMatch: ["**/design-anatomy-classic*.spec.ts", "**/design-worklist-density.spec.ts"],
      use: {
        ...devices["Desktop Chrome"],
        launchOptions: { ignoreDefaultArgs: ["--hide-scrollbars"] },
      },
    },
    {
      name: "firefox",
      testIgnore: "**/design-anatomy-classic*.spec.ts",
      grepInvert: /@chromium\b/u,
      use: { ...devices["Desktop Firefox"] },
    },
    {
      name: "webkit",
      testIgnore: "**/design-anatomy-classic*.spec.ts",
      grepInvert: /@chromium\b/u,
      use: { ...devices["Desktop Safari"] },
    },
  ],
});
