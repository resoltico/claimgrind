// Completes the evaluation owner's sign-in at the local identity provider, as a person with a
// password manager and an authenticator app would. The generated owner password is temporary:
// the first sign-in replaces it and enrols TOTP. Both are kept beside the configuration's other
// private files (mode 0600), so later sign-ins in this or another process use the current ones.
import { createHmac, randomBytes } from "node:crypto";
import { existsSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import path from "node:path";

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
  await page.locator("#username").fill("owner");
  await page.locator("#password").fill(readFileSync(paths.password, "utf8").trim());
  await Promise.all([page.waitForEvent("load"), page.locator("#kc-login").click()]);
  for (let attempt = 0; attempt < 20; attempt += 1) {
    await page.waitForLoadState("domcontentloaded");
    if (done(new URL(page.url()))) {
      return;
    }
    if (await visible(page.locator("#password-new"))) {
      const replacement = randomBytes(24).toString("hex");
      await page.locator("#password-new").fill(replacement);
      await page.locator("#password-confirm").fill(replacement);
      await Promise.all([page.waitForEvent("load"), page.locator("#kc-submit").click()]);
      replace(paths.password, `${replacement}\n`);
      continue;
    }
    if (await visible(page.locator("#kc-totp-settings-form"))) {
      const secret = await page.locator("#totpSecret").inputValue();
      replace(paths.secret, secret);
      await page.locator("#totp").fill(await freshCode(configuration, secret));
      await page.locator("#userLabel").fill("Evaluation authenticator");
      await Promise.all([page.waitForEvent("load"), page.locator("#saveTOTPBtn").click()]);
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
