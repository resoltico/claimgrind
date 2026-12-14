import { setTimeout as pause } from "node:timers/promises";
import { freshLoginWorkflowTimeout, loginNavigationTimeout } from "./admission-window";
import { expect, test, type Page } from "./fixtures";
import { login } from "./session-helpers";

// Keep OIDC credential submission out of browser traces.
test.use({ storageState: { cookies: [], origins: [] }, trace: "off" });

const automaticSignIn = (baseURL: string) => {
  const { origin } = new URL(baseURL);
  return (url: URL) => url.origin === origin && url.pathname === "/auth/login";
};

const holdAutomaticSignIn = async (page: Page, baseURL: string) => {
  const pending = Promise.withResolvers<void>();
  const disposition = Promise.withResolvers<"continue" | "abort">();
  const completed = Promise.withResolvers<void>();
  await page.route(
    automaticSignIn(baseURL),
    async (route) => {
      pending.resolve();
      try {
        if ((await disposition.promise) === "continue") {
          await route.continue();
        } else {
          await route.abort();
        }
      } finally {
        completed.resolve();
      }
    },
    { times: 1 },
  );
  await page.goto("/", { waitUntil: "commit", timeout: loginNavigationTimeout });
  await pending.promise;
  return async (action: "continue" | "abort") => {
    disposition.resolve(action);
    await completed.promise;
  };
};

test("waits through a late automatic OIDC navigation @engine", async ({ page, baseURL }) => {
  test.setTimeout(freshLoginWorkflowTimeout);
  const finish = await holdAutomaticSignIn(page, baseURL!);
  try {
    await Promise.all([login(page), pause(5_500).then(() => finish("continue"))]);
    await expect(page.getByRole("heading", { name: "Cases", level: 1 })).toBeVisible();
  } finally {
    await finish("abort");
  }
});

test("reports a stuck automatic sign-in with its original timeout @engine", async ({
  page,
  baseURL,
}) => {
  test.setTimeout(freshLoginWorkflowTimeout);
  const admission = automaticSignIn(baseURL!);
  await page.route(admission, (route) =>
    route.fulfill({
      contentType: "text/html",
      body: '<!doctype html><main class="loading" role="status">Loading session</main>',
    }),
  );
  await page.goto("/", { waitUntil: "commit", timeout: loginNavigationTimeout });
  await page.waitForURL(admission, { timeout: loginNavigationTimeout });
  await expect(page.locator("main.loading")).toBeVisible();
  await expect(login(page)).rejects.toMatchObject({
    message: "E2E_LOGIN_VIEW_LOADING",
    cause: { name: "TimeoutError" },
  });
});
