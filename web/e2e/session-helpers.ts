import {
  type ResponseFor,
  consumerContractIdentity,
  presentationLanguageOptions,
} from "@contracts/client";
import { showAccountActions } from "./workspace-navigation";
import {
  loginNavigationTimeout,
  loginAdmissionAttempt,
  waitForLoginPermit,
} from "./admission-window";
import { readFile, writeFile } from "node:fs/promises";
import { isAbsolute, resolve } from "node:path";
import { AxeBuilder } from "@axe-core/playwright";
import {
  errors as playwrightErrors,
  expect,
  test,
  type Browser,
  type BrowserContext,
  type Locator,
  type Page,
  type Response,
} from "@playwright/test";
import { isHostFailure } from "../src/protocol/client";
import { retainResponseBodies } from "./response-bodies";
import { observeOidcSubmission, providerFailure } from "./oidc-provider-evidence.mjs";
type BrowserReply = Readonly<{
  status: number;
  cacheControl: string | null;
  payload: unknown;
}>;
export const progress = async (stage: string): Promise<void> => {
  const file = process.env["CLAIMGRIND_WEB_E2E_PROGRESS_FILE"];
  if (file !== undefined) {
    await writeFile(file, stage);
  }
};
const credentialsPath = (): string => {
  const path = process.env["CLAIMGRIND_TEST_OIDC_CREDENTIALS"];
  if (path === undefined) {
    throw new Error("Synthetic OIDC credentials were not configured.");
  }
  return path;
};
export const syntheticCredentials = async (
  username?: string,
): Promise<{
  username: string;
  password: string;
}> => {
  const source: unknown = JSON.parse(await readFile(credentialsPath(), "utf8"));
  if (typeof source !== "object" || source === null || !("users" in source)) {
    throw new Error("Synthetic OIDC user inventory is invalid.");
  }
  const { users } = source;
  if (!Array.isArray(users)) {
    throw new Error("Synthetic OIDC user inventory is invalid.");
  }
  const owner: unknown =
    username === undefined
      ? users[0]
      : users.find(
          (user: unknown) =>
            typeof user === "object" &&
            user !== null &&
            "username" in user &&
            user.username === username,
        );
  if (
    typeof owner !== "object" ||
    owner === null ||
    !("username" in owner) ||
    typeof owner.username !== "string" ||
    !("password" in owner) ||
    typeof owner.password !== "string"
  ) {
    throw new Error("Synthetic OIDC selected user is invalid.");
  }
  return {
    username: owner.username,
    password: owner.password,
  };
};
type Cookies = Awaited<ReturnType<BrowserContext["cookies"]>>;
export const seedSignedOut = async (page: Page): Promise<void> => {
  await page.context().clearCookies();
  const base = process.env["CLAIMGRIND_WEB_BASE_URL"];
  if (base === undefined) {
    throw new Error("Published browser acceptance requires its configured HTTPS base URL.");
  }
  await page.addInitScript(
    ({ origin }) => {
      if (location.origin === origin) {
        sessionStorage.setItem("claimgrind.signedOut", "true");
      }
    },
    { origin: new URL(base).origin },
  );
};
export const openApplication = async (page: Page, heading: string | RegExp): Promise<void> => {
  await retainResponseBodies(page);
  const errors: string[] = [];
  const scriptError = (error: Error) => {
    errors.push(error.message.slice(0, 512));
  };
  const assetError = (response: Response) => {
    const path = new URL(response.url()).pathname;
    if (path.startsWith("/assets/") && response.status() >= 400) {
      errors.push(
        `${path}: ${response.status()}, ${response.headers()["content-type"]}, ${response.headers()["cache-control"]}`,
      );
      void response
        .text()
        .then((body) => {
          errors.push(`Asset error body: ${body.slice(0, 512)}`);
        })
        .catch(() => {
          errors.push("Asset error body unavailable");
        });
    }
  };
  page.on("pageerror", scriptError);
  page.on("response", assetError);
  try {
    await page.goto("/", {
      waitUntil: "commit",
    });
    await expect(
      page.getByRole("heading", {
        name: heading,
        exact: true,
        level: 1,
      }),
    ).toBeVisible({
      timeout: 10_000,
    });
  } catch (error) {
    throw new Error(`E2E_APPLICATION_LOAD ${errors.slice(0, 16).join("; ")}`, {
      cause: error,
    });
  } finally {
    page.off("pageerror", scriptError);
    page.off("response", assetError);
  }
};
export const openAuthenticated = async (
  page: Page,
  casesHeading: string | RegExp = "Cases",
  sessionCookies?: Cookies,
): Promise<void> => {
  let cookies = sessionCookies;
  if (cookies === undefined) {
    const output = process.env["CLAIMGRIND_WEB_E2E_PRIVATE_OUTPUT_DIR"];
    if (output === undefined) {
      throw new Error("Private browser output was not configured.");
    }
    const state: unknown = JSON.parse(
      await readFile(resolve(output, "authenticated-state.json"), "utf8"),
    );
    if (
      typeof state !== "object" ||
      state === null ||
      !("cookies" in state) ||
      !Array.isArray(state.cookies)
    ) {
      throw new Error("E2E_AUTH_STATE_INVALID");
    }
    cookies = state.cookies as Cookies;
  }
  await page.context().addCookies(cookies);
  await openApplication(page, casesHeading);
};
export const expectAccessible = async (page: Page): Promise<void> => {
  const preferenceSelector =
    'input[name$="-language"], input[name$="-mode"], input[name$="-accent"], [role="combobox"][id$="-format"]';
  const allPreferences = page.locator(preferenceSelector);
  const count = await allPreferences.count();
  await expect(page.locator(".settings-panel").locator(preferenceSelector)).toHaveCount(count);
  if (count > 0) {
    const settingsPage = new URL(page.url()).pathname === "/settings";
    const signInDialog =
      (await page.locator(".login-shell").count()) > 0 &&
      (await page.getByRole("dialog").locator(".settings-panel").count()) > 0;
    expect(settingsPage || signInDialog).toBe(true);
  }
  const result = await new AxeBuilder({
    page,
  }).analyze();
  if (result.violations.length === 0) {
    return;
  }
  const diagnostics = result.violations.map((violation) => ({
    id: violation.id,
    nodes: violation.nodes.map((node) => ({
      target: node.target,
      failureSummary: node.failureSummary,
    })),
  }));
  const report = test.info().outputPath("axe-violations.json");
  await writeFile(
    report,
    `${JSON.stringify(diagnostics, null, 2)}
`,
    {
      mode: 0o600,
    },
  );
  await test.info().attach("axe-violations", {
    path: report,
    contentType: "application/json",
  });
  const ruleIds = result.violations
    .map((violation) => violation.id.replace(/[^a-zA-Z0-9]+/gu, "_").toUpperCase())
    .sort()
    .join("__");
  throw new Error(`E2E_AXE_${ruleIds}`);
};
export const browserRequest = (
  page: Page,
  path: string,
  init?: Readonly<{
    method?: string;
    headers?: Readonly<Record<string, string>>;
    body?: string;
  }>,
): Promise<BrowserReply> =>
  page.evaluate(
    async ({ requestPath, requestInit, fingerprint }) => {
      const response = await fetch(requestPath, {
        ...requestInit,
        headers: {
          "ClaimGrind-Contract": fingerprint,
          ...requestInit?.headers,
        },
        credentials: "same-origin",
      });
      const payload: unknown = await response.json();
      return {
        status: response.status,
        cacheControl: response.headers.get("cache-control"),
        payload,
      };
    },
    {
      requestPath: path,
      requestInit: init,
      fingerprint: consumerContractIdentity,
    },
  );
