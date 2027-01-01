// Requires a real provider and ClaimGrind to agree on what proves a second factor, for the browser and
// for the CLI client: a password alone and the operator's one-time code never do, a passkey does, also
// in a token that was refreshed later. Someone new, whom reset-sign-in.mjs gave a password and a code,
// signs in; production-image-smoke.mjs shows the same for the owner's authenticator app.
// Usage: second-factor-smoke.mjs PROVIDER ORIGIN SIGN-IN-FILE
import { readFileSync } from "node:fs";
import { chromium, expect } from "@playwright/test";
import {
  cliAuthorization,
  cliRedirect,
  cliTokens,
  enrolPasskey,
  refreshedCliTokens,
  refusePasswordAlone,
  signInWithPasskey,
} from "./identity-sign-in.mjs";
import { bearerState, browserState } from "./requester-state.mjs";
import { passkeyContext } from "./virtual-passkey.mjs";

const [provider, origin, file] = process.argv.slice(2);
if (file === undefined) {
  throw new Error("Supply the provider, the origin and the file that reset-sign-in.mjs wrote.");
}
const [username, password, code] = readFileSync(file, "utf8")
  .trimEnd()
  .split("\n")
  .map((line) => line.slice(line.indexOf(": ") + 2));

const browser = await chromium.launch();
try {
  // As wide as a phone, where the provider's pages must fit too.
  const context = await passkeyContext(browser, {
    ignoreHTTPSErrors: true,
    viewport: { width: 320, height: 720 },
  });
  let current;
  const enrolled = await cliTokens(context, provider, async (page, done) => {
    current = await enrolPasskey(page, { username, password, code }, done);
  });
  expect(await bearerState(origin, enrolled), "the one-time code").toBe("SECOND_FACTOR_REQUIRED");

  const proven = await cliTokens(context, provider, signInWithPasskey);
  // Nobody has registered this person, which only a proven sign-in is told.
  expect(await bearerState(origin, proven), "a passkey").toBe("NOT_REGISTERED");
  // Keycloak states a method for no longer than its maximum age, which is no time by default.
  await new Promise((settled) => {
    setTimeout(settled, 3_000);
  });
  const refreshed = await refreshedCliTokens(context, provider, proven);
  expect(await bearerState(origin, refreshed), "a refreshed token").toBe("NOT_REGISTERED");

  const page = await context.newPage();
  await page.goto(origin);
  await page.waitForURL((url) => url.origin === new URL(provider).origin);
  await signInWithPasskey(page, (url) => url.origin === origin);
  expect(await browserState(context, origin), "a passkey in the browser").toBe("NOT_REGISTERED");

  // Other browsers, without the passkey: the command line's client and the Web client.
  for (const [address, landed] of [
    [cliAuthorization(provider), (url) => url.href.startsWith(cliRedirect)],
    [origin, (url) => url.origin === origin],
  ]) {
    const stranger = await passkeyContext(browser, { ignoreHTTPSErrors: true });
    const attempt = await stranger.newPage();
    await attempt.goto(address);
    await attempt.waitForURL((url) => url.origin === new URL(provider).origin);
    await refusePasswordAlone(attempt, { username, password: current }, landed);
    expect(new URL(attempt.url()).origin).toBe(new URL(provider).origin);
  }
} finally {
  await browser.close();
}
