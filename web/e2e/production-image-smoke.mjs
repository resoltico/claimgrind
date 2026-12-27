import { readFileSync } from "node:fs";
import path from "node:path";
import { chromium, expect } from "@playwright/test";
import {
  clientsOfferingOfflineTokens,
  clientsReusingSession,
  signInOwner,
  verifyReplacedPassword,
} from "./identity-sign-in.mjs";
import { passkeyContext } from "./virtual-passkey.mjs";
import { consumerContractIdentity } from "../../contracts/client.ts";

const [origin, passwordFile] = process.argv.slice(2);
if (origin === undefined || passwordFile === undefined) {
  throw new Error("Supply the disposable production-template origin and synthetic password file.");
}

const browser = await chromium.launch();
try {
  // Infrastructure probes separately validate the synthetic certificate chain.
  const context = await passkeyContext(browser, { ignoreHTTPSErrors: true });
  const page = await context.newPage();
  await page.goto(origin);
  await page.waitForURL((url) => url.origin !== origin);
  const provider = new URL(page.url()).origin;
  const generated = readFileSync(passwordFile, "utf8").trim();
  await signInOwner(page, path.dirname(passwordFile), (url) => url.origin === origin);
  expect(await clientsReusingSession(context, provider, origin)).toEqual([]);
  expect(await clientsOfferingOfflineTokens(context, provider, origin)).toEqual([]);
  await verifyReplacedPassword(browser, provider, generated);
  await expect(page.getByRole("heading", { name: "Cases", exact: true })).toBeVisible();

  const session = await context.request.get(`${origin}/api/session`, {
    headers: { "ClaimGrind-Contract": consumerContractIdentity },
  });
  expect(session.status()).toBe(200);
  const body = await session.json();
  expect(body.outcome.data.authenticated).toBe(true);
  expect(body.outcome.data.contractIdentity).toBe(consumerContractIdentity);

  const lazy = page.waitForResponse(
    (response) => /\/assets\/.*RecoveryPanel.*\.js$/u.test(response.url()) && response.ok(),
  );
  await page.goto(`${origin}/recovery`);
  await lazy;
  await expect(page.getByRole("heading", { name: "Unconfirmed changes" })).toBeVisible();

  const viewer = await context.request.get(`${origin}/attachment-preview/viewer`);
  expect(viewer.status()).toBe(200);
  expect(viewer.headers()["content-security-policy"]).toContain("sandbox allow-scripts");
  expect(await viewer.text()).toContain("<canvas>");
} finally {
  await browser.close();
}
