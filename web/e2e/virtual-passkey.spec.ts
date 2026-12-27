import { expect, test } from "@playwright/test";
import { passkeyContext, requireVirtualPasskey } from "./virtual-passkey.mjs";

// The page never calls the passkey interface, so this check cannot reach a real device itself.
const page = "https://passkey.claimgrind.test/";

test("a passkey page without a virtual device is refused, and one with it is not @engine", async ({
  browser,
}) => {
  for (const [open, refused] of [
    [() => browser.newContext(), true],
    [() => passkeyContext(browser), false],
  ] as const) {
    const context = await open();
    try {
      await context.route(page, (route) =>
        route.fulfill({ contentType: "text/html", body: "<title>Synthetic</title>" }),
      );
      const opened = await context.newPage();
      await opened.goto(page);
      const check = requireVirtualPasskey(opened);
      await (refused
        ? expect(check).rejects.toThrow("no virtual passkey")
        : expect(check).resolves.toBeUndefined());
    } finally {
      await context.close();
    }
  }
});