export const sessionToken = async (page: Page): Promise<string> => {
  const reply = await browserRequest(page, "/api/session");
  const sessionReply = reply.payload as ResponseFor<"session", "DATA">;
  if (sessionReply.outcome.kind !== "SUCCEEDED") {
    throw new Error(
      `E2E_SESSION_HTTP_${reply.status}_${sessionReply.outcome.kind === "REJECTED" ? sessionReply.outcome.rejection.code : sessionReply.outcome.fault.code}`,
    );
  }
  const snapshot = sessionReply.outcome.data;
  if (reply.status !== 200) {
    throw new Error(`E2E_SESSION_HTTP_${reply.status}_UNEXPECTED_STATUS`);
  }
  if (snapshot.antiforgeryToken === null) {
    throw new Error(`E2E_SESSION_HTTP_${reply.status}_MISSING_ANTIFORGERY`);
  }
  return snapshot.antiforgeryToken;
};
export const expectHostFailure = (reply: BrowserReply, status: number, code: string): void => {
  expect(reply.status).toBe(status);
  expect(reply.cacheControl).toContain("no-store");
  const valid = isHostFailure(reply.payload, reply.status);
  expect(valid).toBe(true);
  if (!valid) {
    throw new Error("Invalid host-failure response.");
  }
  expect(reply.payload.hostFailure.code).toBe(code);
};
const awaitOidcReturn = async (
  page: Page,
  requestedAddress: URL,
  callbackStatus: () => number,
  submitted: ReturnType<typeof observeOidcSubmission>,
  issuerOrigin: string,
): Promise<void> => {
  const applicationOrigin = requestedAddress.origin;
  const requestedPath = requestedAddress.pathname + requestedAddress.search;
  try {
    await page.waitForURL(
      (url) =>
        url.origin === applicationOrigin &&
        (url.pathname === "/" || url.pathname + url.search === requestedPath),
      {
        timeout: 10_000,
        waitUntil: "commit",
      },
    );
  } catch {
    const current = new URL(page.url());
    let location = "other";
    if (current.origin === applicationOrigin) {
      location = "app";
    } else if (current.origin === issuerOrigin) {
      location = "issuer";
    }
    const snapshot = {
      callbackStatus: callbackStatus(),
      location,
      submission: submitted(),
    };
    const provider = location === "issuer" ? await providerFailure(page) : "none";
    const evidence = {
      ...snapshot,
      provider,
    };
    const safeFile = process.env["CLAIMGRIND_WEB_E2E_SAFE_FAILURE_FILE"];
    if (safeFile !== undefined) {
      if (!isAbsolute(safeFile)) {
        throw new Error("Safe failure path must be absolute.");
      }
      await writeFile(safeFile, `${JSON.stringify(evidence)}\n`, {
        mode: 0o600,
      });
    }
    const category = `${snapshot.callbackStatus}_${location}_${provider}_${snapshot.submission.status}_${snapshot.submission.credentialMatch}`;
    await progress(`oidc-return-failed-${category}`);
    throw new Error(`E2E_OIDC_RETURN_${category}`);
  }
};
const trackOidcCallback = (page: Page, applicationOrigin: string) => {
  let callbackStatus = 0;
  page.on("response", (response) => {
    const url = new URL(response.url());
    if (url.origin === applicationOrigin && url.pathname === "/signin-oidc") {
      callbackStatus = response.status();
    }
  });
  return () => callbackStatus;
};
export const fillOidcCredentials = async (
  page: Page,
  owner: Readonly<{
    username: string;
    password: string;
  }>,
): Promise<void> => {
  const username = page.locator('input[name="username"]');
  if (await username.isVisible()) {
    await username.fill(owner.username);
  } else {
    await expect(page.getByRole("textbox").first()).toHaveValue(owner.username);
  }
  await progress("oidc-username-filled");
  await page.locator('input[name="password"]').fill(owner.password);
  await progress("oidc-password-filled");
};
const loginAttempt = (page: Page, address: URL, signIn: string | null, remaining: number) => {
  const controller = new AbortController();
  const response = page.waitForResponse(
    (value) =>
      value.url() === address.href &&
      value.request().isNavigationRequest() &&
      value.request().frame() === page.mainFrame(),
    {
      timeout: remaining,
    },
  );
  const options = {
    timeout: loginNavigationTimeout,
    signal: controller.signal,
  };
  const navigation =
    signIn === null
      ? page.goto(address.href, {
          ...options,
          waitUntil: "domcontentloaded",
        })
      : page
          .getByRole("link", {
            name: signIn,
            exact: true,
          })
          .click(options);
  return loginAdmissionAttempt(response, navigation, controller, remaining);
};
export const awaitLoginAdmission = async (
  page: Page,
  signIn: string,
  applicationOrigin: string,
) => {
  const href = await page
    .getByRole("link", {
      name: signIn,
      exact: true,
    })
    .getAttribute("href");
  if (href === null) {
    throw new Error("E2E_LOGIN_LINK_MISSING");
  }
  const address = new URL(href, applicationOrigin);
  const parameters = [...address.searchParams];
  const language = parameters[0]?.[1];
  const validHint =
    parameters.length === 1 &&
    parameters[0]?.[0] === "language" &&
    presentationLanguageOptions.some((option) => option.value === language);
  if (
    address.origin !== applicationOrigin ||
    address.pathname !== "/auth/login" ||
    (address.search !== "" && !validHint) ||
    address.hash !== ""
  ) {
    throw new Error("E2E_LOGIN_LINK_INVALID");
  }
  let first = true;
  let acceptedNavigation: Promise<unknown> = Promise.resolve();
  await waitForLoginPermit(
    async (remaining) => {
      const attempt = await loginAttempt(page, address, first ? signIn : null, remaining);
      first = false;
      if (attempt.status === 302) {
        acceptedNavigation = attempt.navigation;
      }
      return attempt.status;
    },
    (milliseconds) => page.waitForTimeout(milliseconds),
  );
  await acceptedNavigation;
};
const applicationAddress = (page: Page): URL => {
  const start = new URL(page.url());
  const base = process.env["CLAIMGRIND_WEB_BASE_URL"];
  if (base === undefined) {
    return start;
  }
  const configured = new URL(base);
  return configured.origin === start.origin ? start : configured;
};
const waitForLoginView = async (page: Page, visible: Locator): Promise<void> => {
  const diagnosticBudget = 500;
  try {
    await visible.waitFor({ timeout: loginNavigationTimeout - diagnosticBudget });
  } catch (cause) {
    if (!(cause instanceof playwrightErrors.TimeoutError)) {
      throw cause;
    }
    const main = await page
      .locator("main")
      .first()
      .getAttribute("class", { timeout: diagnosticBudget })
      .catch(() => null);
    const kind =
      main
        ?.split(/\s+/u)
        .find((value) => ["loading", "login-shell", "app-shell"].includes(value)) ?? "other";
    throw new Error(`E2E_LOGIN_VIEW_${kind.toUpperCase().replace(/-/gu, "_")}`, { cause });
  }
};
export const login = async (
  page: Page,
  workspaceHeading: string | null = "Cases",
  signIn = "Sign in",
  username?: string,
): Promise<void> => {
  await progress("login-start");
  await retainResponseBodies(page);
  const authenticated =
    workspaceHeading === null
      ? page.locator(".workspace-shell")
      : page.getByRole("heading", {
          name: workspaceHeading,
          exact: true,
          level: 1,
        });
  const requestedAddress = applicationAddress(page);
  const providerForm = page.locator('input[name="password"]');
  const visible = authenticated
    .or(providerForm)
    .or(page.locator(".login-card h1, #sign-in-incomplete"))
    .filter({ visible: true })
    .first();
  await waitForLoginView(page, visible);
  if (await authenticated.isVisible()) {
    await progress("login-auth");
    await progress("login-ready");
    return;
  }
  await progress("login-anon");
  const applicationOrigin = requestedAddress.origin;
  const owner = await syntheticCredentials(username);
  if (!(await providerForm.isVisible())) {
    const explicit = page.locator(".login-link, #restart-sign-in");
    const label = (await explicit.textContent())?.trim() ?? signIn;
    await awaitLoginAdmission(page, label, applicationOrigin);
  }
  await providerForm.or(authenticated).first().waitFor();
  if (await authenticated.isVisible()) {
    await progress("login-ready");
    return;
  }
  await progress("oidc-navigation");
  const issuerOrigin = new URL(page.url()).origin;
  const submitted = observeOidcSubmission(page, issuerOrigin, owner);
  await fillOidcCredentials(page, owner);
  const callbackStatus = trackOidcCallback(page, applicationOrigin);
  await page.locator('input[type="submit"], button[type="submit"]').first().click();
  await progress("oidc-submitted");
  await awaitOidcReturn(page, requestedAddress, callbackStatus, submitted, issuerOrigin);
  await progress("oidc-callback-returned");
  await expect(authenticated).toBeVisible();
  await progress("login-ready");
};

