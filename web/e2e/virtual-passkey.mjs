// Passkeys in automated sign-ins. Without a virtual device a page would ask the machine's own, and so
// a security key that someone has plugged in. Every browser context that opens the evaluation
// provider's pages therefore comes from here, and nothing is pressed on a passkey page before the page
// itself shows that its passkey calls are replaced. The acceptance tests sign in at a realm of their
// own, whose sign-in has no passkey step.

/** A context whose passkey calls Playwright answers, in every engine. */
export const passkeyContext = async (browser, options) => {
  const context = await browser.newContext(options);
  await context.credentials.install();
  return context;
};

/** Refuses a page whose passkey calls would reach the browser's own implementation. */
export const requireVirtualPasskey = async (page) => {
  const replaced = await page.evaluate(() => {
    const { credentials } = navigator;
    return (
      credentials !== undefined &&
      ["create", "get"].every(
        (name) =>
          Object.hasOwn(credentials, name) &&
          !Function.prototype.toString.call(credentials[name]).includes("[native code]"),
      )
    );
  });
  if (!replaced) {
    throw new Error("This page has no virtual passkey, so a real device could be asked.");
  }
};
