// Completes the evaluation owner's sign-in at the local identity provider, as a person with a
// password manager and an authenticator app would. The generated owner password is temporary:
// the first sign-in replaces it and enrols TOTP. Both are kept beside the configuration's other
// private files (mode 0600), so later sign-ins in this or another process use the current ones.
import { createHash, createHmac, randomBytes } from "node:crypto";
import { existsSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import path from "node:path";
import { passkeyContext, requireVirtualPasskey } from "./virtual-passkey.mjs";

const files = (configuration) => ({
  password: path.join(configuration, "owner-login.password"),
  secret: path.join(configuration, "owner-totp.secret"),
  step: path.join(configuration, "owner-totp.step"),
});

const replace = (file, contents) => {
  const temporary = `${file}.${process.pid}.tmp`;
  writeFileSync(temporary, contents, { mode: 0o600, flag: "wx" });
  renameSync(temporary, file);
};

// RFC 6238 with Keycloak's default policy: HMAC-SHA1, 6 digits, 30 second steps.
export const totp = (secret, step) => {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(step));
  const digest = createHmac("sha1", secret).update(counter).digest();
  const offset = digest[digest.length - 1] & 0x0f;
  return String((digest.readUInt32BE(offset) & 0x7fffffff) % 1_000_000).padStart(6, "0");
};

// Keycloak refuses a code it already accepted, so each sign-in waits for an unused step.
const freshCode = async (configuration, secret) => {
  const { step } = files(configuration);
  const used = existsSync(step) ? Number(readFileSync(step, "utf8")) : -1;
  let current = Math.floor(Date.now() / 30_000);
  while (current <= used) {
    await new Promise((resolveDelay) => {
      setTimeout(resolveDelay, 1_000);
    });
    current = Math.floor(Date.now() / 30_000);
  }
  replace(step, `${current}\n`);
  return totp(secret, current);
};

const visible = async (locator) => (await locator.count()) > 0 && locator.first().isVisible();

/** Fills the username and password form, then completes any required action until `done(url)`. */
export const signInOwner = async (page, configuration, done) => {
  const paths = files(configuration);
  // Without an enrolled authenticator this is the first sign-in, which must demand both steps.
  // A provider that skips one still completes the sign-in, so their absence has to be refused here.
  const pending = new Set(existsSync(paths.secret) ? [] : ["a new password", "an authenticator"]);
  await requireVirtualPasskey(page);
  await page.locator("#username").fill("owner");
  await page.locator("#password").fill(readFileSync(paths.password, "utf8").trim());
  await Promise.all([page.waitForEvent("load"), page.locator("#kc-login").click()]);
  for (let attempt = 0; attempt < 20; attempt += 1) {
    await page.waitForLoadState("domcontentloaded");
    if (done(new URL(page.url()))) {
      if (pending.size > 0) {
        throw new Error(`The first sign-in did not ask for ${[...pending].join(" or ")}.`);
      }
      return;
    }
    if (await visible(page.locator("#password-new"))) {
      const replacement = randomBytes(24).toString("hex");
      await page.locator("#password-new").fill(replacement);
      await page.locator("#password-confirm").fill(replacement);
      await Promise.all([page.waitForEvent("load"), page.locator("#kc-submit").click()]);
      replace(paths.password, `${replacement}\n`);
      pending.delete("a new password");
      continue;
    }
    if (await visible(page.locator("#kc-totp-settings-form"))) {
      const secret = await page.locator("#totpSecret").inputValue();
      replace(paths.secret, secret);
      await page.locator("#totp").fill(await freshCode(configuration, secret));
      await page.locator("#userLabel").fill("Evaluation authenticator");
      await Promise.all([page.waitForEvent("load"), page.locator("#saveTOTPBtn").click()]);
      pending.delete("an authenticator");
      continue;
    }
    if (await visible(page.locator("#otp"))) {
      const secret = readFileSync(paths.secret, "utf8");
      await page.locator("#otp").fill(await freshCode(configuration, secret));
      await Promise.all([page.waitForEvent("load"), page.locator("#kc-login").click()]);
      continue;
    }
    await page.waitForTimeout(500);
  }
  if (!done(new URL(page.url()))) {
    throw new Error("The owner sign-in did not complete its required actions.");
  }
};

const authorization = (provider, client, redirect, parameters) => {
  const address = new URL("/realms/claimgrind/protocol/openid-connect/auth", provider);
  address.search = new URLSearchParams({
    client_id: client,
    redirect_uri: redirect,
    response_type: "code",
    scope: "openid",
    code_challenge: createHash("sha256").update(randomBytes(32)).digest("base64url"),
    code_challenge_method: "S256",
    state: randomBytes(16).toString("base64url"),
    ...parameters,
  }).toString();
  return address.href;
};

/** An address that signs in through the CLI client and ends at its unused loopback receiver. */
export const cliRedirect = "http://127.0.0.1:9";
export const cliAuthorization = (provider) =>
  authorization(provider, "claimgrind-cli", cliRedirect, {});

const clients = (origin) => [
  ["claimgrind-cli", cliRedirect],
  ["claimgrind-web", `${origin}/signin-oidc`],
];

/**
 * The ClaimGrind clients that get a code from the session `context` holds at the provider when the
 * address does not ask for a new authentication, or asks for none. Every other client must be
 * answered with the login form, or with login_required.
 */
export const clientsReusingSession = async (context, provider, origin) => {
  const reusing = [];
  for (const [client, redirect] of clients(origin)) {
    for (const parameters of [{}, { prompt: "none" }]) {
      const answer = await context.request.get(
        authorization(provider, client, redirect, parameters),
        { maxRedirects: 0 },
      );
      const landed = new URL(answer.headers().location ?? provider).searchParams;
      const refused =
        parameters.prompt === "none"
          ? landed.get("error") === "login_required"
          : answer.status() === 200 && (await answer.text()).includes('id="password"');
      if (landed.has("code")) {
        reusing.push(client);
      } else if (!refused) {
        throw new Error(`The provider gave ${client} neither a code nor its login form.`);
      }
    }
  }
  return [...new Set(reusing)];
};

/** The ClaimGrind clients that may request a refresh token which outlives the provider's session. */
export const clientsOfferingOfflineTokens = async (context, provider, origin) => {
  const offering = [];
  for (const [client, redirect] of clients(origin)) {
    const answer = await context.request.get(
      authorization(provider, client, redirect, { scope: "openid offline_access" }),
      { maxRedirects: 0 },
    );
    const landed = new URL(answer.headers().location ?? provider).searchParams;
    if (landed.get("error") !== "invalid_scope") {
      if (!landed.has("code") && answer.status() !== 200) {
        throw new Error(
          `The provider gave ${client} neither a code, its login form nor invalid_scope.`,
        );
      }
      offering.push(client);
    }
  }
  return offering;
};

/** Proves that the provider no longer accepts the password the first sign-in replaced. */
export const verifyReplacedPassword = async (browser, provider, replaced) => {
  const context = await passkeyContext(browser, { ignoreHTTPSErrors: true });
  try {
    const page = await context.newPage();
    await page.goto(cliAuthorization(provider));
    await page.locator("#username").fill("owner");
    await page.locator("#password").fill(replaced);
    await Promise.all([page.waitForEvent("load"), page.locator("#kc-login").click()]);
    if (!(await visible(page.locator("#password")))) {
      throw new Error("The provider still accepts the password the first sign-in replaced.");
    }
  } finally {
    await context.close();
  }
};