/** Secondary-principal suites own a real session acquired when their workflows begin. */
export const authenticateSteward = async (
  browser: Browser,
  baseURL: string | undefined,
): Promise<Cookies> => {
  if (baseURL === undefined) {
    throw new Error("E2E_STEWARD_SESSION_BASE_URL_REQUIRED");
  }
  const context = await browser.newContext({
    baseURL,
    ignoreHTTPSErrors: true,
  });
  try {
    const page = await context.newPage();
    await page.goto("/", {
      waitUntil: "commit",
    });
    await login(page, "Cases", "Sign in", "synthetic-steward");
    return await context.cookies();
  } finally {
    await context.close();
  }
};
export const signOut = async (page: Page, button: Locator): Promise<Response> => {
  const landing = new URL("/", page.url());
  const [response] = await Promise.all([
    page.waitForResponse((reply) => {
      const url = new URL(reply.url());
      return url.origin === landing.origin && url.pathname === "/api/session.logout";
    }),
    button.click(),
  ]);
  await page.waitForURL(landing.href, {
    waitUntil: "domcontentloaded",
    timeout: loginNavigationTimeout,
  });
  expect(response.status()).toBe(200);
  return response;
};

export const logout = async (page: Page): Promise<Response> => {
  await showAccountActions(page);
  const control = page
    .getByRole("menuitem", { name: "Sign out", exact: true })
    .or(page.getByRole("button", { name: "Sign out", exact: true }));
  const response = await signOut(page, control);
  await expect(
    page.getByRole("heading", {
      name: "You signed out",
      exact: true,
    }),
  ).toBeVisible();
  await expect(
    page.getByRole("link", {
      name: "Sign in again",
    }),
  ).toBeVisible();
  const reply = await browserRequest(page, "/api/session");
  const sessionReply = reply.payload as ResponseFor<"session", "DATA">;
  if (sessionReply.outcome.kind !== "SUCCEEDED") {
    throw new Error("Session refused.");
  }
  expect(sessionReply.outcome.data.authenticated).toBe(false);
  return response;
};
const contextFailureCode = (status: number, payload: unknown): string => {
  if (isHostFailure(payload, status)) {
    return payload.hostFailure.code;
  }
  const contextReply = payload as ResponseFor<"context", "DATA">;
  return contextReply.representation === "DATA" ? contextReply.outcome.kind : "MALFORMED";
};

