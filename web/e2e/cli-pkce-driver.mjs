import { readFileSync, renameSync, writeFileSync } from "node:fs";
import http from "node:http";
import process from "node:process";
import { URL } from "node:url";
import { chromium } from "@playwright/test";
import {
  browserReturn,
  browserCompletion,
  callbackAddress,
  isAuthorizationResponse,
} from "./cli-browser-return.mjs";
import { missingBrowser } from "./missing-browser.mjs";

const progressFile = process.env.CLAIMGRIND_CLI_TEST_PROGRESS_FILE;
const retainCompletion = (completion) => {
  try {
    if (progressFile) {
      const temporary = `${progressFile}.closed.tmp`;
      writeFileSync(temporary, `${completion}\n`, { mode: 0o600, flag: "wx" });
      renameSync(temporary, `${progressFile}.closed`);
    }
  } catch {
    process.exitCode = 1;
  }
};
const refuseLaunch = () => {
  retainCompletion("not-started");
  process.exit(2);
};
let completion = "not-started";

let authorization;
try {
  authorization = new URL(process.argv[2] ?? "");
} catch {
  refuseLaunch();
}
const mode = process.env.CLAIMGRIND_CLI_TEST_AUTH_MODE;
const credentialsFile = process.env.CLAIMGRIND_CLI_TEST_CREDENTIALS_FILE;
const issuerText = process.env.CLAIMGRIND_CLI_TEST_ISSUER;
const clientIds = [
  process.env.CLAIMGRIND_CLI_TEST_PUBLIC_CLIENT_ID,
  process.env.CLAIMGRIND_CLI_TEST_APPROVAL_CLIENT_ID,
].filter(Boolean);
let currentStage = "start";
const progress = (stage) => {
  currentStage = stage;
  if (progressFile) {
    writeFileSync(progressFile, `${stage}\n`, { mode: 0o600 });
  }
};
progress("driver-started");

let issuer;
try {
  issuer = new URL(issuerText ?? "");
} catch {
  refuseLaunch();
}

if (
  authorization.protocol !== "https:" ||
  authorization.origin !== issuer.origin ||
  authorization.pathname !== `${issuer.pathname}/protocol/openid-connect/auth` ||
  !clientIds.includes(authorization.searchParams.get("client_id")) ||
  !credentialsFile ||
  (mode !== "valid" && mode !== "wrong-state")
) {
  refuseLaunch();
}

// Keycloak takes pushed requests, so the address that passes through the browser names nothing else
// of the sign-in: no callback, state, nonce or challenge.
if ([...authorization.searchParams.keys()].sort().join() !== "client_id,request_uri") {
  progress("authorization-not-pushed");
  refuseLaunch();
}

let credentials;
try {
  credentials = JSON.parse(readFileSync(credentialsFile, "utf8"));
} catch {
  refuseLaunch();
}
if (!Array.isArray(credentials.users) || credentials.users.length < 1) {
  refuseLaunch();
}

const selectedUsername = process.env.CLAIMGRIND_CLI_TEST_USERNAME;
const selectedUser =
  selectedUsername === undefined
    ? credentials.users[0]
    : credentials.users.find((user) => user?.username === selectedUsername);
if (
  selectedUser === undefined ||
  typeof selectedUser.username !== "string" ||
  typeof selectedUser.password !== "string"
) {
  refuseLaunch();
}

const deliverCallback = (address) =>
  new Promise((resolve, reject) => {
    const request = http.get(address, (response) => {
      response.resume();
      response.on("end", resolve);
    });
    request.on("error", reject);
  });

const login = async (page) => {
  progress("authorization-navigation-started");
  await page.goto(authorization.toString(), { waitUntil: "domcontentloaded" });
  progress("authorization-opened");
  if ((await page.locator('input[name="username"]').count()) !== 1) {
    progress("login-form-missing");
    throw new Error("Synthetic login form unavailable.");
  }
  await page.locator('input[name="username"]').fill(selectedUser.username);
  progress("username-filled");
  await page.locator('input[name="password"]').fill(selectedUser.password);
  progress("password-filled");
  const submit = page.locator('button[type="submit"], input[type="submit"]').first();
  if ((await submit.count()) !== 1) {
    throw new Error("Synthetic submit control unavailable.");
  }
  progress("login-submission-started");
  // Valid login delegates return readiness to the explicit callback wait below. The
  // wrong-state control must finish its intercepted navigation before inspecting delivery.
  await submit.click({ noWaitAfter: mode === "valid" });
  progress("login-submitted");
};

const rejectCallbackState = async (context) => {
  let delivered = false;
  if (mode !== "wrong-state") {
    return () => delivered;
  }
  await context.route("**/*", async (route) => {
    const response = await route.fetch({ maxRedirects: 0 });
    const { location } = response.headers();
    if (location !== undefined) {
      const callback = new URL(location, route.request().url());
      if (callbackAddress(callback)) {
        if (!isAuthorizationResponse(response.url(), response.status(), callback, issuer)) {
          throw new Error("Synthetic provider did not issue an authorization code response.");
        }
        callback.searchParams.set("state", "wrong-state");
        await deliverCallback(callback);
        delivered = true;
        await route.fulfill({
          status: 200,
          contentType: "text/plain",
          body: "Synthetic callback delivered.",
        });
        return;
      }
    }
    await route.fulfill({ response });
  });
  return () => delivered;
};

const retainReturn = async (observation, page, error, connected) => {
  try {
    if (progressFile) {
      writeFileSync(
        `${progressFile}.return`,
        JSON.stringify(await observation.report(page, error, connected)),
        {
          mode: 0o600,
        },
      );
    }
  } catch {
    // Evidence storage must not replace the original synthetic browser failure.
  }
};

const run = async () => {
  // Only the disposable synthetic browser ignores its fixture certificate. CLI HTTPS validates
  // its explicit CA. Inspect the provider redirect because routes do not intercept redirect hops.
  const observation = browserReturn(issuer);
  let browser;
  let page;
  try {
    progress("browser-launch-started");
    try {
      browser = await chromium.launch({ headless: true });
    } catch (error) {
      if (missingBrowser(error)) {
        progress("browser-missing");
      }
      throw error;
    }
    progress("browser-launched");
    const context = await browser.newContext({ ignoreHTTPSErrors: true });
    progress("context-created");
    const wrongStateDelivered = await rejectCallbackState(context);
    page = await context.newPage();
    progress("page-created");
    observation.observe(page);
    await login(page);
    if (mode === "wrong-state") {
      if (!wrongStateDelivered()) {
        throw new Error("Synthetic state control was not delivered.");
      }
      progress("wrong-state-delivered");
    } else {
      progress("callback-wait-started");
      await page.waitForURL((url) => callbackAddress(url), { waitUntil: "commit" });
      progress("callback-observed");
    }
    await context.close();
  } catch (error) {
    await retainReturn(observation, page, error, browser?.isConnected());
    throw error;
  } finally {
    completion = await browserCompletion(browser);
    if (completion === "failed") {
      process.exitCode = 1;
    }
  }
};

try {
  await run();
} catch {
  if (progressFile) {
    writeFileSync(progressFile, `driver-refused-after-${currentStage}\n`, { mode: 0o600 });
  }
  // Never write the authorization URL, callback code, credential, or provider content to logs.
  process.exitCode = 1;
} finally {
  retainCompletion(completion);
}
