// Signs the owner in at a realm an earlier release wrote, then states which ClaimGrind clients get a
// code from that session or may request offline tokens: every one before
// deployment/update-identity-realm.mjs, none after it.
// Both runs use the one session kept in the private directory.
import { existsSync } from "node:fs";
import path from "node:path";
import { chromium, expect } from "@playwright/test";
import {
  cliAuthorization,
  cliRedirect,
  clientsOfferingOfflineTokens,
  clientsReusingSession,
  signInOwner,
} from "./identity-sign-in.mjs";

const [provider, origin, directory, expected] = process.argv.slice(2);
if (directory === undefined || !["reused", "fresh"].includes(expected)) {
  throw new Error("Supply the provider, the origin, a private directory and reused or fresh.");
}
const session = path.join(directory, "session.json");
const browser = await chromium.launch();
try {
  const context = await browser.newContext({
    ignoreHTTPSErrors: true,
    ...(existsSync(session) ? { storageState: session } : {}),
  });
  if (!existsSync(session)) {
    const page = await context.newPage();
    // The receiver is not running: the sign-in is complete once the browser is sent to it.
    let landed = false;
    page.on("request", (request) => {
      landed ||= request.url().startsWith(`${cliRedirect}/?`);
    });
    await page.goto(cliAuthorization(provider));
    await signInOwner(page, directory, () => landed);
    await context.storageState({ path: session });
  }
  const affected = expected === "reused" ? ["claimgrind-cli", "claimgrind-web"] : [];
  expect(await clientsReusingSession(context, provider, origin)).toEqual(affected);
  expect(await clientsOfferingOfflineTokens(context, provider, origin)).toEqual(affected);
} finally {
  await browser.close();
}
