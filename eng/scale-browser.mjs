import { copyFile, mkdtemp, rm } from "node:fs/promises";
import { readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { createRequire } from "node:module";
import { join } from "node:path";
import { performance } from "node:perf_hooks";

const require = createRequire(new URL("../web/package.json", import.meta.url));
const { firefox } = require("playwright");
const [config, origin] = process.argv.slice(2);
if (config === undefined || !/^https:\/\/localhost:\d+$/u.test(origin ?? "")) {
  throw new Error(
    "Usage: node eng/scale-browser.mjs CONFIG https://localhost:PORT",
  );
}

const profile = await mkdtemp(join(tmpdir(), "claimgrind-scale-browser-"));
try {
  // Reuse the evaluation CA trust without importing cookies, history or cached assets.
  for (const database of ["cert9.db", "key4.db"]) {
    await copyFile(
      join(config, "browser-profile", database),
      join(profile, database),
    );
  }
  const context = await firefox.launchPersistentContext(profile, {
    headless: true,
    viewport: { width: 1280, height: 900 },
  });
  try {
    const page = await context.newPage();
    const destination = origin + "/cases?view=NEEDS_ATTENTION";
    const worklist = page.locator('.worklist[aria-busy="false"] .data-table');
    const signInStart = performance.now();
    await page.goto(origin + "/people");
    await page.locator("#username").fill("owner");
    await page
      .locator("#password")
      .fill(readFileSync(join(config, "owner-login.password"), "utf8").trim());
    await Promise.all([
      page.waitForURL((url) => url.origin === origin),
      page.locator("#kc-login").click(),
    ]);
    await page
      .getByRole("heading", { name: "Accounts and access", exact: true })
      .waitFor();
    const browserSignInSeconds = (performance.now() - signInStart) / 1000;

    const start = performance.now();
    await page.goto(destination);
    await worklist.waitFor();
    process.stdout.write(
      JSON.stringify({
        firstWorklistSeconds: (performance.now() - start) / 1000,
        browserSignInSeconds,
      }) + "\n",
    );
  } finally {
    await context.close();
  }
} finally {
  await rm(profile, { recursive: true, force: true });
}
