// Requires a real provider's sign-outs to end the owner's ClaimGrind sessions, on the evaluation stack
// as it is delivered. Signing out one browser at the provider ends that browser's session alone, also
// after an approval; "Sign out all devices" on the provider's account page, which the imported owner
// must be able to open, ends every one, and an open page then hides what was typed and asks for a new
// sign-in. As a control, ClaimGrind keeps a session when the provider is not told where to report.
// Usage: provider-sign-out-smoke.mjs CONFIG PROVIDER ORIGIN
import { randomUUID } from "node:crypto";
import { chromium, expect } from "@playwright/test";
import { consumerContractIdentity } from "../../contracts/client.ts";
import { administerIdentity } from "../../deployment/identity-administration.mjs";
import { enrolOwner, ownerEnrolled, signInOwner } from "./identity-sign-in.mjs";
import { browserState } from "./requester-state.mjs";
import { passkeyContext } from "./virtual-passkey.mjs";

const [configuration, provider, origin] = process.argv.slice(2);
if (origin === undefined) {
  throw new Error("Supply the configuration directory, the provider and the origin.");
}

const browser = await chromium.launch();
const newBrowser = () => passkeyContext(browser, { ignoreHTTPSErrors: true, locale: "en" });
const opened = (url) => url.origin === origin && !url.pathname.startsWith("/signin-");

const signIn = async (context) => {
  const page = await context.newPage();
  await page.goto(`${origin}/cases`);
  await page.waitForURL((url) => url.origin === provider);
  await signInOwner(page, configuration, opened);
  await expect(page.getByRole("heading", { name: "Cases", exact: true })).toBeVisible();
  return page;
};

const headers = { "ClaimGrind-Contract": consumerContractIdentity };
const signedIn = async (context) => {
  const answer = await context.request.get(`${origin}/api/session`, { headers });
  return (await answer.json()).outcome.data.authenticated;
};

/** Completes an approval in the browser's own session at the provider and keeps it unused. */
const approve = async (context) => {
  const session = await context.request.get(`${origin}/api/session`, { headers });
  const { antiforgeryToken } = (await session.json()).outcome.data;
  const approvalId = randomUUID();
  const started = await context.request.post(`${origin}/api/approval.start`, {
    headers: { ...headers, Origin: origin, "X-ClaimGrind-Antiforgery": antiforgeryToken },
    data: { request: { kind: "DISCLOSURE_TRAIL", approvalId, request: { limit: 1 } } },
  });
  const window = await context.newPage();
  await window.goto((await started.json()).outcome.data.location);
  await expect(window.locator("#claimgrind-approval")).toBeVisible();
  // ClaimGrind's last page closes its window.
  const closed = window.waitForEvent("close").then(() => true);
  const ended = signInOwner(window, configuration, opened).catch((error) => {
    if (!window.isClosed()) {
      throw error;
    }
  });
  await Promise.race([closed, ended]);
  await expect
    .poll(async () => (await context.cookies()).some(({ name }) => name.includes(approvalId)), {
      message: "the approval",
    })
    .toBe(true);
};

const signOutAtProvider = async (context) => {
  const page = await context.newPage();
  await page.goto(`${provider}/realms/claimgrind/protocol/openid-connect/logout`);
  await Promise.all([page.waitForEvent("load"), page.locator("#kc-logout").click()]);
  await page.close();
};

const signOutEverywhere = async (context) => {
  const page = await context.newPage();
  await page.goto(`${provider}/realms/claimgrind/account/account-security/device-activity`);
  const everywhere = page.getByRole("button", { name: "Sign out all devices" });
  await expect(everywhere.or(page.locator("#password"))).toBeVisible({ timeout: 15_000 });
  if (await page.locator("#password").isVisible()) {
    await signInOwner(page, configuration, (url) => url.pathname.includes("/account/"));
  }
  // It is offered only to someone who may use the page and has more than one session.
  await everywhere.click();
  await page.getByRole("button", { name: "Confirm", exact: true }).click();
};

const reporting = ["backchannel.logout.url", "backchannel.logout.session.required"];

/** Runs `work` while the provider is not told where to report a sign-out. */
const withoutReporting = async (work) => {
  let finished = false;
  await administerIdentity(
    configuration,
    "The provider may still not report sign-outs.",
    async ({ admin }) => {
      const [declared] = await admin("GET", "/clients?clientId=claimgrind-web");
      const target = `/clients/${declared.id}`;
      // Keycloak keeps an attribute that is only left out, and removes one that is empty.
      const removed = Object.fromEntries(reporting.map((name) => [name, ""]));
      await admin("PUT", target, {
        ...declared,
        attributes: { ...declared.attributes, ...removed },
      });
      try {
        await work();
      } finally {
        await admin("PUT", target, declared);
      }
      finished = true;
    },
  );
  if (!finished || process.exitCode) {
    throw new Error("The control did not finish.");
  }
};

try {
  const first = await newBrowser();
  const second = await newBrowser();
  if (!ownerEnrolled(configuration)) {
    const page = await first.newPage();
    await page.goto(origin);
    await page.waitForURL((url) => url.origin === provider);
    await enrolOwner(page, configuration, opened);
    await first.clearCookies();
    await page.close();
  }

  await signIn(first);
  await approve(first);
  const waiting = await signIn(second);
  await waiting.getByRole("link", { name: "Open a case", exact: true }).click();
  const typed = "TYPED-BEFORE-THE-SIGN-OUT";
  await waiting.getByRole("textbox", { name: "Policy number", exact: true }).fill(typed);
  await signOutAtProvider(first);
  await expect.poll(() => signedIn(first), { message: "the browser signed out" }).toBe(false);
  expect(await browserState(second, origin), "the other browser").toBe("ACTIVE");

  await signIn(first);
  await signOutEverywhere(first);
  for (const context of [first, second]) {
    await expect.poll(() => signedIn(context), { message: "every browser" }).toBe(false);
  }
  await expect(waiting.getByRole("link", { name: "Sign in", exact: true })).toBeVisible({
    timeout: 30_000,
  });
  // Nobody may be at that screen, so what was typed there is no longer in the page.
  await expect(waiting.getByText("The text that you typed is kept in this tab.")).toBeVisible();
  const left = await waiting.evaluate(() => [
    document.documentElement.outerHTML,
    ...Array.from(document.querySelectorAll("input, textarea"), ({ value }) => value),
  ]);
  expect(left.join("\n")).not.toContain(typed);

  await withoutReporting(async () => {
    await signIn(first);
    await signOutAtProvider(first);
    // Longer than the provider waits for an answer to its message.
    await new Promise((settled) => {
      setTimeout(settled, 6_000);
    });
    expect(await browserState(first, origin), "without the setting").toBe("ACTIVE");
  });
} finally {
  await browser.close();
}
