// Starts and closes each named engine of the pinned Playwright, and refuses when one does not start.
// A path that exists is not enough: headless Chromium is a download of its own, which
// executablePath() does not name. The history probe needs the full one, so both are started.
import { createRequire } from "node:module";

const playwright = createRequire(
  new URL("../web/package.json", import.meta.url),
)("@playwright/test");
const forms = { chromium: [{}, { channel: "chromium" }] };

for (const engine of new Set(process.argv.slice(2))) {
  try {
    for (const form of forms[engine] ?? [{}]) {
      const browser = await playwright[engine].launch(form);
      await browser.close();
    }
  } catch (error) {
    const reason = String(error?.message ?? error).split("\n", 1)[0];
    process.stderr.write(
      `The selected stages need Playwright's ${engine}, which does not start: ${reason}\n` +
        "Run `bash eng/verify.sh browsers`, then retry.\n",
    );
    process.exit(69);
  }
}
