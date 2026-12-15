import { readFileSync } from "node:fs";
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

const context = await firefox.launchPersistentContext(
  join(config, "browser-profile"),
  {
    headless: true,
    viewport: { width: 1280, height: 900 },
  },
);
try {
  const page = context.pages()[0] ?? (await context.newPage());
  const destination = origin + "/cases?view=NEEDS_ATTENTION";
  const worklist = page.locator('.worklist[aria-busy="false"] .data-table');
  const login = page.locator("#username");
  await page.goto(destination);
  await login.or(worklist).first().waitFor();
  if (await login.isVisible()) {
    await page.locator("#username").fill("owner");
    await page
      .locator("#password")
      .fill(readFileSync(join(config, "owner-login.password"), "utf8").trim());
    await Promise.all([
      page.waitForURL((url) => url.origin === origin),
      page.locator("#kc-login").click(),
    ]);
  }
  await worklist.waitFor();
  const start = performance.now();
  await page.reload();
  await worklist.waitFor();
  process.stdout.write(
    JSON.stringify({ worklistSeconds: (performance.now() - start) / 1000 }) +
      "\n",
  );
} finally {
  await context.close();
}