/** Raw mutation fixtures bind to the authenticated installation, just like both production clients. */
export const installationId = async (page: Page, token: string): Promise<string> => {
  const readContext = () =>
    browserRequest(page, "/api/context", {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        "X-ClaimGrind-Antiforgery": token,
      },
      body: "{}",
    });
  let reply = await readContext();
  // Workspace hydration can hold the only Core permit before fixture setup reads the scope.
  for (let attempt = 0; attempt < 4; attempt += 1) {
    if (
      reply.status !== 429 ||
      !isHostFailure(reply.payload, reply.status) ||
      reply.payload.hostFailure.code !== "RATE_LIMITED" ||
      reply.payload.hostFailure.phase !== "NOT_STARTED"
    ) {
      break;
    }
    await page.waitForTimeout(1_000);
    reply = await readContext();
  }
  const contextReply = reply.payload as ResponseFor<"context", "DATA">;
  if (
    reply.status !== 200 ||
    contextReply.representation !== "DATA" ||
    contextReply.outcome.kind !== "SUCCEEDED" ||
    contextReply.outcome.data.requester.kind !== "ACTIVE"
  ) {
    throw new Error(
      `Synthetic installation context HTTP ${reply.status} ${contextFailureCode(reply.status, contextReply)} (context).`,
    );
  }
  return contextReply.outcome.data.requester.installationId;
};
