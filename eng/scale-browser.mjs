import { copyFile, mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { createRequire } from "node:module";
import { join } from "node:path";
import { performance } from "node:perf_hooks";
import {
  enrolOwner,
  ownerEnrolled,
  signInOwner,
} from "../web/e2e/identity-sign-in.mjs";

const require = createRequire(new URL("../web/package.json", import.meta.url));
const { firefox } = require("playwright");
const [config, origin] = process.argv.slice(2);
if (config === undefined || !/^https:\/\/claimgrind\.localhost:\d+$/u.test(origin ?? "")) {
  throw new Error(
    "Usage: node eng/scale-browser.mjs CONFIG https://claimgrind.localhost:PORT",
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
    // A passkey page may ask only this virtual device; see web/e2e/virtual-passkey.mjs.
    await context.credentials.install();
    const page = await context.newPage();
    // The workspace opens first and then sends the person to the provider.
    const openProvider = async () => {
      await page.goto(origin + "/people");
      await page.waitForURL((url) => url.origin !== origin);
    };
    // The owner's first sign-in opens nothing in ClaimGrind, so it stays out of the measurement.
    if (!ownerEnrolled(config)) {
      await openProvider();
      await enrolOwner(page, config, (url) => url.origin === origin);
      await context.clearCookies();
    }
    const destination = origin + "/cases?view=NEEDS_ATTENTION";
    const worklist = page.locator('.worklist[aria-busy="false"] .data-table');
    const signInStart = performance.now();
    await openProvider();
    // Includes any wait for an unused authenticator step, up to 30 s.
    await signInOwner(page, config, (url) => url.origin === origin);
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
